// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Security;
using Nalix.Codec.DataFrames;
using Nalix.Hosting;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;
using Nalix.Framework.Injection;
using Nalix.Codec.ProtocolFrames;
using Nalix.Codec.Pooling;
using Xunit;
using Nalix.SDK.Tests.TestSupport;

namespace Nalix.SDK.Tests.Transport.Extensions;

[Collection(TestCollections.RealServer)]
public sealed class CipherExtensionsTests : IDisposable
{
    public CipherExtensionsTests()
    {
        TestAssemblySetup.EnsureHighLimits();
        if (!PacketRegistry.IsBuilt)
        PacketRegistry.Build();
        TestEnvironment.SetupCertificate();
    }

    [Fact]
    public async Task UpdateCipherAsync_WhenSuccessful_SwitchesAlgorithm()
    {
        int port = TestEnvironment.GetFreePort();
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.MapTcp<IntegrationTestProtocol>().OnPort((ushort)port);
        builder.UseSecureConnections();
        builder.UseSystemControl();
        builder.UseTimeSync();

        using NetworkApplication app = builder.Build();
        await app.ActivateAsync();

        try
        {
            TransportOptions options = new TransportOptions
            {
                Address = "127.0.0.1",
                Port = (ushort)port,
                Algorithm = CipherSuiteType.Chacha20Poly1305,
                ServerPublicKey = TestEnvironment.GetServerPublicKey()
            };

            using TcpSession session = new TcpSession(options);
            await session.ConnectAsync();
#pragma warning disable CS0612
            await session.HandshakeAsync();
            await session.UpdateCipherAsync(CipherSuiteType.Salsa20Poly1305, timeoutMs: 20_000);
#pragma warning restore CS0612

            Assert.Equal(CipherSuiteType.Salsa20Poly1305, session.Options.Algorithm);

            // Send a ping to verify Salsa20 works for subsequent packets
            double rtt = await session.PingAsync(timeoutMs: 5000);
            Assert.True(rtt >= 0);
        }
        finally
        {
            await app.DeactivateAsync();
        }
    }

    [Fact]
    public async Task UpdateCipher_WhenAwaited_SwitchesAlgorithmBeforeReturning()
    {
        ImmediateAckSession session = new();
        session.Options.Algorithm = CipherSuiteType.Chacha20Poly1305;

        await session.UpdateCipherAsync(CipherSuiteType.Salsa20Poly1305, timeoutMs: 1000);

        Assert.Equal(CipherSuiteType.Salsa20Poly1305, session.Options.Algorithm);
        Assert.True(session.UsedSendThenSwitch);
    }

    [Theory]
    [InlineData(CipherSuiteType.None)]
    [InlineData(CipherSuiteType.Salsa20)]
    [InlineData(CipherSuiteType.Chacha20)]
    public async Task UpdateCipherAsync_WithSuiteTheServerRejects_ThrowsBeforeSendingAndKeepsAlgorithm(CipherSuiteType suite)
    {
        ImmediateAckSession session = new();
        session.Options.Algorithm = CipherSuiteType.Chacha20Poly1305;

        // The server disconnects on a non-AEAD suite; switching locally first left the client on a suite the server never used.
        _ = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await session.UpdateCipherAsync(suite, timeoutMs: 1000));

        Assert.Equal(CipherSuiteType.Chacha20Poly1305, session.Options.Algorithm);
        Assert.False(session.UsedSendThenSwitch);
    }

    [Fact]
    public async Task UpdateCipherAsync_OnDatagramSession_ThrowsWithoutMutatingStreamAlgorithm()
    {
        using TcpSession tcp = new TcpSession(new TransportOptions { Algorithm = CipherSuiteType.Chacha20Poly1305 });
        using DatagramSession udp = new DatagramSession(tcp);

        _ = await Assert.ThrowsAsync<NotSupportedException>(async () =>
            await udp.UpdateCipherAsync(CipherSuiteType.Salsa20Poly1305, timeoutMs: 200));

        Assert.Equal(CipherSuiteType.Chacha20Poly1305, tcp.Options.Algorithm);
    }

    private sealed class ImmediateAckSession : TransportSession
    {
        public bool UsedSendThenSwitch { get; private set; }

        public override TransportOptions Options { get; } = new();
        public override bool IsConnected => true;
        internal override bool HasDirectPendingDispatch => true;

#pragma warning disable CS0067
        public override event EventHandler? OnConnected;
        public override event EventHandler<Exception>? OnDisconnected;
        public override event EventHandler<IBufferLease>? OnMessageReceived;
        public override event EventHandler<Exception>? OnError;
#pragma warning restore CS0067

        public override Task ConnectAsync(string? host = null, ushort? port = null, CancellationToken ct = default) => Task.CompletedTask;
        public override Task DisconnectAsync() => Task.CompletedTask;
        public override void ResetSequenceCounters() { }

        public override Task SendAsync(IPacket packet, CancellationToken ct = default)
        {
            this.DispatchAck((Control)packet);
            return Task.CompletedTask;
        }

        public override Task SendAsync(IPacket packet, bool? encrypt = null, CancellationToken ct = default) => this.SendAsync(packet, ct);
        public override Task SendAsync(ReadOnlyMemory<byte> payload, bool? encrypt = null, CancellationToken ct = default) => Task.CompletedTask;

        internal override async Task SendThenSwitchAsync(IPacket packet, Action afterWrite, CancellationToken ct)
        {
            this.UsedSendThenSwitch = true;
            afterWrite();
            this.DispatchAck((Control)packet);
            await Task.CompletedTask;
        }

        private void DispatchAck(Control request)
        {
            // Simulate the server responding with CIPHER_UPDATE_ACK encrypted under the new cipher immediately
            // after the request hits the wire. If Algorithm hasn't switched yet, the client cannot accept it.
            if (this.Options.Algorithm != CipherSuiteType.Salsa20Poly1305)
            {
                return;
            }

            using PacketScope<Control> ackScope = PacketFactory<Control>.Acquire();
            Control ack = ackScope.Value;
            ack.Initialize(ControlType.CIPHER_UPDATE_ACK, request.SequenceId, PacketFlags.SYSTEM, ProtocolReason.NONE);

            byte[] raw = ack.Serialize();
            using Nalix.Environment.Memory.BufferLease lease = Nalix.Environment.Memory.BufferLease.CopyFrom(raw);
            this.DispatchPendingMessage(lease);
        }

        protected override void Dispose(bool disposing) { }
    }

    public void Dispose() => InstanceManager.Instance.Clear(dispose: false);
}
