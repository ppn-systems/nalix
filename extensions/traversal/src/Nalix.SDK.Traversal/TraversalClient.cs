// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Codec.Pooling;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;
using Nalix.Traversal.Packets;

namespace Nalix.SDK.Traversal;

/// <summary>
/// Orchestrates NAT Traversal (STUN/TURN equivalent) to establish P2P or Reflected connections.
/// </summary>
public sealed class TraversalClient
{
    private readonly TransportSession _controlSession;

    /// <summary>
    /// Initializes a new instance of the <see cref="TraversalClient"/> class.
    /// </summary>
    /// <param name="controlSession">The established Nalix transport session (TCP or WS) used for signaling.</param>
    public TraversalClient(TransportSession controlSession) => _controlSession = controlSession ?? throw new ArgumentNullException(nameof(controlSession));

    /// <summary>
    /// Attempts to establish a P2P connection or a Reflected proxy connection to the target peer.
    /// </summary>
    /// <param name="targetPeerId">The ID of the peer to connect to.</param>
    /// <param name="reflectorEndpoint">The UDP endpoint of the Nalix Server running the Reflector protocol.</param>
    /// <param name="timeout">The maximum time to wait for the entire process.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<TraversalSocket> ConnectAsync(ulong targetPeerId, IPEndPoint reflectorEndpoint, TimeSpan timeout, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reflectorEndpoint);

        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        // 1. Wait for Candidate Offer
        TaskCompletionSource<(ulong High, ulong Low, ushort Port)> signalTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

        using IDisposable signalSub = _controlSession.On<PeerSignal>(p =>
        {
            // The server relays the peer's own Request to us as a CandidateOffer without an address (port 0): that
            // means the peer is connecting to us too, not that it sent its candidate, so keep waiting for the real one.
            if (p.TargetPeerId == targetPeerId && p.Type == SignalType.CandidateOffer && p.Port != 0)
            {
                _ = signalTcs.TrySetResult((p.AddressHigh, p.AddressLow, p.Port));
            }
            else if (p.TargetPeerId == targetPeerId && p.Type == SignalType.Result)
            {
                _ = signalTcs.TrySetException(new InvalidOperationException("Peer signal rejected or peer not found."));
            }
        });

        using (PacketScope<PeerSignal> signalLease = PacketFactory<PeerSignal>.Acquire())
        {
            PeerSignal request = signalLease.Value;
            request.TargetPeerId = targetPeerId;
            request.Type = SignalType.Request;
            await this.SendSignalAsync(request, cts.Token, ct, "PeerSignal request").ConfigureAwait(false);
        }

        (ulong High, ulong Low, ushort Port) candidate;
        try
        {
            candidate = await signalTcs.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out waiting for PeerSignal CandidateOffer.");
        }

        // 2. Try UDP Hole Punching
        Span<byte> ipBytes = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(ipBytes, candidate.Low);
        BinaryPrimitives.WriteUInt64LittleEndian(ipBytes[8..], candidate.High);

        IPAddress targetAddress = new(ipBytes);
        if (targetAddress.IsIPv4MappedToIPv6)
        {
            targetAddress = targetAddress.MapToIPv4();
        }

        IPEndPoint targetEndpoint = new(targetAddress, candidate.Port);

        UdpClient? udpClient = null;
        TaskCompletionSource<bool> probeTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Linked to the overall deadline as well, so the hole punch never runs past the caller's timeout.
        using CancellationTokenSource probeCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        probeCts.CancelAfter(TimeSpan.FromSeconds(3));
        Task? receiveTask = null;

