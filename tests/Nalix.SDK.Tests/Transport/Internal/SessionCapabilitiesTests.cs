// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Codec.ProtocolFrames;
using Nalix.SDK.Options;
using Nalix.SDK.Tests.TestSupport;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Internal;
using Xunit;

namespace Nalix.SDK.Tests.Transport.Internal;

public sealed class SessionCapabilitiesTests
{
    [Fact]
    public void PrepareSequenceId_WithPlainSession_LeavesPacketUnstamped()
    {
        using Control packet = new();

        ushort id = new PlainSession().PrepareSequenceId(packet);

        Assert.Equal(0, id);
        Assert.Equal(0, packet.Header.SequenceId);
    }

    [Fact]
    public void PrepareSequenceId_WithTransportSession_ReturnsTheStampedId()
    {
        using RaisableFakeSession session = new();
        using Control packet = new();

        ushort id = session.PrepareSequenceId(packet);

        Assert.NotEqual(0, id);
        Assert.Equal(id, packet.Header.SequenceId);
    }

    [Fact]
    public async Task SendAndSwitchAsync_WithPlainSession_SwitchesOnlyAfterTheSendCompleted()
    {
        TaskCompletionSource gate = new();
        PlainSession session = new() { SendResult = gate.Task };
        using Control packet = new();
        bool switched = false;

        Task send = session.SendAndSwitchAsync(packet, () => switched = true, CancellationToken.None);
        bool switchedBeforeWrite = switched;
        gate.SetResult();
        await send;

        Assert.False(switchedBeforeWrite);
        Assert.True(switched);
    }

    [Fact]
    public async Task SendAndSwitchAsync_WhenPlainSendFails_DoesNotSwitch()
    {
        PlainSession session = new() { SendResult = Task.FromException(new IOException("down")) };
        using Control packet = new();
        bool switched = false;

        _ = await Assert.ThrowsAsync<IOException>(() => session.SendAndSwitchAsync(packet, () => switched = true, CancellationToken.None));

        Assert.False(switched);
    }

    [Theory]
    [InlineData(true, "disconnect,connect")]
    [InlineData(false, "connect")]
    public async Task ReplaceConnectionAsync_WithPlainSession_DisconnectsOnlyWhenConnected(bool connected, string expected)
    {
        PlainSession session = new() { IsConnected = connected };

        await session.ReplaceConnectionAsync(null, null, CancellationToken.None);

        Assert.Equal(expected, string.Join(',', session.Calls));
    }

    [Fact]
    public void BeginNegotiation_WhenScopeIsDisposed_EndsTheNegotiation()
    {
        using RaisableFakeSession session = new();

        bool during;
        using (session.BeginNegotiation())
        {
            during = session.IsNegotiating;
        }

        Assert.True(during);
        Assert.False(session.IsNegotiating);
    }

    [Fact]
    public void SuppressDisconnects_WhenScopeIsDisposed_EndsTheSuppression()
    {
        using RaisableFakeSession session = new();

        bool during;
        using (session.SuppressDisconnects())
        {
            during = session.IsDisconnectSuppressed;
        }

        Assert.True(during);
        Assert.False(session.IsDisconnectSuppressed);
    }

    /// <summary>An <see cref="ITransportSession"/> that is not a <see cref="TransportSession"/>, so it has no extra ability.</summary>
    private sealed class PlainSession : ITransportSession
    {
        public List<string> Calls { get; } = [];
        public Task SendResult { get; init; } = Task.CompletedTask;
        public TransportOptions Options { get; } = new();
        public SessionState State { get; } = new();
        public bool IsConnected { get; init; } = true;
        public Func<CancellationToken, Task>? OnReauthenticateAsync { get; set; }
        public Func<CancellationToken, Task>? OnResumedAsync { get; set; }
#pragma warning disable CS0067
        public event EventHandler? OnConnected;
        public event EventHandler? OnReady;
        public event EventHandler<Exception>? OnDisconnected;
        public event EventHandler<IBufferLease>? OnMessageReceived;
        public event EventHandler<Exception>? OnError;
#pragma warning restore CS0067

        public Task ConnectAsync(string? host = null, ushort? port = null, CancellationToken ct = default)
        {
            this.Calls.Add("connect");
            return Task.CompletedTask;
        }

        public Task DisconnectAsync()
        {
            this.Calls.Add("disconnect");
            return Task.CompletedTask;
        }

        public Task SendAsync(IPacket packet, CancellationToken ct = default) => this.SendResult;
        public Task SendAsync(IPacket packet, bool? encrypt = null, CancellationToken ct = default) => this.SendResult;
        public Task SendAsync(ReadOnlyMemory<byte> payload, bool? encrypt = null, CancellationToken ct = default) => this.SendResult;
        public void ResetSequenceCounters() { }
        public Task WaitUntilReadyAsync(CancellationToken ct = default) => Task.CompletedTask;
    }
}
