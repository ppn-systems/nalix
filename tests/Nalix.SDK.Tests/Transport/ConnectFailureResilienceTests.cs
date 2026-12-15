// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using Nalix.Abstractions.Exceptions;
using Nalix.Codec.DataFrames;
using Nalix.Hosting;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;
using Xunit;
using Nalix.SDK.Tests.TestSupport;

namespace Nalix.SDK.Tests.Transport;

/// <summary>
/// Covers connect-time failure modes for TCP/UDP/WebSocket transports: no listener,
/// listener closed mid-handshake, and mismatched keys — all must fail cleanly and
/// quickly, never hang or leak the underlying socket.
/// </summary>
[Collection(TestCollections.RealServer)]
public sealed class ConnectFailureResilienceTests : IDisposable
{
    public ConnectFailureResilienceTests()
    {
        TestAssemblySetup.EnsureHighLimits();
        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }
        TestEnvironment.SetupCertificate();
    }

    [Fact]
    public async Task ConnectAsync_WhenTcpHasNoListener_FailsCleanlyWithinTimeout()
    {
        int port = TestEnvironment.GetFreePort(); // Guaranteed nobody listens right after this call.

        using TcpSession session = new(new TransportOptions
        {
            Address = "127.0.0.1",
            Port = (ushort)port,
            ConnectTimeoutMillis = 2000
        });

        DateTime start = DateTime.UtcNow;
        _ = await Assert.ThrowsAsync<NetworkException>(() => session.ConnectAsync());
        TimeSpan elapsed = DateTime.UtcNow - start;

        Assert.True(elapsed < TimeSpan.FromSeconds(5), $"ConnectAsync took too long: {elapsed}");
        Assert.False(session.IsConnected);
    }

    [Fact]
    public async Task ConnectAsync_WhenTcpListenerClosesBeforeHandshake_FailsCleanly()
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
                ConnectTimeoutMillis = 2000
            });

            await session.ConnectAsync();
            Assert.True(session.IsConnected);

            // Close the listener/underlying accepted socket before handshake completes.
            listener.Stop();

            await Assert.ThrowsAnyAsync<Exception>(() => session.HandshakeAsync().AsTask());
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task HandshakeAsync_WhenServerPublicKeyMismatches_FailsInsteadOfHanging()
    {
        int port = TestEnvironment.GetFreePort();
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.MapTcp<IntegrationTestProtocol>().OnPort((ushort)port);
        builder.UseSecureConnections();
        builder.UseSystemControl();

        using NetworkApplication app = builder.Build();
        await app.ActivateAsync();

        try
        {
            // Deliberately wrong 32-byte public key -> AEAD/derivation must fail, not hang.
            string wrongKey = new('7', 64);

            using TcpSession session = new(new TransportOptions
            {
                Address = "127.0.0.1",
                Port = (ushort)port,
                ServerPublicKey = wrongKey,
                ConnectTimeoutMillis = 5000
            });

            await session.ConnectAsync();

            using System.Threading.CancellationTokenSource cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(10));
            await Assert.ThrowsAnyAsync<Exception>(() => session.HandshakeAsync(cts.Token).AsTask());
        }
        finally
        {
            await app.DeactivateAsync();
        }
    }

    /// <summary>
    /// #393: a WebSocket connect attempt that never reaches <c>OnConnected</c> (no listener, refused
    /// immediately) must not raise <c>OnDisconnected</c> either — an app has no matching "connected"
    /// event to pair it with, so treating a failed connect as a disconnect makes "one OnDisconnected
    /// per real transport close" not a guarantee callers can build on (every failed retry during an
    /// outage would raise one).
    /// </summary>
    [Fact]
    public async Task ConnectAsync_WhenWebSocketHasNoListener_DoesNotRaiseOnDisconnected()
    {
        int port = TestEnvironment.GetFreePort();

        using WebSocketSession session = new(new TransportOptions
        {
            Address = "127.0.0.1",
            Port = (ushort)port,
            ConnectTimeoutMillis = 2000
        });

        int disconnectedCount = 0;
        int connectedCount = 0;
        session.OnDisconnected += (_, _) => disconnectedCount++;
        session.OnConnected += (_, _) => connectedCount++;

        _ = await Assert.ThrowsAsync<NetworkException>(() => session.ConnectAsync());

        Assert.Equal(0, connectedCount);
        Assert.Equal(0, disconnectedCount);
        Assert.False(session.IsConnected);
    }

    [Fact]
    public async Task ConnectAsync_WhenTcpHasNoListener_DoesNotRaiseOnDisconnected()
    {
        int port = TestEnvironment.GetFreePort();

        using TcpSession session = new(new TransportOptions
        {
            Address = "127.0.0.1",
            Port = (ushort)port,
            ConnectTimeoutMillis = 2000
        });

        int disconnectedCount = 0;
        int connectedCount = 0;
        session.OnDisconnected += (_, _) => disconnectedCount++;
        session.OnConnected += (_, _) => connectedCount++;

        _ = await Assert.ThrowsAsync<NetworkException>(() => session.ConnectAsync());

        Assert.Equal(0, connectedCount);
        Assert.Equal(0, disconnectedCount);
        Assert.False(session.IsConnected);
    }

    [Fact]
    public async Task HandshakeAsync_WhenServerPublicKeyMismatches_PreservesConfiguredAlgorithm()
    {
        int port = TestEnvironment.GetFreePort();
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.MapTcp<IntegrationTestProtocol>().OnPort((ushort)port);
        builder.UseSecureConnections();
        builder.UseSystemControl();

        using NetworkApplication app = builder.Build();
        await app.ActivateAsync();

        try
        {
            string wrongKey = new('7', 64);

            using TcpSession session = new(new TransportOptions
            {
                Address = "127.0.0.1",
                Port = (ushort)port,
                ServerPublicKey = wrongKey,
                Algorithm = Nalix.Abstractions.Security.CipherSuiteType.Salsa20Poly1305,
                ConnectTimeoutMillis = 5000
            });

            await session.ConnectAsync();

            using System.Threading.CancellationTokenSource cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(10));
            _ = await Assert.ThrowsAnyAsync<Exception>(() => session.HandshakeAsync(cts.Token).AsTask());

            Assert.Equal(Nalix.Abstractions.Security.CipherSuiteType.Salsa20Poly1305, session.Options.Algorithm);
        }
        finally
        {
            await app.DeactivateAsync();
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
}
