// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Nalix.SDK.Traversal.Tests.TestSupport;
using Nalix.Traversal.Packets;

namespace Nalix.SDK.Traversal.Tests;

/// <summary>
/// Verifies that a reflected <see cref="TraversalSocket"/> registers with the relay as soon as it is connected. The relay
/// learns a peer's address only from a datagram that peer sends, so a peer that only receives would otherwise never get
/// anything the other peer sends.
/// </summary>
public sealed class TraversalClientReflectorRegistrationTests
{
    private const ulong TargetPeerId = 2UL;
    private const ulong Token = 0x600D600DUL;

    [Fact]
    public async Task ConnectAsync_WhenFallingBackToReflector_SendsTokenOnlyRegistrationBeforeReturning()
    {
        using UdpClient reflector = new(new IPEndPoint(IPAddress.Loopback, 0));
        FakeTraversalSession session = new();
        TraversalClient client = new(session);

        session.OnSend = packet =>
        {
            switch (packet)
            {
                case PeerSignal request when request.Type == SignalType.Request:
                    // A link-local IPv6 address carries no scope id here, so no socket can be opened for it and the
                    // client falls back to the reflector at once.
                    session.Deliver(CreateCandidateOffer(request.TargetPeerId, IPAddress.Parse("fe80::1"), 9));
                    break;

                case ReflectorInit init:
                    session.Deliver(new ReflectorAllocated { ReflectorToken = Token, Success = true, PeerId = TargetPeerId, RequestNonce = init.RequestNonce });
                    break;
            }
        };

        using TraversalSocket socket = await client.ConnectAsync(
            TargetPeerId,
            (IPEndPoint)reflector.Client.LocalEndPoint!,
            TimeSpan.FromSeconds(30));

        // The caller has sent nothing: the datagram is the client's own registration, the token with no payload.
        UdpReceiveResult received = await reflector.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(socket.IsReflected);
        Assert.Equal(sizeof(ulong), received.Buffer.Length);
        Assert.Equal(Token, BinaryPrimitives.ReadUInt64LittleEndian(received.Buffer));
        Assert.Equal(((IPEndPoint)socket.Client.Client.LocalEndPoint!).Port, received.RemoteEndPoint.Port);
    }

    private static PeerSignal CreateCandidateOffer(ulong targetPeerId, IPAddress ipv6, ushort port)
    {
        byte[] address = ipv6.GetAddressBytes();

        return new PeerSignal
        {
            Type = SignalType.CandidateOffer,
            TargetPeerId = targetPeerId,
            AddressLow = BinaryPrimitives.ReadUInt64LittleEndian(address),
            AddressHigh = BinaryPrimitives.ReadUInt64LittleEndian(address.AsSpan(8)),
            Port = port,
        };
    }
}
