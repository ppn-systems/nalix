// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Nalix.SDK.Traversal.Tests.TestSupport;
using Nalix.Traversal.Packets;

namespace Nalix.SDK.Traversal.Tests;

/// <summary>
/// Verifies that <see cref="TraversalClient"/> can open its UDP sockets towards IPv6 endpoints, for the hole punch and
/// for the reflector fallback. Skipped on hosts without IPv6 loopback.
/// </summary>
public sealed class TraversalClientIPv6Tests
{
    private const ulong TargetPeerId = 2UL;
    private const ulong ReflectorToken = 0x600D600DUL;

    [Fact]
    public async Task ConnectAsync_WhenCandidateIsIPv6_HolePunchesWithoutReflector()
    {
        using UdpClient candidate = BindIPv6LoopbackOrSkip();
        using UdpClient reflector = new(new IPEndPoint(IPAddress.Loopback, 0));
        IPEndPoint candidateEndpoint = (IPEndPoint)candidate.Client.LocalEndPoint!;

        // The candidate answers the first probe it receives, which completes the hole punch.
        Task responder = Task.Run(async () =>
        {
            UdpReceiveResult probe = await candidate.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(10));
            _ = await candidate.SendAsync(new byte[] { 1 }, probe.RemoteEndPoint);
        });

        FakeTraversalSession session = new();
        session.OnSend = packet =>
        {
            switch (packet)
            {
                case PeerSignal request when request.Type == SignalType.Request:
                    session.Deliver(CreateCandidateOffer(request.TargetPeerId, candidateEndpoint));
                    break;

                case ReflectorInit init:
                    session.Deliver(new ReflectorAllocated { ReflectorToken = ReflectorToken, Success = true, PeerId = TargetPeerId, RequestNonce = init.RequestNonce });
                    break;
            }
        };

        TraversalClient client = new(session);
        using TraversalSocket socket = await client.ConnectAsync(
            TargetPeerId,
            (IPEndPoint)reflector.Client.LocalEndPoint!,
            TimeSpan.FromSeconds(30));

        Assert.False(socket.IsReflected);
        await responder.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ConnectAsync_WhenReflectorIsIPv6_SendsThroughTheReflector()
    {
        using UdpClient reflector = BindIPv6LoopbackOrSkip();
        FakeTraversalSession session = new();
        session.OnSend = packet =>
        {
            switch (packet)
            {
                case PeerSignal request when request.Type == SignalType.Request:
                    // A link-local address without a scope id cannot be reached, so the client falls back to the reflector.
                    session.Deliver(CreateCandidateOffer(request.TargetPeerId, new IPEndPoint(IPAddress.Parse("fe80::1"), 9)));
                    break;

                case ReflectorInit init:
                    session.Deliver(new ReflectorAllocated { ReflectorToken = ReflectorToken, Success = true, PeerId = TargetPeerId, RequestNonce = init.RequestNonce });
                    break;
            }
        };

        TraversalClient client = new(session);
        using TraversalSocket socket = await client.ConnectAsync(
            TargetPeerId,
            (IPEndPoint)reflector.Client.LocalEndPoint!,
            TimeSpan.FromSeconds(30));

        _ = await socket.SendAsync(new byte[] { 1, 2, 3 }).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        UdpReceiveResult received = await reflector.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(socket.IsReflected);
        Assert.Equal(ReflectorToken, BinaryPrimitives.ReadUInt64LittleEndian(received.Buffer));
    }

    private static UdpClient BindIPv6LoopbackOrSkip()
    {
        try
        {
            return new UdpClient(new IPEndPoint(IPAddress.IPv6Loopback, 0));
        }
        catch (SocketException)
        {
            Assert.Skip("IPv6 loopback is not available on this host.");
            throw;
        }
    }

    private static PeerSignal CreateCandidateOffer(ulong targetPeerId, IPEndPoint candidate)
    {
        // The address split into the two halves PeerSignal carries.
        byte[] address = candidate.Address.GetAddressBytes();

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
