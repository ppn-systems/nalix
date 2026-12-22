// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking;
using Nalix.Traversal.Reflector;
using NSubstitute;

namespace Nalix.Traversal.Tests.Reflector;

/// <summary>
/// The Reflector relays raw datagrams on its own socket: the first two distinct senders of a token become
/// the session peers and their datagrams are forwarded unchanged to each other.
/// </summary>
public sealed class ReflectorRelayTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task Relay_WhenBothPeersSend_ForwardsDatagramsBetweenThem()
    {
        ReflectorManager manager = new();
        ulong token = manager.CreateSession(1UL, 2UL, Substitute.For<IConnection>());

        using ReflectorRelay relay = new(manager, port: 0);
        relay.Activate();
        IPEndPoint relayEndPoint = new(IPAddress.Loopback, ((IPEndPoint)relay.LocalEndPoint!).Port);

        using UdpClient peerA = new(new IPEndPoint(IPAddress.Loopback, 0));
        using UdpClient peerB = new(new IPEndPoint(IPAddress.Loopback, 0));

        // Peer A registers first; nothing to forward to yet.
        _ = await peerA.SendAsync(Datagram(token, 0xA0), relayEndPoint);
        await WaitUntilAsync(() => manager.TryGetSession(token, out ReflectorSession? s) && s.PeerAEndPoint is not null);

        byte[] fromB = Datagram(token, 0xB1);
        _ = await peerB.SendAsync(fromB, relayEndPoint);
        UdpReceiveResult atA = await peerA.ReceiveAsync().WaitAsync(s_timeout);
        Assert.Equal(fromB, atA.Buffer);

        byte[] fromA = Datagram(token, 0xA2);
        _ = await peerA.SendAsync(fromA, relayEndPoint);
        UdpReceiveResult atB = await peerB.ReceiveAsync().WaitAsync(s_timeout);
        Assert.Equal(fromA, atB.Buffer);

        Assert.True(manager.TryGetSession(token, out ReflectorSession? session));
        Assert.Equal(((IPEndPoint)peerA.Client.LocalEndPoint!).Port, session.PeerAEndPoint!.Port);
        Assert.Equal(((IPEndPoint)peerB.Client.LocalEndPoint!).Port, session.PeerBEndPoint!.Port);
    }

    [Fact]
    public void TryRelay_WhenThirdAddressUsesToken_Drops()
    {
        ReflectorManager manager = new();
        ulong token = manager.CreateSession(1UL, 2UL, Substitute.For<IConnection>());
        using ReflectorRelay relay = new(manager, port: 0);

        SocketAddress a = new IPEndPoint(IPAddress.Loopback, 1001).Serialize();
        SocketAddress b = new IPEndPoint(IPAddress.Loopback, 1002).Serialize();
        SocketAddress c = new IPEndPoint(IPAddress.Loopback, 1003).Serialize();
        byte[] datagram = Datagram(token, 1);

        Assert.False(relay.TryRelay(datagram, a, out _));
        Assert.True(relay.TryRelay(datagram, b, out SocketAddress? toA));
        Assert.Equal(a, toA);
        Assert.False(relay.TryRelay(datagram, c, out _));
    }

    [Fact]
    public void TryRelay_WhenDatagramIsOnlyTheToken_LearnsSenderWithoutForwarding()
    {
        ReflectorManager manager = new();
        ulong token = manager.CreateSession(1UL, 2UL, Substitute.For<IConnection>());
        using ReflectorRelay relay = new(manager, port: 0);

        SocketAddress a = new IPEndPoint(IPAddress.Loopback, 1001).Serialize();
        SocketAddress b = new IPEndPoint(IPAddress.Loopback, 1002).Serialize();

        Assert.False(relay.TryRelay(Registration(token), a, out _));
        Assert.False(relay.TryRelay(Registration(token), b, out _));

        Assert.True(manager.TryGetSession(token, out ReflectorSession? session));
        Assert.Equal(1001, session.PeerAEndPoint!.Port);
        Assert.Equal(1002, session.PeerBEndPoint!.Port);
        Assert.True(relay.TryRelay(Datagram(token, 1), a, out SocketAddress? toB));
        Assert.Equal(b, toB);
    }

    [Fact]
    public async Task Relay_WhenBothPeersRegisterBeforeSending_DeliversTheFirstPayloadDatagram()
    {
        ReflectorManager manager = new();
        ulong token = manager.CreateSession(1UL, 2UL, Substitute.For<IConnection>());

        using ReflectorRelay relay = new(manager, port: 0);
        relay.Activate();
        IPEndPoint relayEndPoint = new(IPAddress.Loopback, ((IPEndPoint)relay.LocalEndPoint!).Port);

        using UdpClient peerA = new(new IPEndPoint(IPAddress.Loopback, 0));
        using UdpClient peerB = new(new IPEndPoint(IPAddress.Loopback, 0));

        // Each peer registers with a token-only datagram, as TraversalClient does when it connects to the relay.
        _ = await peerA.SendAsync(Registration(token), relayEndPoint);
        await WaitUntilAsync(() => manager.TryGetSession(token, out ReflectorSession? s) && s.PeerAEndPoint is not null);
        _ = await peerB.SendAsync(Registration(token), relayEndPoint);
        await WaitUntilAsync(() => manager.TryGetSession(token, out ReflectorSession? s) && s.PeerBEndPoint is not null);

        // Peer A only receives: the first datagram it gets is B's payload, not B's registration.
        byte[] fromB = Datagram(token, 0xB1);
        _ = await peerB.SendAsync(fromB, relayEndPoint);
        UdpReceiveResult atA = await peerA.ReceiveAsync().WaitAsync(s_timeout);
        Assert.Equal(fromB, atA.Buffer);
    }

    [Fact]
    public void TryRelay_WhenTokenIsUnknownOrDatagramTooShort_Drops()
    {
        ReflectorManager manager = new();
        using ReflectorRelay relay = new(manager, port: 0);
        SocketAddress sender = new IPEndPoint(IPAddress.Loopback, 1001).Serialize();

        Assert.False(relay.TryRelay(Datagram(0xDEADUL, 1), sender, out _));
        Assert.False(relay.TryRelay(new byte[7], sender, out _));
    }

    [Fact]
    public async Task Relay_WhenTransientSocketExceptionOccurs_SurvivesAndContinuesRelaying()
    {
        ReflectorManager manager = new();
        ulong token = manager.CreateSession(10UL, 20UL, Substitute.For<IConnection>());

        using ReflectorRelay relay = new(manager, port: 0);
        int callCount = 0;
        relay.ReceiveFromOverride = (socket, buf, addr, ct) =>
        {
            if (Interlocked.Increment(ref callCount) == 1)
            {
                throw new SocketException((int)SocketError.NetworkReset);
            }

            return socket.ReceiveFromAsync(buf, SocketFlags.None, addr, ct);
        };

        relay.Activate();
        IPEndPoint relayEndPoint = new(IPAddress.Loopback, ((IPEndPoint)relay.LocalEndPoint!).Port);

        using UdpClient peerA = new(new IPEndPoint(IPAddress.Loopback, 0));
        using UdpClient peerB = new(new IPEndPoint(IPAddress.Loopback, 0));

        _ = await peerA.SendAsync(Datagram(token, 0xC1), relayEndPoint);
        await WaitUntilAsync(() => manager.TryGetSession(token, out ReflectorSession? s) && s.PeerAEndPoint is not null);

        byte[] fromB = Datagram(token, 0xD2);
        _ = await peerB.SendAsync(fromB, relayEndPoint);
        UdpReceiveResult atA = await peerA.ReceiveAsync().WaitAsync(s_timeout);
        Assert.Equal(fromB, atA.Buffer);
    }

    [Fact]
    public async Task Relay_WhenDatagramIsLargerThanIPv4Allows_NeverForwardsItTruncated()
    {
        const byte OversizeMarker = 0xEE;
        const int OversizeLength = 65_520; // A legal UDP payload over IPv6, above the IPv4 maximum of 65,507.

        ReflectorManager manager = new();
        ulong token = manager.CreateSession(30UL, 40UL, Substitute.For<IConnection>());

        using ReflectorRelay relay = new(manager, port: 0);

        // Stands in for an IPv6 peer: a datagram marked OversizeMarker arrives as OversizeLength bytes, and like the
        // Linux kernel the receive keeps only what fits in the relay's buffer, without reporting an error.
        relay.ReceiveFromOverride = async (socket, buf, addr, ct) =>
        {
            byte[] wire = new byte[64];
            int received = await socket.ReceiveFromAsync(wire, SocketFlags.None, addr, ct);
            if (received < 9 || wire[8] != OversizeMarker)
            {
                wire.AsSpan(0, received).CopyTo(buf.Span);
                return received;
            }

            byte[] oversize = new byte[OversizeLength];
            wire.AsSpan(0, 9).CopyTo(oversize);
            int kept = Math.Min(OversizeLength, buf.Length);
            oversize.AsSpan(0, kept).CopyTo(buf.Span);
            return kept;
        };

        relay.Activate();
        IPEndPoint relayEndPoint = new(IPAddress.Loopback, ((IPEndPoint)relay.LocalEndPoint!).Port);

        using UdpClient peerA = new(new IPEndPoint(IPAddress.Loopback, 0));
        using UdpClient peerB = new(new IPEndPoint(IPAddress.Loopback, 0));

        _ = await peerA.SendAsync(Datagram(token, 0xA0), relayEndPoint);
        await WaitUntilAsync(() => manager.TryGetSession(token, out ReflectorSession? s) && s.PeerAEndPoint is not null);

        // The oversize datagram cannot reach an IPv4 peer whole, so it must be dropped, not cut to 65,507 bytes.
        _ = await peerB.SendAsync(Datagram(token, OversizeMarker), relayEndPoint);
        byte[] next = Datagram(token, 0xB1);
        _ = await peerB.SendAsync(next, relayEndPoint);

        UdpReceiveResult atA = await peerA.ReceiveAsync().WaitAsync(s_timeout);
        Assert.Equal(next, atA.Buffer);
    }

    private static byte[] Datagram(ulong token, byte marker)
    {
        byte[] datagram = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(datagram, token);
        datagram[8] = marker;
        return datagram;
    }

    private static byte[] Registration(ulong token)
    {
        byte[] datagram = new byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64LittleEndian(datagram, token);
        return datagram;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using CancellationTokenSource cts = new(s_timeout);
        while (!condition())
        {
            await Task.Delay(10, cts.Token);
        }
    }
}
