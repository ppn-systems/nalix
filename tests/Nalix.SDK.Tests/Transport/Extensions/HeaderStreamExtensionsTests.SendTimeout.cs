// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;

namespace Nalix.SDK.Tests.Transport.Extensions;

public sealed partial class HeaderStreamExtensionsTests
{
    [Fact]
    public async Task RequestWithStreamAsync_WhenSendNeverCompletes_TimesOutInsteadOfHanging()
    {
        HeaderStreamRequest request = new();
        StalledSendHeaderStreamSession session = new();

        Task call = session.RequestWithStreamAsync<HeaderStreamDetail, HeaderStreamItem>(
            request, static _ => true, timeoutMs: 100);

        await AssertTimesOutPromptly(call);
    }

    [Fact]
    public async Task RequestWithStream_WithTwoStreamsWhenSendNeverCompletes_TimesOutInsteadOfHanging()
    {
        HeaderStreamRequest request = new();
        StalledSendHeaderStreamSession session = new();

        Task call = session.RequestWithStreamAsync<HeaderStreamDetail, HeaderStreamItem, HeaderStreamOtherItem>(
            request, static _ => true, static _ => true, timeoutMs: 100);

        await AssertTimesOutPromptly(call);
    }

    private static async Task AssertTimesOutPromptly(Task call)
    {
        // A peer that stopped reading leaves the send pending; the exchange must still end within its timeout.
        Task winner = await Task.WhenAny(call, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(call, winner);
        _ = await Assert.ThrowsAsync<TimeoutException>(() => call);
    }

    private sealed class StalledSendHeaderStreamSession : TransportSession
    {
        private readonly TaskCompletionSource _never = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override TransportOptions Options { get; } = new();
        public override bool IsConnected => true;

        public override event EventHandler? OnConnected { add { } remove { } }
        public override event EventHandler<Exception>? OnDisconnected { add { } remove { } }
        public override event EventHandler<IBufferLease>? OnMessageReceived { add { } remove { } }
        public override event EventHandler<Exception>? OnError { add { } remove { } }

        public override Task ConnectAsync(string? host = null, ushort? port = null, CancellationToken ct = default)
            => Task.CompletedTask;

        public override Task DisconnectAsync() => Task.CompletedTask;

        public override Task SendAsync(IPacket packet, CancellationToken ct = default)
            => this.SendAsync(packet, encrypt: null, ct);

        public override Task SendAsync(IPacket packet, bool? encrypt = null, CancellationToken ct = default)
            => _never.Task;

        public override Task SendAsync(ReadOnlyMemory<byte> payload, bool? encrypt = null, CancellationToken ct = default)
            => _never.Task;

        public override void ResetSequenceCounters() { }

        protected override void Dispose(bool disposing) { }
    }
}
