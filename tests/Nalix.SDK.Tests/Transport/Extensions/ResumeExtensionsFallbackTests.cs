// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.Hosting;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;
using Nalix.SDK.Tests.TestSupport;
using Xunit;

namespace Nalix.SDK.Tests.Transport.Extensions;

[Collection(TestCollections.RealServer)]
public sealed class ResumeExtensionsFallbackTests : IDisposable
{
    public ResumeExtensionsFallbackTests()
    {
        TestAssemblySetup.EnsureHighLimits();
        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }
    }

    [Fact]
    public async Task ConnectWithResumeDetailedAsync_WhenResumeIsRejected_FallsBackToHandshakeWithoutExtraEvents()
    {
        int port = TestEnvironment.GetFreePort();
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.MapTcp<IntegrationTestProtocol>().OnPort((ushort)port);
        builder.UseSecureConnections();
        builder.UseSystemControl();
        builder.UseSessions();

        using NetworkApplication app = builder.Build();
        await app.ActivateAsync();

        try
        {
            using TcpSession session = new(new TransportOptions
            {
                Address = "127.0.0.1",
                Port = (ushort)port,
                ServerPublicKey = TestEnvironment.GetServerPublicKey(),
                ResumeEnabled = true,
                ResumeFallbackToHandshake = true
            });

            // Populate an unknown/expired session token so ResumeSessionAsync is attempted and rejected.
            byte[] secretBytes = new byte[32];
            secretBytes[0] = 0x5A;
            session.State.Secret = new Nalix.Abstractions.Primitives.Bytes32(secretBytes);
            session.State.SessionToken = 999999UL;
            session.State.EncryptionEnabled = true;

            int connectedCount = 0;
            int disconnectedCount = 0;
            int readyCount = 0;
            session.OnConnected += (_, _) => Interlocked.Increment(ref connectedCount);
            session.OnDisconnected += (_, _) => Interlocked.Increment(ref disconnectedCount);
            session.OnReady += (_, _) => Interlocked.Increment(ref readyCount);

            ProtocolReason reason = await session.ConnectWithResumeDetailedAsync();

            Assert.NotEqual(ProtocolReason.NONE, reason);
            Assert.True(session.IsConnected);
            Assert.True(session.State.EncryptionEnabled);
            Assert.Equal(1, connectedCount);
            Assert.Equal(0, disconnectedCount);
            Assert.Equal(1, readyCount);
        }
        finally
        {
            await app.DeactivateAsync();
        }
    }

    [Fact]
    public async Task ConnectWithResumeDetailedAsync_WhenTheCallerCancelsDuringResumeWithoutFallback_ThrowsOperationCanceledException()
    {
        // A server that accepts the connection and never answers the resume request.
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task<Socket> accept = listener.AcceptSocketAsync();

        using TcpSession session = new(new TransportOptions
        {
            Address = "127.0.0.1",
            Port = (ushort)port,
            ServerPublicKey = TestEnvironment.GetServerPublicKey(),
            ResumeEnabled = true,
            ResumeFallbackToHandshake = false,
            ResumeTimeoutMillis = 30_000,
            AutoReconnectEnabled = false
        });

        byte[] secretBytes = new byte[32];
        secretBytes[0] = 0x5A;
        session.State.Secret = new Nalix.Abstractions.Primitives.Bytes32(secretBytes);
        session.State.SessionToken = 123456UL;
        session.State.EncryptionEnabled = true;

        using CancellationTokenSource cts = new(TimeSpan.FromMilliseconds(500));

        try
        {
            // The caller's own cancellation must surface as cancellation, not as a resume network failure.
            _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                async () => await session.ConnectWithResumeDetailedAsync(ct: cts.Token));
        }
        finally
        {
            using Socket server = await accept;
            listener.Stop();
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