        try
        {
            // Use the candidate's own family so IPv4-only hosts can hole-punch without an IPv6 stack. The client is
            // created unbound because the OS refuses DualMode (IPV6_V6ONLY) on a bound socket; Connect binds it.
            udpClient = new(targetAddress.AddressFamily);
            if (targetAddress.AddressFamily == AddressFamily.InterNetworkV6)
            {
                udpClient.Client.DualMode = true;
            }
            udpClient.Connect(targetEndpoint);

            receiveTask = this.ReceiveProbeAsync(udpClient, probeTcs, probeCts.Token);

            // Fire and forget probing
            UdpClient capturedClient = udpClient;
            _ = Task.Run(async () =>
            {
                byte[] dummyProbe = new byte[8];
                BinaryPrimitives.WriteUInt64LittleEndian(dummyProbe, targetPeerId);

                while (!probeCts.IsCancellationRequested)
                {
                    try
                    {
                        _ = await capturedClient.SendAsync(dummyProbe, dummyProbe.Length).ConfigureAwait(false);
                        await Task.Delay(200, probeCts.Token).ConfigureAwait(false);
                    }
                    catch (SocketException ex) when (IsPortUnreachable(ex))
                    {
                        // An earlier probe reached the peer before it opened its port; keep probing until it does.
                        await Task.Delay(200, probeCts.Token).ConfigureAwait(false);
                    }
                    catch (SocketException) { break; }
                    catch (ObjectDisposedException) { break; }
                }
            }, CancellationToken.None);

            bool success = await probeTcs.Task.WaitAsync(probeCts.Token).ConfigureAwait(false);
            if (success)
            {
                // Direct P2P Hole Punching Successful!
                UdpClient result = udpClient;
                udpClient = null; // Transfer ownership
                return new TraversalSocket(result, false, 0);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Hole punch failed, fallback to Reflector
        }
        catch (SocketException)
        {
            // No socket could be opened for the candidate (for example an IPv6 candidate on a host without IPv6,
            // or an address the stack refuses to connect to). A direct path is impossible, so use the Reflector.
        }
        finally
        {
            await probeCts.CancelAsync().ConfigureAwait(false);
            if (receiveTask != null)
            {
                try { await receiveTask.ConfigureAwait(false); } catch (SocketException) { } catch (ObjectDisposedException) { }
            }
            udpClient?.Dispose();
        }

        // 3. Fallback: Request Reflector Proxying
        // Accept only an allocation that answers this request, or the server's notification for a session
        // that names targetPeerId as its peer. Anything else (another pair's allocation) must not be adopted.
        ulong requestNonce = (ulong)Random.Shared.NextInt64(1, long.MaxValue);
        TaskCompletionSource<ulong> reflectorTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using IDisposable reflectorSub = _controlSession.On<ReflectorAllocated>(p =>
        {
            if (p.PeerId != targetPeerId || (p.RequestNonce != requestNonce && p.RequestNonce != 0))
            {
                return;
            }

            if (p.Success)
            {
                _ = reflectorTcs.TrySetResult(p.ReflectorToken);
            }
            else
            {
                _ = reflectorTcs.TrySetException(new InvalidOperationException("Reflector allocation failed on server."));
            }
        });

        using (PacketScope<ReflectorInit> refLease = PacketFactory<ReflectorInit>.Acquire())
        {
            ReflectorInit refInit = refLease.Value;
            refInit.TargetPeerId = targetPeerId;
            refInit.RequestNonce = requestNonce;
            await this.SendSignalAsync(refInit, cts.Token, ct, "Reflector request").ConfigureAwait(false);
        }

        ulong reflectorToken;
        try
        {
            reflectorToken = await reflectorTcs.Task.WaitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("Timed out waiting for Reflector allocation.");
        }

        // Re-target UDP client to the Server's Reflector Endpoint
        UdpClient? refClient = null;
        try
        {
            // Unbound for the same reason as the hole-punch client: DualMode must be set before the socket is bound.
            refClient = new(reflectorEndpoint.AddressFamily);
            if (reflectorEndpoint.AddressFamily == AddressFamily.InterNetworkV6)
            {
                refClient.Client.DualMode = true;
            }
            refClient.Connect(reflectorEndpoint);

            // The relay learns each peer's address only from a datagram that peer sends, and drops what the other peer
            // sends until then. Register now with a datagram that is only the token, so this socket receives even if
            // it never sends first (and a NAT in front of it opens a mapping for the relay).
            byte[] registration = new byte[sizeof(ulong)];
            BinaryPrimitives.WriteUInt64LittleEndian(registration, reflectorToken);
            _ = refClient.Client.Send(registration);

            UdpClient result = refClient;
            refClient = null; // Transfer ownership
            return new TraversalSocket(result, true, reflectorToken);
        }
        finally
        {
            refClient?.Dispose();
        }
    }

    // Sends a signalling packet under the overall deadline. If that deadline (not the caller) cancels the send,
    // report it as the timeout it is, like the waits that follow each send.
    private async Task SendSignalAsync(IPacket packet, CancellationToken deadline, CancellationToken callerToken, string what)
    {
        try
        {
            await _controlSession.SendAsync(packet, deadline).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !callerToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out sending {what}.");
        }
    }

    private async Task ReceiveProbeAsync(UdpClient client, TaskCompletionSource<bool> tcs, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                UdpReceiveResult result;
                try
                {
                    result = await client.ReceiveAsync(ct).ConfigureAwait(false);
                }
                catch (SocketException ex) when (IsPortUnreachable(ex))
                {
                    // ICMP port-unreachable for one of our probes: the peer has not opened its port yet.
                    continue;
                }

                if (result.Buffer.Length > 0)
                {
                    _ = tcs.TrySetResult(true);
                    return;
                }
            }
        }
        catch (SocketException)
        {
            // Ignore socket errors during probe
        }
        catch (ObjectDisposedException)
        {
            // Ignore socket errors during probe
        }
        catch (OperationCanceledException)
        {
            // Expected on timeout
        }
    }

    // A connected UDP socket reports an ICMP port-unreachable for an earlier datagram on its next operation:
    // ConnectionRefused on Linux and macOS, ConnectionReset on Windows. Neither means the peer is unreachable for good.
    private static bool IsPortUnreachable(SocketException ex)
        => ex.SocketErrorCode is SocketError.ConnectionRefused or SocketError.ConnectionReset;
}
