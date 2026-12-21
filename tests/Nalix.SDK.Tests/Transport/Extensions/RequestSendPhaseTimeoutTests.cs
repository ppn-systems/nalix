// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.SDK.Options;
using Nalix.SDK.Tests.TestSupport;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;
using Xunit;

namespace Nalix.SDK.Tests.Transport.Extensions;

/// <summary>
/// The request timeout bounds the whole exchange, sending included. A send that stalls (the peer stopped reading and
/// the socket buffer is full) must not hang <c>RequestAsync</c> or <c>PingAsync</c> past the timeout.
/// </summary>
[Collection(TestCollections.RealServer)]
public sealed class RequestSendPhaseTimeoutTests
{
    public RequestSendPhaseTimeoutTests()
    {
        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }
    }

    [Fact]
    public async Task RequestAsync_WhenSendNeverCompletes_TimesOut()
    {
        using StuckSendSession session = new(Timeout.Infinite);

        Task<Control> call = session.RequestAsync<Control>(new Control(), RequestOptions.Default.WithTimeout(200)).AsTask();

        Assert.Same(call, await Task.WhenAny(call, Task.Delay(5000, TestContext.Current.CancellationToken)));
        _ = await Assert.ThrowsAsync<TimeoutException>(() => call);
    }

    [Fact]
    public async Task PingAsync_WhenSendNeverCompletes_TimesOut()
    {
        using StuckSendSession session = new(Timeout.Infinite);

        Task<double> ping = session.PingAsync(200, TestContext.Current.CancellationToken).AsTask();

        Assert.Same(ping, await Task.WhenAny(ping, Task.Delay(5000, TestContext.Current.CancellationToken)));
        _ = await Assert.ThrowsAsync<TimeoutException>(() => ping);
    }

    [Fact]
    public async Task RequestAsync_WhenSendIsSlow_StillTimesOutWithinTheTimeout()
    {
        using StuckSendSession session = new(sendDelayMs: 800);
        Stopwatch elapsed = Stopwatch.StartNew();

        _ = await Assert.ThrowsAsync<TimeoutException>(async () =>
            await session.RequestAsync<Control>(new Control(), RequestOptions.Default.WithTimeout(1000)));

        // The send took 800 ms of the 1000 ms; the wait for the reply gets the remaining 200 ms, not another 1000.
        Assert.True(elapsed.ElapsedMilliseconds < 1600, $"took {elapsed.ElapsedMilliseconds} ms");
    }

    /// <summary>A connected session whose sends take <c>sendDelayMs</c> (or never finish) and that never answers.</summary>
    private sealed class StuckSendSession(int sendDelayMs) : TransportSession
    {
        public override TransportOptions Options { get; } = new();
        public override bool IsConnected => true;

#pragma warning disable CS0067
        public override event EventHandler? OnConnected;
        public override event EventHandler<Exception>? OnDisconnected;
        public override event EventHandler<IBufferLease>? OnMessageReceived;
        public override event EventHandler<Exception>? OnError;
#pragma warning restore CS0067

        public override Task ConnectAsync(string? host = null, ushort? port = null, CancellationToken ct = default) => Task.CompletedTask;
        public override Task DisconnectAsync() => Task.CompletedTask;
        public override Task SendAsync(IPacket packet, CancellationToken ct = default) => this.SendAsync(packet, null, ct);
        public override Task SendAsync(IPacket packet, bool? encrypt = null, CancellationToken ct = default) => Task.Delay(sendDelayMs, ct);
        public override Task SendAsync(ReadOnlyMemory<byte> payload, bool? encrypt = null, CancellationToken ct = default) => Task.Delay(sendDelayMs, ct);
        public override void ResetSequenceCounters() { }
        protected override void Dispose(bool disposing) { }
    }
}
