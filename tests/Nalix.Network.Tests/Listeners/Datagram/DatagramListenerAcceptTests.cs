// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using FluentAssertions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Datagrams;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Environment.Datagrams;
using Nalix.Environment.Memory;
using Nalix.Environment.Options;
using Nalix.Network.Listeners.Datagram;
using Nalix.Network.Options;
using NSubstitute;
using Xunit;

namespace Nalix.Network.Tests.Listeners.Datagram;

public sealed class DatagramListenerAcceptTests
{
    [Fact]
    public void Accept_WhenTheProtocolClosesTheSessionInOnAccept_DoesNotCountItAsAccepted()
    {
        int refusals = 0;
        IProtocol protocol = CreateStubProtocol();
        protocol.When(p => p.OnAccept(Arg.Any<IConnection>(), Arg.Any<CancellationToken>()))
                .Do(call =>
                {
                    call.Arg<IConnection>().Disconnect("refused");
                    _ = Interlocked.Increment(ref refusals);
                });
        IConnectionHub hub = Substitute.For<IConnectionHub>();

        // One receive worker, so datagrams are routed one after the other.
        using DatagramListener listener = new(
            0, protocol, hub, new PassThroughProtectionFactory(), options: new DatagramOptions { ReceiveWorkers = 1 });
        listener.Activate();

        // The same datagram twice: the second finds neither a ticket nor a session, and the receive worker reaches it
        // only once it is done accepting the first.
        SendFirstDatagram(listener, copies: 2);

        bool refused = SpinWait.SpinUntil(() => listener.Metrics.DroppedUnknown == 1, 5_000);
        refused.Should().BeTrue("the second datagram is routed after the first one's accept finished");
        Volatile.Read(ref refusals).Should().Be(1);
        listener.SessionCount.Should().Be(0);

        listener.Metrics.TotalAccepted.Should().Be(0, "a session the protocol refused in OnAccept was not accepted");
        hub.DidNotReceive().RegisterConnection(Arg.Any<IConnection>());
    }

    [Fact]
    public void Accept_WhenTheProtocolKeepsTheSession_CountsItAndRegistersItInTheHub()
    {
        IProtocol protocol = CreateStubProtocol();
        IConnectionHub hub = Substitute.For<IConnectionHub>();

        using DatagramListener listener = new(0, protocol, hub, new PassThroughProtectionFactory());
        listener.Activate();

        SendFirstDatagram(listener);

        bool accepted = SpinWait.SpinUntil(() => listener.Metrics.TotalAccepted == 1, 5_000);
        accepted.Should().BeTrue();
        listener.SessionCount.Should().Be(1);
        hub.Received(1).RegisterConnection(Arg.Any<IConnection>());
    }

    private static void SendFirstDatagram(DatagramListener listener, int copies = 1)
    {
        PassThroughProtectionFactory protectionFactory = new();
        IConnection streamConn = CreateAuthenticatedStreamConnection();
        DatagramTicketInfo ticket = listener.IssueTicket(streamConn);

        byte[] ticketNonce = new byte[16];
        _ = BitConverter.TryWriteBytes(ticketNonce.AsSpan(0, 8), (ulong)(ticket.Nonce & ulong.MaxValue));
        _ = BitConverter.TryWriteBytes(ticketNonce.AsSpan(8, 8), (ulong)(ticket.Nonce >> 64));

        DatagramEngineOptions engineOpts = new();
        using IDatagramProtection clientProtection = protectionFactory.Create(streamConn.Secret, ticket.ConnectionId, ticketNonce, isServer: false);
        using DatagramEngine clientEngine = new(
            engineOpts, DatagramPeerLimits.From(engineOpts), clientProtection, ticket.ConnectionId,
            isServer: false, new NoOpEngineHandler(), DatagramEngine.NowMicros());

        byte[] datagram = new byte[DatagramEngine.MaxDatagramSize];
        int len = clientEngine.Poll(datagram, DatagramEngine.NowMicros(), out _);
        len.Should().BeGreaterThan(0);

        using Socket clientSocket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        clientSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        for (int i = 0; i < copies; i++)
        {
            _ = clientSocket.SendTo(datagram, 0, len, SocketFlags.None, new IPEndPoint(IPAddress.Loopback, listener.Port));
        }
    }

    private static IProtocol CreateStubProtocol()
    {
        IProtocol protocol = Substitute.For<IProtocol>();
        _ = protocol.OpCodeExtractor.Returns(Substitute.For<IOpCodeExtractor>());
        _ = protocol.FrameProcessor.Returns(Substitute.For<IFrameProcessor>());
        return protocol;
    }

    private static IConnection CreateAuthenticatedStreamConnection()
    {
        byte[] secretBytes = new byte[32];
        RandomNumberGenerator.Fill(secretBytes);

        IConnection stream = Substitute.For<IConnection>();
        _ = stream.ConnectionId.Returns(42UL);
        _ = stream.Level.Returns(PermissionLevel.ESTABLISHED);
        _ = stream.Algorithm.Returns(CipherSuiteType.Chacha20Poly1305);
        _ = stream.Secret.Returns(new Bytes32(secretBytes));
        return stream;
    }

    private sealed class NoOpEngineHandler : IDatagramEngineHandler
    {
        public void OnMessage(BufferLease message, DeliveryMethod method, byte channel) => message.Dispose();
        public void OnClosed(DatagramCloseCode code, ulong applicationCode, string reason, bool remote) { }
    }

    private sealed class PassThroughProtectionFactory : IDatagramProtectionFactory
    {
        public IDatagramProtection Create(Bytes32 sessionSecret, ulong connectionId, ReadOnlySpan<byte> ticketNonce, bool isServer)
            => new PassThroughProtection();
    }

    private sealed class PassThroughProtection : IDatagramProtection
    {
        public int TagSize => 16;
        public bool SendKeyPhase { get; private set; }
        public void Seal(ulong packetNumber, ReadOnlySpan<byte> header, ReadOnlySpan<byte> plaintext, Span<byte> destination)
        {
            plaintext.CopyTo(destination);
            destination.Slice(plaintext.Length, this.TagSize).Clear();
        }
        public bool TryOpen(ulong packetNumber, bool keyPhase, ReadOnlySpan<byte> header, ReadOnlySpan<byte> ciphertextAndTag, Span<byte> plaintext)
        {
            if (ciphertextAndTag.Length < this.TagSize)
            {
                return false;
            }

            ciphertextAndTag[..^this.TagSize].CopyTo(plaintext);
            return true;
        }
        public void UpdateSendKey() => this.SendKeyPhase = !this.SendKeyPhase;
        public void DiscardPreviousReceiveKey() { }
        public void Dispose() { }
    }
}
