// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Nalix.SDK.Traversal.Tests.TestSupport;
using Nalix.Traversal.Packets;

namespace Nalix.SDK.Traversal.Tests;

/// <summary>
/// Verifies the UDP hole-punching step of <see cref="TraversalClient"/> on the candidate's own address family.
/// </summary>
public sealed class TraversalClientHolePunchTests
{
    [Fact]
    public async Task ConnectAsync_WhenCandidateIsIPv4_HolePunchesWithoutReflector()
    {
        using UdpClient candidate = new(new IPEndPoint(IPAddress.Loopback, 0));
        IPEndPoint candidateEndpoint = (IPEndPoint)candidate.Client.LocalEndPoint!;

        // The candidate answers the first probe it receives, which completes the hole punch.
        Task responder = Task.Run(async () =>
        {
            UdpReceiveResult probe = await candidate.ReceiveAsync();
            _ = await candidate.SendAsync(new byte[] { 1 }, probe.RemoteEndPoint);
        });

        FakeTraversalSession session = new();
        session.OnSend = packet =>
        {
            if (packet is PeerSignal request && request.Type == SignalType.Request)
            {
                session.Deliver(CreateIPv4CandidateOffer(request.TargetPeerId, candidateEndpoint));
            }
        };

        TraversalClient client = new(session);
        using TraversalSocket socket = await client.ConnectAsync(
            2UL,
            new IPEndPoint(IPAddress.Loopback, 9),
            TimeSpan.FromSeconds(30));

        await responder.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(socket.IsReflected);
    }

    [Fact]
    public async Task ConnectAsync_WhenCandidateIsIPv6_HolePunchesWithoutReflector()
    {
        Assert.SkipUnless(Socket.OSSupportsIPv6, "This host has no IPv6 stack.");

        using UdpClient candidate = new(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        ushort port = (ushort)((IPEndPoint)candidate.Client.LocalEndPoint!).Port;
        using UdpClient reflector = new(new IPEndPoint(IPAddress.Loopback, 0));

        Task responder = Task.Run(async () =>
        {
            UdpReceiveResult probe = await candidate.ReceiveAsync();
            _ = await candidate.SendAsync(new byte[] { 1 }, probe.RemoteEndPoint);
        });

        FakeTraversalSession session = new();
        session.OnSend = packet =>
        {
            switch (packet)
            {
                case PeerSignal request when request.Type == SignalType.Request:
                    byte[] address = IPAddress.IPv6Loopback.GetAddressBytes();
                    session.Deliver(new PeerSignal
                    {
                        Type = SignalType.CandidateOffer,
                        TargetPeerId = request.TargetPeerId,
                        AddressLow = BinaryPrimitives.ReadUInt64LittleEndian(address),
                        AddressHigh = BinaryPrimitives.ReadUInt64LittleEndian(address.AsSpan(8)),
                        Port = port,
                    });
                    break;

                case ReflectorInit init:
                    // Only reached when the direct path failed; answer so the test ends with an assertion, not a timeout.
                    session.Deliver(new ReflectorAllocated { ReflectorToken = 1UL, Success = true, PeerId = init.TargetPeerId, RequestNonce = init.RequestNonce });
                    break;
            }
        };

        TraversalClient client = new(session);
        using TraversalSocket socket = await client.ConnectAsync(
            2UL,
            (IPEndPoint)reflector.Client.LocalEndPoint!,
            TimeSpan.FromSeconds(30));

        await responder.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(socket.IsReflected);
    }

    [Fact]
    public async Task ConnectAsync_WhenCandidatePortOpensAfterFirstProbe_HolePunchesWithoutReflector()
    {
        // Reserve a free port and release it, so the first probes reach a closed port and draw ICMP port-unreachable
        // (on Linux the next send or receive on the connected socket then fails with ConnectionRefused).
        IPEndPoint candidateEndpoint;
        using (UdpClient reservation = new(new IPEndPoint(IPAddress.Loopback, 0)))
        {
            candidateEndpoint = (IPEndPoint)reservation.Client.LocalEndPoint!;
        }

        using UdpClient reflector = new(new IPEndPoint(IPAddress.Loopback, 0));
        TaskCompletionSource offerDelivered = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // The peer opens its port well after probing started, as a peer that starts punching late does, and answers.
        Task responder = Task.Run(async () =>
        {
            await offerDelivered.Task;
            await Task.Delay(500);

            using UdpClient candidate = new(candidateEndpoint);
            UdpReceiveResult probe = await candidate.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(2));
            _ = await candidate.SendAsync(new byte[] { 1 }, probe.RemoteEndPoint);
        });

        FakeTraversalSession session = new();
        session.OnSend = packet =>
        {
            if (packet is PeerSignal request && request.Type == SignalType.Request)
            {
                session.Deliver(CreateIPv4CandidateOffer(request.TargetPeerId, candidateEndpoint));
                offerDelivered.TrySetResult();
            }
            else if (packet is ReflectorInit init)
            {
                session.Deliver(new ReflectorAllocated
                {
                    ReflectorToken = 7,
                    Success = true,
                    PeerId = init.TargetPeerId,
                    RequestNonce = init.RequestNonce,
                });
            }
        };

        TraversalClient client = new(session);
        using TraversalSocket socket = await client.ConnectAsync(
            2UL,
            (IPEndPoint)reflector.Client.LocalEndPoint!,
            TimeSpan.FromSeconds(30));

        Assert.False(socket.IsReflected);
        await responder.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ConnectAsync_WhenPeerRequestIsRelayedBeforeItsCandidate_HolePunchesToTheCandidate()
    {
        using UdpClient candidate = new(new IPEndPoint(IPAddress.Loopback, 0));
        IPEndPoint candidateEndpoint = (IPEndPoint)candidate.Client.LocalEndPoint!;

        Task responder = Task.Run(async () =>
        {
            UdpReceiveResult probe = await candidate.ReceiveAsync();
            _ = await candidate.SendAsync(new byte[] { 1 }, probe.RemoteEndPoint);
        });

        FakeTraversalSession session = new();
        session.OnSend = packet =>
        {
            if (packet is PeerSignal request && request.Type == SignalType.Request)
            {
                // The peer is connecting to us at the same time: the server relays its Request to us as an
                // address-less CandidateOffer (port 0) before the peer's real candidate arrives.
                session.Deliver(new PeerSignal { Type = SignalType.CandidateOffer, TargetPeerId = request.TargetPeerId });
                session.Deliver(CreateIPv4CandidateOffer(request.TargetPeerId, candidateEndpoint));
            }
        };

        TraversalClient client = new(session);
        using TraversalSocket socket = await client.ConnectAsync(
            2UL,
            new IPEndPoint(IPAddress.Loopback, 9),
            TimeSpan.FromSeconds(30));

        await responder.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(socket.IsReflected);
    }

    private static PeerSignal CreateIPv4CandidateOffer(ulong targetPeerId, IPEndPoint candidate)
    {
        // The server carries addresses as 16 bytes; IPv4 is carried in its IPv4-mapped IPv6 form (::ffff:a.b.c.d).
        byte[] address = new byte[16];
        address[10] = 0xFF;
        address[11] = 0xFF;
        candidate.Address.GetAddressBytes().CopyTo(address, 12);

        return new PeerSignal
        {
            Type = SignalType.CandidateOffer,
            TargetPeerId = targetPeerId,
            AddressLow = BinaryPrimitives.ReadUInt64LittleEndian(address),
            AddressHigh = BinaryPrimitives.ReadUInt64LittleEndian(address.AsSpan(8)),
            Port = (ushort)candidate.Port,
        };
    }
}
