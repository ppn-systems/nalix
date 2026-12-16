// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Xunit;

namespace Nalix.SDK.Tests.Transport;

public sealed class DatagramSessionTicketTimeoutTests
{
    [Fact]
    public async Task ConnectAsync_WhenConnectTimeoutIsZeroAndTicketIsSlow_KeepsWaitingForTicket()
    {
        using SilentStreamSession stream = new();
        stream.Options.ConnectTimeoutMillis = 0; // documented as "no timeout"
        using DatagramSession session = new(stream);
        using CancellationTokenSource caller = new();

        Task connect = session.ConnectAsync(ct: caller.Token);

        // Longer than the 1 s floor the ticket request used to apply even when no timeout was configured.
        await Task.Delay(1500, TestContext.Current.CancellationToken);
        Assert.False(connect.IsCompleted, "The ticket request gave up although ConnectTimeoutMillis = 0 means no timeout.");

        await caller.CancelAsync();
        NetworkException error = await Assert.ThrowsAsync<NetworkException>(() => connect);
        Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
    }

    [Fact]
    public async Task Dispose_WhenDisconnectWaitsBehindPendingConnect_LetsDisconnectFinish()
    {
        using SilentStreamSession stream = new();
        stream.Options.ConnectTimeoutMillis = 0;
        DatagramSession session = new(stream);
        using CancellationTokenSource caller = new();

        // The connect holds the connection lock while it waits for the ticket; the disconnect queues behind it.
        Task connect = session.ConnectAsync(ct: caller.Token);
        Task disconnect = session.DisconnectAsync();
        Assert.False(disconnect.IsCompleted);

        session.Dispose();
        await caller.CancelAsync();

        _ = await Assert.ThrowsAsync<NetworkException>(() => connect);
        await disconnect.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Dispose_WhenConnectWaitsBehindPendingConnect_FailsTheWaitingConnect()
    {
        using SilentStreamSession stream = new();
        stream.Options.ConnectTimeoutMillis = 0;
        DatagramSession session = new(stream);
        using CancellationTokenSource caller = new();

        Task first = session.ConnectAsync(ct: caller.Token);
        Task second = session.ConnectAsync(ct: TestContext.Current.CancellationToken);
        Assert.False(second.IsCompleted);

        session.Dispose();
        await caller.CancelAsync();

        _ = await Assert.ThrowsAsync<NetworkException>(() => first);
        _ = await Assert.ThrowsAsync<ObjectDisposedException>(() => second.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
    }

    /// <summary>A stream session that never answers.</summary>
    private sealed class SilentStreamSession : TransportSession
    {
        public override TransportOptions Options { get; } = new();
        public override bool IsConnected => true;

        public override event EventHandler? OnConnected
        {
            add { }
            remove { }
        }

        public override event EventHandler<Exception>? OnDisconnected
        {
            add { }
            remove { }
        }

        public override event EventHandler<IBufferLease>? OnMessageReceived
        {
            add { }
            remove { }
        }

        public override event EventHandler<Exception>? OnError
        {
            add { }
            remove { }
        }

        public override Task ConnectAsync(string? host = null, ushort? port = null, CancellationToken ct = default) => Task.CompletedTask;

        public override Task DisconnectAsync() => Task.CompletedTask;

        public override Task SendAsync(IPacket packet, CancellationToken ct = default) => Task.CompletedTask;

        public override Task SendAsync(IPacket packet, bool? encrypt = null, CancellationToken ct = default) => Task.CompletedTask;

        public override Task SendAsync(ReadOnlyMemory<byte> payload, bool? encrypt = null, CancellationToken ct = default) => Task.CompletedTask;

        public override void ResetSequenceCounters() { }

        protected override void Dispose(bool disposing) { }
    }
}
