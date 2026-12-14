// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Nalix.SDK.Traversal.Tests.TestSupport;
using Nalix.Traversal.Packets;

namespace Nalix.SDK.Traversal.Tests;

/// <summary>
/// Verifies that <see cref="TraversalClient.ConnectAsync"/> tells a caller's cancellation apart from its own timeout.
/// </summary>
public sealed class TraversalClientCancellationTests
{
    [Fact]
    public async Task ConnectAsync_WhenCallerCancelsWhileWaitingForOffer_ThrowsOperationCanceledException()
    {
        using CancellationTokenSource callerCts = new();

        // The peer never answers; the caller gives up right after the request has gone out.
        FakeTraversalSession session = new();
        session.OnSend = packet =>
        {
            if (packet is PeerSignal { Type: SignalType.Request })
            {
                callerCts.Cancel();
            }
        };

        TraversalClient client = new(session);
        Exception? ex = await Record.ExceptionAsync(() =>
            client.ConnectAsync(2UL, new IPEndPoint(IPAddress.Loopback, 9), TimeSpan.FromSeconds(30), callerCts.Token));

        _ = Assert.IsAssignableFrom<OperationCanceledException>(ex);
    }

    [Fact]
    public async Task ConnectAsync_WhenPeerNeverAnswersWithinTimeout_ThrowsTimeoutException()
    {
        FakeTraversalSession session = new();
        TraversalClient client = new(session);

        _ = await Assert.ThrowsAsync<TimeoutException>(() =>
            client.ConnectAsync(2UL, new IPEndPoint(IPAddress.Loopback, 9), TimeSpan.FromMilliseconds(100)));
    }

    [Fact]
    public async Task ConnectAsync_WhenCallerCancelsDuringHolePunch_ThrowsOperationCanceledExceptionPromptly()
    {
        // The candidate receives probes but never answers, so the hole punch would run its whole window.
        using UdpClient candidate = new(new IPEndPoint(IPAddress.Loopback, 0));
        IPEndPoint candidateEndpoint = (IPEndPoint)candidate.Client.LocalEndPoint!;

        bool reflectorRequested = false;
        FakeTraversalSession session = new();
        session.OnSend = packet =>
        {
            if (packet is PeerSignal { Type: SignalType.Request } request)
            {
                session.Deliver(CreateIPv4CandidateOffer(request.TargetPeerId, candidateEndpoint));
            }
            else if (packet is ReflectorInit)
            {
                reflectorRequested = true;
            }
        };

        using CancellationTokenSource callerCts = new();
        TraversalClient client = new(session);
        Task<TraversalSocket> connect = client.ConnectAsync(
            2UL,
            new IPEndPoint(IPAddress.Loopback, 9),
            TimeSpan.FromSeconds(30),
            callerCts.Token);

        // Cancel once the first probe proves the hole punch is under way.
        using CancellationTokenSource receiveCts = new(TimeSpan.FromSeconds(5));
        _ = await candidate.ReceiveAsync(receiveCts.Token);
        Stopwatch sinceCancel = Stopwatch.StartNew();
        callerCts.Cancel();

        Exception? ex = await Record.ExceptionAsync(() => connect);
        sinceCancel.Stop();

        _ = Assert.IsAssignableFrom<OperationCanceledException>(ex);
        Assert.False(reflectorRequested, "a reflector allocation was requested after the caller cancelled");
        Assert.True(sinceCancel.Elapsed < TimeSpan.FromSeconds(2), $"cancellation took {sinceCancel.Elapsed} to be observed");
    }

    [Fact]
    public async Task ConnectAsync_WhenTimeoutElapsesDuringHolePunch_ThrowsTimeoutExceptionWithinTimeout()
    {
        // The candidate never answers, so the hole punch would run its whole three-second window.
        using UdpClient candidate = new(new IPEndPoint(IPAddress.Loopback, 0));
        IPEndPoint candidateEndpoint = (IPEndPoint)candidate.Client.LocalEndPoint!;

        FakeTraversalSession session = new() { HonorCancellation = true };
        session.OnSend = packet =>
        {
            if (packet is PeerSignal { Type: SignalType.Request } request)
            {
                session.Deliver(CreateIPv4CandidateOffer(request.TargetPeerId, candidateEndpoint));
            }
        };

        TraversalClient client = new(session);
        Stopwatch elapsed = Stopwatch.StartNew();
        Exception? ex = await Record.ExceptionAsync(() =>
            client.ConnectAsync(2UL, new IPEndPoint(IPAddress.Loopback, 9), TimeSpan.FromMilliseconds(500)));
        elapsed.Stop();

        _ = Assert.IsType<TimeoutException>(ex);
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(2), $"ConnectAsync ran for {elapsed.Elapsed} with a 500 ms timeout");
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
