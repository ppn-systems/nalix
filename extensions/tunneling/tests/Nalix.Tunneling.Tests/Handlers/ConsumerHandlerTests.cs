// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Abstractions;
using Nalix.Codec.Pooling;
using Nalix.Codec.Transforms;
using Nalix.Environment.Memory;
using Nalix.Runtime.Internal.Compilation;
using Nalix.Tunneling.Handlers;
using Nalix.Tunneling.Tests.TestSupport;
using NSubstitute;

namespace Nalix.Tunneling.Tests.Handlers;

public sealed class ConsumerHandlerTests
{
    private static readonly TimeSpan s_wait = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(PermissionLevel.NONE)]
    [InlineData(PermissionLevel.GUEST)]
    public void TunnelConnect_WhenLevelBelowUser_ReturnsUnauthorized(PermissionLevel level)
    {
        PacketHandler<IPacket> handler = DispatchProbe.ResolveHandler(CreateHandler(new Harness()), (ushort)ProtocolOpCode.TUNNEL_CONNECT);

        bool allowed = DispatchProbe.CanExecute(handler, new TunnelConnect { ChannelId = 1 }, new FakeConnection { Level = level }, out ProtocolReason reason);

        Assert.False(allowed);
        Assert.Equal(ProtocolReason.UNAUTHORIZED, reason);
    }

    [Fact]
    public void TunnelConnect_WhenLevelIsUser_IsAllowed()
    {
        PacketHandler<IPacket> handler = DispatchProbe.ResolveHandler(CreateHandler(new Harness()), (ushort)ProtocolOpCode.TUNNEL_CONNECT);

        bool allowed = DispatchProbe.CanExecute(handler, new TunnelConnect { ChannelId = 1 }, new FakeConnection { Level = PermissionLevel.USER }, out _);

        Assert.True(allowed);
    }

    [Fact]
    public async Task TunnelConnect_WhenNoProviderRegistered_AcksChannelNotFound()
    {
        Harness harness = new();
        FakePacketSender consumerSender = new();

        await CreateHandler(harness).HandleConnectAsync(new FakePacketContext<TunnelConnect>(new TunnelConnect { ChannelId = 3 }, new FakeConnection(), consumerSender));

        TunnelConnectAck ack = Assert.IsType<TunnelConnectAck>(Assert.Single(consumerSender.Sent));
        Assert.False(ack.Success);
        Assert.Equal(1, ack.Reason);
    }

    [Fact]
    public async Task TunnelConnect_WhenConsumerAlreadyTunneling_AcksAlreadyTunnelingWithoutRequestingProvider()
    {
        Harness harness = new();
        FakeConnection consumer = new();
        _ = harness.Providers.TryRegister(3, harness.Provider);
        harness.Sessions.Register(consumer.ConnectionId, new TunnelSession(consumer, harness.Options, harness.Sessions));
        FakePacketSender consumerSender = new();

        await CreateHandler(harness).HandleConnectAsync(new FakePacketContext<TunnelConnect>(new TunnelConnect { ChannelId = 3 }, consumer, consumerSender));

        TunnelConnectAck ack = Assert.IsType<TunnelConnectAck>(Assert.Single(consumerSender.Sent));
        Assert.False(ack.Success);
        Assert.Equal(4, ack.Reason);
        Assert.Empty(harness.Provider.FakeTcp.SentMessages);
    }

    [Fact]
    public async Task TunnelConnect_WhenConsumerConnectIsStillPending_AcksAlreadyTunnelingWithoutRequestingProvider()
    {
        // The dispatcher does not wait for an async handler before the next packet of the same connection, so a
        // second TUNNEL_CONNECT can arrive while the first one still waits for the provider.
        Harness harness = new();
        FakeConnection consumer = new();
        _ = harness.Providers.TryRegister(3, harness.Provider);
        Task first = StartConnectAsync(harness, consumer);
        await Wait.UntilAsync(() => harness.Provider.FakeTcp.SentMessages.Count == 1, s_wait);
        FakePacketSender secondSender = new();

        await CreateHandler(harness).HandleConnectAsync(new FakePacketContext<TunnelConnect>(new TunnelConnect { ChannelId = 3 }, consumer, secondSender)).AsTask().WaitAsync(s_wait);

        TunnelConnectAck ack = Assert.IsType<TunnelConnectAck>(Assert.Single(secondSender.Sent));
        Assert.False(ack.Success);
        Assert.Equal(4, ack.Reason);
        Assert.Single(harness.Provider.FakeTcp.SentMessages);
        Assert.Equal(1, harness.Tunnels.PendingCount);
        await CompleteConnectAsync(harness, first);
    }

    [Fact]
    public async Task TunnelConnect_WhenEarlierConnectFailed_AllowsNewConnect()
    {
        Harness harness = new();
        FakeConnection consumer = new();
        FakePacketSender firstSender = new();
        await CreateHandler(harness).HandleConnectAsync(new FakePacketContext<TunnelConnect>(new TunnelConnect { ChannelId = 3 }, consumer, firstSender));
        _ = harness.Providers.TryRegister(3, harness.Provider);

        Task second = StartConnectAsync(harness, consumer);
        await Wait.UntilAsync(() => harness.Provider.FakeTcp.SentMessages.Count == 1, s_wait);

        Assert.Equal(1, Assert.IsType<TunnelConnectAck>(Assert.Single(firstSender.Sent)).Reason);
        await CompleteConnectAsync(harness, second);
    }

    [Fact]
    public async Task TunnelConnect_WhenPendingTunnelsReachLimit_AcksTunnelLimitReachedWithoutRequestingProvider()
    {
        Harness harness = new() { Options = { MaxConcurrentTunnels = 1 } };
        _ = harness.Providers.TryRegister(3, harness.Provider);
        Task first = StartConnectAsync(harness, new FakeConnection());
        await Wait.UntilAsync(() => harness.Provider.FakeTcp.SentMessages.Count == 1, s_wait);
        FakePacketSender secondSender = new();

        await CreateHandler(harness).HandleConnectAsync(new FakePacketContext<TunnelConnect>(new TunnelConnect { ChannelId = 3 }, new FakeConnection(), secondSender));

        TunnelConnectAck ack = Assert.IsType<TunnelConnectAck>(Assert.Single(secondSender.Sent));
        Assert.False(ack.Success);
        Assert.Equal(3, ack.Reason);
        Assert.Single(harness.Provider.FakeTcp.SentMessages);
        await CompleteConnectAsync(harness, first);
    }

    [Fact]
    public async Task TunnelConnect_WhenSessionStartFails_DisconnectsProviderDataConnection()
    {
        Harness harness = new();
        _ = harness.Providers.TryRegister(3, harness.Provider);
        IConnection providerData = CreateSocketBackedConnection();
        Task pending = StartConnectAsync(harness, CreateSocketBackedConnection());
        await Wait.UntilAsync(() => harness.Provider.FakeTcp.SentMessages.Count == 1, s_wait);

        TunnelRequest request = DecryptTunnelRequest(harness.Provider);
        _ = harness.Tunnels.Resolve(TunnelRegistry.ComputeTunnelId(request.Token), providerData);
        await pending.WaitAsync(s_wait);

        providerData.Received().Disconnect(Arg.Any<string?>());
    }

    [Fact]
    public async Task TunnelConnect_WhenSuccessAckSendFails_DisconnectsProviderDataConnection()
    {
        Harness harness = new();
        _ = harness.Providers.TryRegister(3, harness.Provider);
        IConnection providerData = CreateSocketBackedConnection();
        FakePacketSender consumerSender = new() { FailWith = new InvalidOperationException("consumer gone") };
        FakePacketContext<TunnelConnect> context = new(new TunnelConnect { ChannelId = 3 }, CreateSocketBackedConnection(), consumerSender);
        Task pending = CreateHandler(harness).HandleConnectAsync(context).AsTask();
        await Wait.UntilAsync(() => harness.Provider.FakeTcp.SentMessages.Count == 1, s_wait);

        TunnelRequest request = DecryptTunnelRequest(harness.Provider);
        _ = harness.Tunnels.Resolve(TunnelRegistry.ComputeTunnelId(request.Token), providerData);
        await pending.WaitAsync(s_wait);

        providerData.Received().Disconnect(Arg.Any<string?>());
        Assert.Equal(0, harness.Sessions.Count);
    }

    [Fact]
    public async Task TunnelConnect_WhenConsumerTransportIsNotSocketBacked_AcksTransportUnsupported()
    {
        Harness harness = new();
        _ = harness.Providers.TryRegister(3, harness.Provider);
        IConnection providerData = CreateSocketBackedConnection();
        FakePacketSender consumerSender = new();
        Task pending = CreateHandler(harness).HandleConnectAsync(new FakePacketContext<TunnelConnect>(new TunnelConnect { ChannelId = 3 }, new FakeConnection(), consumerSender)).AsTask();
        await Wait.UntilAsync(() => harness.Provider.FakeTcp.SentMessages.Count == 1, s_wait);

        TunnelRequest request = DecryptTunnelRequest(harness.Provider);
        _ = harness.Tunnels.Resolve(TunnelRegistry.ComputeTunnelId(request.Token), providerData);
        await pending.WaitAsync(s_wait);

        providerData.Received().Disconnect(Arg.Any<string?>());
        Assert.Equal(0, harness.Sessions.Count);
        TunnelConnectAck ack = Assert.IsType<TunnelConnectAck>(Assert.Single(consumerSender.Sent));
        Assert.False(ack.Success);
        Assert.Equal(5, ack.Reason);
    }

    [Fact]
    public async Task TunnelConnect_WhenProviderDataTransportIsNotSocketBacked_AcksTransportUnsupported()
    {
        Harness harness = new();
        _ = harness.Providers.TryRegister(3, harness.Provider);
        FakeConnection providerData = new();
        FakePacketSender consumerSender = new();
        Task pending = CreateHandler(harness).HandleConnectAsync(new FakePacketContext<TunnelConnect>(new TunnelConnect { ChannelId = 3 }, CreateSocketBackedConnection(), consumerSender)).AsTask();
        await Wait.UntilAsync(() => harness.Provider.FakeTcp.SentMessages.Count == 1, s_wait);

        TunnelRequest request = DecryptTunnelRequest(harness.Provider);
        _ = harness.Tunnels.Resolve(TunnelRegistry.ComputeTunnelId(request.Token), providerData);
        await pending.WaitAsync(s_wait);

        Assert.True(providerData.Disconnected);
        TunnelConnectAck ack = Assert.IsType<TunnelConnectAck>(Assert.Single(consumerSender.Sent));
        Assert.False(ack.Success);
        Assert.Equal(5, ack.Reason);
    }

    [Fact]
    public async Task TunnelConnect_WhenTunnelRequestSendFails_ReleasesPendingSlotAndAcksProviderTimeout()
    {
        // No negotiated cipher on the provider: the encrypted TUNNEL_REQUEST send throws.
        Harness harness = new() { Options = { MaxConcurrentTunnels = 1 } };
        FakeConnection provider = new() { Algorithm = CipherSuiteType.None };
        _ = harness.Providers.TryRegister(3, provider);
        FakePacketSender consumerSender = new();

        await CreateHandler(harness).HandleConnectAsync(new FakePacketContext<TunnelConnect>(new TunnelConnect { ChannelId = 3 }, new FakeConnection(), consumerSender));

        Assert.Equal(0, harness.Tunnels.PendingCount);
        TunnelConnectAck ack = Assert.IsType<TunnelConnectAck>(Assert.Single(consumerSender.Sent));
        Assert.False(ack.Success);
        Assert.Equal(2, ack.Reason);
        Assert.Empty(provider.FakeTcp.SentMessages);
    }

    private static Task StartConnectAsync(Harness harness, IConnection consumer)
    {
        FakePacketContext<TunnelConnect> context = new(new TunnelConnect { ChannelId = 3 }, consumer, new FakePacketSender());
        return CreateHandler(harness).HandleConnectAsync(context).AsTask();
    }

    private static async Task CompleteConnectAsync(Harness harness, Task pending)
    {
        TunnelRequest request = DecryptTunnelRequest(harness.Provider);
        _ = harness.Tunnels.Resolve(TunnelRegistry.ComputeTunnelId(request.Token), new FakeConnection());
        await pending.WaitAsync(s_wait);
    }

    // A connection whose transport can hand over its raw socket; unwrapping it fails, so no pipe ever starts.
    private static IConnection CreateSocketBackedConnection()
    {
        IConnection connection = Substitute.For<IConnection>();
        IConnection.ISocketTransport transport = Substitute.For<IConnection.ISocketTransport>();
        _ = transport.Unwrap().Returns(_ => throw new InvalidOperationException("socket not available in tests"));
        _ = connection.Transport.Returns(transport);
        return connection;
    }

    // The provider's control connection has a negotiated cipher; TUNNEL_REQUEST is refused without one.
    private static FakeConnection CreateSessionConnection()
    {
        Span<byte> secret = stackalloc byte[Bytes32.Size];
        Nalix.Environment.Random.Csprng.Fill(secret);
        return new FakeConnection { Algorithm = CipherSuiteType.Chacha20Poly1305, Secret = new Bytes32(secret) };
    }

    // Decrypts the TUNNEL_REQUEST frame that reached the provider's control connection.
    private static TunnelRequest DecryptTunnelRequest(FakeConnection provider)
    {
        Assert.NotEmpty(provider.FakeTcp.SentMessages);
        using IBufferLease frame = BufferLease.CopyFrom(provider.FakeTcp.SentMessages[0]);
        using IBufferLease plain = FrameCipher.DecryptFrame(frame.AsRef(), provider.Secret.AsSpan(), provider.Algorithm, out _);
        return TunnelRequest.Deserialize(plain.Span);
    }

    private static ConsumerHandler CreateHandler(Harness harness) =>
        new(harness.Providers, harness.Tunnels, harness.Sessions, harness.Options, NullLogger.Instance);

    private sealed class Harness
    {
        public ProviderRegistry Providers { get; } = new();
        public TunnelRegistry Tunnels { get; } = new();
        public TunnelSessionRegistry Sessions { get; } = new();
        public TunnelOptions Options { get; } = new();
        public FakeConnection Provider { get; } = CreateSessionConnection();
    }
}
