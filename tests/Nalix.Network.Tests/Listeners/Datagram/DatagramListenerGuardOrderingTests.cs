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
using NSubstitute;
using Xunit;

namespace Nalix.Network.Tests.Listeners.Datagram;

public sealed class DatagramListenerGuardOrderingTests
{
    [Fact]
    public void TryPromote_WhenGuardRejects_DoesNotSendUdpResponseBeforeRejection()
    {
        IConnectionGuard guard = Substitute.For<IConnectionGuard>();
        guard.TryAccept(Arg.Any<IPEndPoint>()).Returns(false);

        PassThroughProtectionFactory protectionFactory = new();
        using DatagramListener listener = new(
            0, CreateStubProtocol(), Substitute.For<IConnectionHub>(), protectionFactory, guard: guard);
        listener.Activate();

        IConnection streamConn = CreateAuthenticatedStreamConnection();
        DatagramTicketInfo ticket = listener.IssueTicket(streamConn);

        byte[] ticketNonce = new byte[16];
        BitConverter.TryWriteBytes(ticketNonce.AsSpan(0, 8), (ulong)(ticket.Nonce & ulong.MaxValue));
        BitConverter.TryWriteBytes(ticketNonce.AsSpan(8, 8), (ulong)(ticket.Nonce >> 64));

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
        clientSocket.ReceiveTimeout = 250;

        EndPoint serverEp = new IPEndPoint(IPAddress.Loopback, listener.Port);
        _ = clientSocket.SendTo(datagram, 0, len, SocketFlags.None, serverEp);

        bool guardRejected = SpinWait.SpinUntil(() => listener.Metrics.TotalGuardRejections >= 1, 5_000);
        guardRejected.Should().BeTrue("the guard should reject the datagram session during TryPromote");
        listener.SessionCount.Should().Be(0);

        byte[] reply = new byte[DatagramEngine.MaxDatagramSize];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
        SocketException? recvEx = null;
        try
        {
            _ = clientSocket.ReceiveFrom(reply, ref remote);
        }
        catch (SocketException ex)
        {
            recvEx = ex;
        }

        recvEx.Should().NotBeNull("no UDP response bytes may be flushed before _guard.TryAccept succeeds");
        recvEx!.SocketErrorCode.Should().Be(SocketError.TimedOut);
    }

    [Fact]
    public void TryPromote_WhenGuardAccepts_FlushesUdpResponseAndEstablishesSession()
    {
        IConnectionGuard guard = Substitute.For<IConnectionGuard>();
        guard.TryAccept(Arg.Any<IPEndPoint>()).Returns(true);

        PassThroughProtectionFactory protectionFactory = new();
        using DatagramListener listener = new(
            0, CreateStubProtocol(), Substitute.For<IConnectionHub>(), protectionFactory, guard: guard);
        listener.Activate();

        IConnection streamConn = CreateAuthenticatedStreamConnection();
        DatagramTicketInfo ticket = listener.IssueTicket(streamConn);

        byte[] ticketNonce = new byte[16];
        BitConverter.TryWriteBytes(ticketNonce.AsSpan(0, 8), (ulong)(ticket.Nonce & ulong.MaxValue));
        BitConverter.TryWriteBytes(ticketNonce.AsSpan(8, 8), (ulong)(ticket.Nonce >> 64));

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
        clientSocket.ReceiveTimeout = 2_000;

        EndPoint serverEp = new IPEndPoint(IPAddress.Loopback, listener.Port);
        _ = clientSocket.SendTo(datagram, 0, len, SocketFlags.None, serverEp);

        bool accepted = SpinWait.SpinUntil(() => listener.SessionCount == 1, 5_000);
        accepted.Should().BeTrue();

        byte[] reply = new byte[DatagramEngine.MaxDatagramSize];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
        int replyLen = clientSocket.ReceiveFrom(reply, ref remote);
        replyLen.Should().BeGreaterThan(0, "an accepted datagram session must flush its handshake reply");
    }

    private static IProtocol CreateStubProtocol()
    {
        IProtocol protocol = Substitute.For<IProtocol>();
        protocol.OpCodeExtractor.Returns(Substitute.For<IOpCodeExtractor>());
        protocol.FrameProcessor.Returns(Substitute.For<IFrameProcessor>());
        return protocol;
    }

    private static IConnection CreateAuthenticatedStreamConnection()
    {
        byte[] secretBytes = new byte[32];
        RandomNumberGenerator.Fill(secretBytes);

        IConnection stream = Substitute.For<IConnection>();
        stream.ConnectionId.Returns(42UL);
        stream.Level.Returns(PermissionLevel.ESTABLISHED);
        stream.Algorithm.Returns(CipherSuiteType.Chacha20Poly1305);
        stream.Secret.Returns(new Bytes32(secretBytes));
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
