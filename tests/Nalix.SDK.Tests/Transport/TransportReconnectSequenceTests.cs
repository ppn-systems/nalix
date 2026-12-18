// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Concurrency;
using Nalix.Abstractions.Networking;
using Nalix.Environment.Configuration;
using Nalix.Environment.Sequencing;
using Nalix.Network.Connections;
using Nalix.Network.Listeners.Web;
using Nalix.Network.Options;
using Nalix.Network.Protocols;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;
using Nalix.SDK.Tests.TestSupport;

namespace Nalix.SDK.Tests.Transport;

[Collection(TestCollections.RealServer)]
public sealed class TransportReconnectSequenceTests : IDisposable
{
    [Fact]
    public async Task ConnectAsync_AfterStaleTcpSocket_KeepsSendSequenceForResume()
    {
        int port = TestEnvironment.GetFreePort();
        TcpListener listener = new(IPAddress.Loopback, port);
        listener.Start();

        try
        {
            using TcpSession session = new(new TransportOptions { Address = "127.0.0.1", Port = (ushort)port });

            // Not connected yet: the frame is encrypted (taking a sequence number) but cannot be delivered.
            _ = await Assert.ThrowsAsync<Nalix.Abstractions.Exceptions.NetworkException>(() => session.SendAsync(new byte[] { 1 }, encrypt: true));
            Assert.Equal(1u, CurrentSendSequence(session));

            Task<Socket> acceptTask = listener.AcceptSocketAsync();
            await session.ConnectAsync();
            using Socket accepted = await acceptTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1u, CurrentSendSequence(session));
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task HandshakeAsync_WhenItFailsBeforeANewKey_KeepsSequenceOfTheResumableSession()
    {
        int port = TestEnvironment.GetFreePort();
        TcpListener listener = new(IPAddress.Loopback, port);
        listener.Start();

        try
        {
            using TcpSession session = new(new TransportOptions
            {
                Address = "127.0.0.1",
                Port = (ushort)port,
                ConnectTimeoutMillis = 300,
                AllowTofu = true,
            });

            // An earlier session that can still be resumed: its key, its token and one frame sent under that key.
            byte[] secret = new byte[Nalix.Abstractions.Primitives.Bytes32.Size];
            secret[0] = 7;
            session.State.Secret = new Nalix.Abstractions.Primitives.Bytes32(secret);
            session.State.SessionToken = 42;
            _ = await Assert.ThrowsAsync<Nalix.Abstractions.Exceptions.NetworkException>(() => session.SendAsync(new byte[] { 1 }, encrypt: true));
            Assert.Equal(1u, CurrentSendSequence(session));

            Task<Socket> acceptTask = listener.AcceptSocketAsync();
            await session.ConnectAsync();
            using Socket accepted = await acceptTask.WaitAsync(TimeSpan.FromSeconds(5));

            // The server never answers, so the handshake fails before a new key is agreed.
            _ = await Assert.ThrowsAsync<TimeoutException>(() => session.HandshakeAsync().AsTask());

            // The old session is still resumable, and a resume restores the server's counters for it,
            // so the client must keep sending after the frames it already sent under the old key.
            Assert.Equal(42ul, session.State.SessionToken);
            Assert.False(session.State.Secret.IsZero);
            Assert.Equal(1u, CurrentSendSequence(session));
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task ConnectAsync_AfterStaleWebSocket_KeepsSendSequenceForResume()
    {
        ushort port = (ushort)TestEnvironment.GetFreePort();
        NetworkWebSocketOptions wsOptions = ConfigurationManager.Instance.Get<NetworkWebSocketOptions>();
        string previousHost = wsOptions.Host;
        wsOptions.Host = "127.0.0.1";

        try
        {
            using IConnectionHub hub = new ConnectionHub();
            IConnectionGuard guard = Nalix.Framework.Injection.InstanceManager.Instance.GetOrCreateInstance<Nalix.Network.RateLimiting.ConnectionGuard>();
            using TestWebSocketListener server = new(port, "/ws/", new NoOpProtocol(), hub, guard);
            server.Activate();
            await Task.Delay(500);

            using WebSocketSession session = new(
                new TransportOptions { Address = "127.0.0.1", Port = port },
                new WebSocketTransportOptions { Path = "/ws/" });

            // Not connected yet: the frame is encrypted (taking a sequence number) but cannot be delivered.
            _ = await Assert.ThrowsAsync<Nalix.Abstractions.Exceptions.NetworkException>(() => session.SendAsync(new byte[] { 1 }, encrypt: true));
            Assert.Equal(1u, CurrentSendSequence(session));

            await session.ConnectAsync();

            Assert.Equal(1u, CurrentSendSequence(session));
            server.Deactivate();
        }
        finally
        {
            wsOptions.Host = previousHost;
        }
    }

    // Subscribes to every SDK diagnostic while these tests run, so the diagnostics on the reconnect, resume,
    // handshake and request paths they take are built and written (and cannot throw) instead of skipped.
    private readonly DiagnosticCapture _diagnostics = new(string.Empty);

    public void Dispose()
    {
        _diagnostics.Dispose();
        Nalix.Framework.Injection.InstanceManager.Instance.Clear(dispose: false);
    }

    private static uint CurrentSendSequence(object session)
    {
        object sender = session.GetType().GetField("_sender", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
        return ((SequenceCounter)sender.GetType().GetProperty("Sequence", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(sender)!).Current();
    }

    private sealed class TestWebSocketListener(ushort port, string path, IProtocol protocol, IConnectionHub hub, IConnectionGuard guard)
        : WebSocketListenerBase(port, path, protocol, hub, guard);

    [Nalix.Abstractions.Injection.Injectable]
    public sealed class NoOpProtocol : Protocol
    {
        private sealed class NoOpFrameProcessor : IFrameProcessor
        {
            public void ProcessFrame(object? sender, IConnectionEventArgs args) { }
        }

        private sealed class NoOpOpCodeExtractor : Nalix.Abstractions.Networking.Protocols.IOpCodeExtractor
        {
            public ushort Extract(ReadOnlySpan<byte> payload) => 0;
        }

        public override IFrameProcessor FrameProcessor { get; } = new NoOpFrameProcessor();
        public override Nalix.Abstractions.Networking.Protocols.IOpCodeExtractor OpCodeExtractor { get; } = new NoOpOpCodeExtractor();

        public NoOpProtocol() => this.SetConnectionAcceptance(true);

        public override void ProcessMessage(object? sender, IConnectionEventArgs args) { }
    }
}
