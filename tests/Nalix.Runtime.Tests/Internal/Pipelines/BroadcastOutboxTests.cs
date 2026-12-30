// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.Transforms;
using Nalix.Environment.Memory;
using Nalix.Runtime.Internal.Pipelines;
using Nalix.Runtime.Options;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Internal.Pipelines;

[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class BroadcastOutboxTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    /// <summary>Set while this thread is inside a call to the outbox.</summary>
    [ThreadStatic]
    private static bool t_enqueuing;

    [Fact]
    public async Task EnqueueAsync_WhenTheConnectionIsIdle_SendsBeforeReturning()
    {
        using FakeConnection connection = new();
        BroadcastOutbox outbox = new(connection, new BroadcastOptions());

        await SendAsync(outbox, 1);

        Assert.Equal([1], SentMarkers(connection));
    }

    [Fact]
    public async Task EnqueueAsync_AfterOverlappingBroadcasts_LeavesTheWriteToThePool()
    {
        using FakeConnection connection = new();
        TaskCompletionSource gate = BlockWrites(connection);
        BroadcastOutbox outbox = new(connection, new BroadcastOptions()) { OverlapWindow = TimeSpan.MaxValue };
        await SendAsync(outbox, 1);
        await SendAsync(outbox, 2);
        gate.SetResult();
        await WaitForSentAsync(connection, 2);
        bool writtenByTheCaller = false;
        connection.FakeTcp.BeforeSend = () =>
        {
            writtenByTheCaller |= t_enqueuing;
            return Task.CompletedTask;
        };

        t_enqueuing = true;
        ValueTask queued = SendAsync(outbox, 3);
        t_enqueuing = false;
        await queued;
        using BufferLease unicast = CreateFrame(4);
        await PacketPipeline.ProcessAndSendAsync(connection, connection.Transport, unicast, false, false, 0, CancellationToken.None);

        Assert.False(writtenByTheCaller);
        Assert.Equal([1, 2, 3, 4], SentMarkers(connection));
    }

    [Fact]
    public async Task EnqueueAsync_OnceTheOverlapIsOver_SendsBeforeReturningAgain()
    {
        using FakeConnection connection = new();
        TaskCompletionSource gate = BlockWrites(connection);
        BroadcastOutbox outbox = new(connection, new BroadcastOptions()) { OverlapWindow = TimeSpan.Zero };
        await SendAsync(outbox, 1);
        await SendAsync(outbox, 2);
        gate.SetResult();
        await WaitForSentAsync(connection, 2);

        await SendAsync(outbox, 3);

        Assert.Equal([1, 2, 3], SentMarkers(connection));
    }

    [Fact]
    public async Task EnqueueAsync_WithOneEncryptedFrameForManyConnections_LeavesTheSharedFrameUntouched()
    {
        using BufferLease shared = CreateFrame(7);
        byte[] before = shared.Span.ToArray();

        for (byte i = 1; i <= 3; i++)
        {
            byte[] key = new byte[32];
            key[0] = i;
            using FakeConnection connection = new() { Secret = new Bytes32(key), Algorithm = CipherSuiteType.Chacha20Poly1305 };
            BroadcastOutbox outbox = new(connection, new BroadcastOptions());

            await outbox.EnqueueAsync(shared, true, false, 0, CancellationToken.None);

            Assert.Equal(before, shared.Span.ToArray());
            IBufferLease sealedFrame = BufferLease.CopyFrom(Assert.Single(connection.FakeTcp.SentMessages));
            IBufferLease opened = sealedFrame;
            Assert.True(FramePipeline.TryProcessInbound(ref opened, connection.Secret.AsSpan(), connection.Algorithm, out _));
            Assert.Equal(before, opened.Span.ToArray());
            opened.Dispose();
            sealedFrame.Dispose();
        }
    }

    [Fact]
    public async Task EnqueueAsync_WhenAWriteIsBlocked_CompletesAndKeepsTheOrder()
    {
        using FakeConnection connection = new();
        TaskCompletionSource gate = BlockWrites(connection);
        BroadcastOutbox outbox = new(connection, new BroadcastOptions());

        for (byte marker = 1; marker <= 200; marker++)
        {
            Assert.True(SendAsync(outbox, marker).IsCompletedSuccessfully);
        }

        gate.SetResult();
        await WaitForSentAsync(connection, 200);

        Assert.Equal(Enumerable.Range(1, 200).Select(static i => (byte)i), SentMarkers(connection));
        Assert.False(connection.Disconnected);
    }

    [Fact]
    public async Task EnqueueAsync_WithEncryptedFrames_SealsThemInSequenceOrder()
    {
        byte[] key = new byte[32];
        key[0] = 1;
        using FakeConnection connection = new() { Secret = new Bytes32(key), Algorithm = CipherSuiteType.Chacha20Poly1305 };
        TaskCompletionSource gate = BlockWrites(connection);
        BroadcastOutbox outbox = new(connection, new BroadcastOptions());

        for (byte marker = 1; marker <= 100; marker++)
        {
            await SendAsync(outbox, marker, needEncrypt: true);
        }

        gate.SetResult();
        await WaitForSentAsync(connection, 100);

        for (int i = 0; i < 100; i++)
        {
            IBufferLease frame = BufferLease.CopyFrom(connection.FakeTcp.SentMessages[i]);
            IBufferLease original = frame;
            Assert.True(FramePipeline.TryProcessInbound(ref frame, connection.Secret.AsSpan(), connection.Algorithm, out uint? sequence));
            Assert.Equal((uint)(i + 1), sequence);
            Assert.Equal((byte)(i + 1), frame.Span[^1]);
            if (!ReferenceEquals(frame, original))
            {
                frame.Dispose();
            }

            original.Dispose();
        }
    }

    [Fact]
    public async Task EnqueueAsync_BeforeAUnicastSend_ReachesThePeerFirst()
    {
        using FakeConnection connection = new();
        TaskCompletionSource gate = BlockWrites(connection);
        BroadcastOutbox outbox = new(connection, new BroadcastOptions());
        for (byte marker = 1; marker <= 100; marker++)
        {
            await SendAsync(outbox, marker);
        }

        using BufferLease unicast = CreateFrame(101);
        Task sent = PacketPipeline.ProcessAndSendAsync(connection, connection.Transport, unicast, false, false, 0, CancellationToken.None).AsTask();
        gate.SetResult();
        await sent.WaitAsync(s_timeout);

        Assert.Equal(Enumerable.Range(1, 101).Select(static i => (byte)i), SentMarkers(connection));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(50)]
    public async Task EnqueueAsync_WhenTheQueueStaysFullPastTheGracePeriod_DisconnectsTheConnection(int graceMs)
    {
        using FakeConnection connection = new();
        TaskCompletionSource gate = BlockWrites(connection);
        BroadcastOutbox outbox = new(connection, new BroadcastOptions { MaxPendingPackets = 4, SlowConsumerGraceMs = graceMs });

        // The first frame is taken by the blocked write, the next four fill the queue.
        for (byte marker = 1; marker <= 5; marker++)
        {
            await SendAsync(outbox, marker);
        }

        Assert.False(connection.Disconnected);
        await SendAsync(outbox, 6).AsTask().WaitAsync(s_timeout);

        Assert.True(connection.Disconnected);
        Assert.Equal(0, outbox.PendingCount);
        Assert.True(SendAsync(outbox, 7).IsCompletedSuccessfully);
        Assert.Equal(0, outbox.PendingCount);
        gate.SetResult();
    }

    [Fact]
    public async Task EnqueueAsync_WhenTheQueueFillsLongAfterItWasLastEmpty_StillGrantsTheGracePeriod()
    {
        using FakeConnection connection = new();
        TaskCompletionSource gate = BlockWrites(connection);
        ManualClock clock = new();
        BroadcastOutbox outbox = new(connection, new BroadcastOptions { MaxPendingPackets = 2, SlowConsumerGraceMs = 60_000 }) { Clock = clock };
        await SendAsync(outbox, 1);
        await SendAsync(outbox, 2);
        clock.Advance(TimeSpan.FromMinutes(5));
        await SendAsync(outbox, 3);

        Task waiting = SendAsync(outbox, 4).AsTask();

        Assert.False(waiting.IsCompleted);
        Assert.False(connection.Disconnected);
        gate.SetResult();
        await waiting.WaitAsync(s_timeout);
        await WaitForSentAsync(connection, 4);
        Assert.Equal([1, 2, 3, 4], SentMarkers(connection));
        Assert.False(connection.Disconnected);
    }

    [Fact]
    public async Task EnqueueAsync_WhenTheQueueWasFullForTheGracePeriod_DisconnectsTheConnection()
    {
        using FakeConnection connection = new();
        TaskCompletionSource gate = BlockWrites(connection);
        ManualClock clock = new();
        BroadcastOutbox outbox = new(connection, new BroadcastOptions { MaxPendingPackets = 2, SlowConsumerGraceMs = 60_000 }) { Clock = clock };
        for (byte marker = 1; marker <= 3; marker++)
        {
            await SendAsync(outbox, marker);
        }

        clock.Advance(TimeSpan.FromMinutes(1));
        await SendAsync(outbox, 4).AsTask().WaitAsync(s_timeout);

        Assert.True(connection.Disconnected);
        gate.SetResult();
    }

    [Fact]
    public async Task EnqueueAsync_WhenAFullQueueDrainsInTime_QueuesTheFrame()
    {
        using FakeConnection connection = new();
        TaskCompletionSource gate = BlockWrites(connection);
        BroadcastOutbox outbox = new(connection, new BroadcastOptions { MaxPendingPackets = 4, SlowConsumerGraceMs = 60_000 });
        for (byte marker = 1; marker <= 5; marker++)
        {
            await SendAsync(outbox, marker);
        }

        Task waiting = SendAsync(outbox, 6).AsTask();
        Assert.False(waiting.IsCompleted);
        gate.SetResult();
        await waiting.WaitAsync(s_timeout);
        await WaitForSentAsync(connection, 6);

        Assert.Equal([1, 2, 3, 4, 5, 6], SentMarkers(connection));
        Assert.False(connection.Disconnected);
    }

    [Fact]
    public async Task EnqueueAsync_WhenCanceledWhileWaitingForRoom_DropsOnlyThatFrame()
    {
        using FakeConnection connection = new();
        TaskCompletionSource gate = BlockWrites(connection);
        BroadcastOutbox outbox = new(connection, new BroadcastOptions { MaxPendingPackets = 1, SlowConsumerGraceMs = 60_000 });
        await SendAsync(outbox, 1);
        await SendAsync(outbox, 2);
        using CancellationTokenSource cancellation = new();

        Task waiting = SendAsync(outbox, 3, cancellationToken: cancellation.Token).AsTask();
        await cancellation.CancelAsync();

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(s_timeout));
        gate.SetResult();
        await WaitForSentAsync(connection, 2);
        Assert.Equal([1, 2], SentMarkers(connection));
        Assert.False(connection.Disconnected);
    }

    [Fact]
    public async Task EnqueueAsync_AfterAFailedSend_StillSendsTheNextFrame()
    {
        using FakeConnection connection = new();
        BroadcastOutbox outbox = new(connection, new BroadcastOptions());
        connection.FakeTcp.BeforeSend = static () => Task.FromException(new InvalidOperationException("send failed"));
        await SendAsync(outbox, 1);
        connection.FakeTcp.BeforeSend = null;

        await SendAsync(outbox, 2);

        Assert.Equal([2], SentMarkers(connection));
    }

    [Fact]
    public async Task EnqueueAsync_OnceSentOrDiscarded_ReleasesTheSharedFrame()
    {
        using FakeConnection healthy = new();
        using FakeConnection stuck = new();
        TaskCompletionSource gate = BlockWrites(stuck);
        BroadcastOptions options = new() { MaxPendingPackets = 1, SlowConsumerGraceMs = 0 };
        BroadcastOutbox healthyOutbox = new(healthy, options);
        BroadcastOutbox stuckOutbox = new(stuck, options);
        await SendAsync(stuckOutbox, 1);
        BufferLease frame = CreateFrame(2);
        int generation = frame.Generation;

        await healthyOutbox.EnqueueAsync(frame, false, false, 0, CancellationToken.None);
        await stuckOutbox.EnqueueAsync(frame, false, false, 0, CancellationToken.None);
        frame.Dispose();
        Assert.Equal(generation, frame.Generation);
        await SendAsync(stuckOutbox, 3);

        Assert.True(stuck.Disconnected);
        Assert.NotEqual(generation, frame.Generation);
        gate.SetResult();
    }

    [Fact]
    public async Task EnqueueAsync_FromManyThreads_DeliversEveryFrameOnce()
    {
        const int producers = 8;
        const int perProducer = 2_000;
        using FakeConnection connection = new();
        connection.FakeTcp.BeforeSend = static async () => await Task.Yield();
        BroadcastOutbox outbox = new(connection, new BroadcastOptions { MaxPendingPackets = 32, SlowConsumerGraceMs = 60_000 });

        await Task.WhenAll(Enumerable.Range(0, producers).Select(producer => Task.Run(async () =>
        {
            for (int i = 0; i < perProducer; i++)
            {
                await SendAsync(outbox, (byte)producer);
            }
        }))).WaitAsync(TimeSpan.FromSeconds(60));
        await WaitForSentAsync(connection, producers * perProducer);

        foreach (IGrouping<byte, byte> group in SentMarkers(connection).GroupBy(static marker => marker))
        {
            Assert.Equal(perProducer, group.Count());
        }

        Assert.False(connection.Disconnected);
    }

    private static async ValueTask SendAsync(BroadcastOutbox outbox, byte marker, bool needEncrypt = false, CancellationToken cancellationToken = default)
    {
        using BufferLease frame = CreateFrame(marker);
        await outbox.EnqueueAsync(frame, needEncrypt, false, 0, cancellationToken);
    }

    private static BufferLease CreateFrame(byte marker)
    {
        byte[] bytes = new byte[32];
        bytes[^1] = marker;
        return BufferLease.CopyFrom(bytes);
    }

    private static TaskCompletionSource BlockWrites(FakeConnection connection)
    {
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.FakeTcp.BeforeSend = () => gate.Task;
        return gate;
    }

    /// <summary>The drain has written everything once the queue is empty and the send lock is free again.</summary>
    private static async Task WaitForSentAsync(FakeConnection connection, int count)
    {
        using CancellationTokenSource timeout = new(s_timeout);
        while (true)
        {
            await using (await connection.Transport.AcquireSendLockAsync(timeout.Token))
            {
                if (connection.FakeTcp.SentMessages.Count >= count)
                {
                    return;
                }
            }

            await Task.Yield();
        }
    }

    private static List<byte> SentMarkers(FakeConnection connection) => [.. connection.FakeTcp.SentMessages.Select(static message => message[^1])];

    private sealed class ManualClock : TimeProvider
    {
        // Not zero, as no real clock starts there either.
        private long _timestamp = TimeSpan.TicksPerDay;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _timestamp;

        public void Advance(TimeSpan time) => _timestamp += time.Ticks;
    }
}
