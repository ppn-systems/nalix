// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Moq;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.Environment.Memory;
using Nalix.SDK.Options;
using Nalix.SDK.Tests.TestSupport;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;
using Nalix.SDK.Transport.Rpc;

namespace Nalix.SDK.Tests.Transport.Extensions;

/// <summary>What the streams and their helpers make of the directive with which the server refuses a request.</summary>
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class StreamExtensionsRefusalTests
{
    private const ushort Sequence = 4100;

    public StreamExtensionsRefusalTests()
    {
        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }

        NullableStreamItem.DisposeCount = 0;
    }

    public enum Helper
    {
        Collect,
        CollectByKey,
        StreamInto
    }

    [Fact]
    public async Task StreamAsync_WhenFailDirectiveArrivesFirst_ThrowsWithEveryFieldOfTheDirective()
    {
        NullableStreamRequest request = Request(Sequence);
        FakeStreamSession session = new(_ => [Refusal(Sequence, arg0: NullableStreamRequest.StaticOpCode, retryAfterMs: 250, credit: 3)]);

        (List<int?> received, RequestRejectedException? refusal) = await ReadAsync(session, request);

        Assert.Empty(received);
        Assert.NotNull(refusal);
        Assert.Equal(ProtocolReason.RATE_LIMITED, refusal.Reason);
        Assert.Equal(ProtocolAdvice.RETRY, refusal.Action);
        Assert.Equal(NullableStreamRequest.StaticOpCode, refusal.OpCode);
        Assert.Equal(Sequence, refusal.SequenceId);
        Assert.Equal(TimeSpan.FromMilliseconds(250), refusal.RetryAfter);
        Assert.Equal(3, refusal.Credit);
    }

    [Fact]
    public async Task StreamAsync_WhenFailDirectiveFollowsChunks_YieldsThemBeforeThrowing()
    {
        FakeStreamSession session = new(_ => [Chunk(Sequence, 1), Chunk(Sequence, 2), Refusal(Sequence)]);

        (List<int?> received, RequestRejectedException? refusal) = await ReadAsync(session, Request(Sequence));

        Assert.Equal([1, 2], received);
        Assert.NotNull(refusal);
    }

    [Theory]
    [InlineData(Sequence + 1, ControlType.FAIL, 0u)]
    [InlineData(Sequence, ControlType.FAIL, 0x1234u)]
    [InlineData(Sequence, ControlType.FAIL, 0x1_0000u)]
    [InlineData(Sequence, ControlType.ERROR, 0u)]
    public async Task StreamAsync_WhenDirectiveDoesNotRefuseTheRequest_GoesOn(ushort sequenceId, ControlType type, uint arg0)
    {
        FakeStreamSession session = new(_ => [Refusal(sequenceId, type, arg0), Chunk(Sequence, 7, last: true)]);

        (List<int?> received, RequestRejectedException? refusal) = await ReadAsync(session, Request(Sequence));

        Assert.Equal([7], received);
        Assert.Null(refusal);
    }

    [Fact]
    public async Task StreamAsync_WhenFailDirectiveNamesNoOpcode_Throws()
    {
        FakeStreamSession session = new(_ => [Refusal(Sequence, arg0: 0)]);

        (_, RequestRejectedException? refusal) = await ReadAsync(session, Request(Sequence));

        Assert.NotNull(refusal);
        Assert.Equal(0, refusal.OpCode);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(50u)]
    [InlineData(0x7A89u)]
    [InlineData(600_000u)]
    public async Task StreamAsync_WhenTimeoutDirectiveArrives_ThrowsWithoutAnOpcode(uint limit)
    {
        FakeStreamSession session = new(_ => [Refusal(Sequence, ControlType.TIMEOUT, limit, ProtocolReason.TIMEOUT)]);

        (_, RequestRejectedException? refusal) = await ReadAsync(session, Request(Sequence));

        Assert.NotNull(refusal);
        Assert.Equal(ProtocolReason.TIMEOUT, refusal.Reason);
        Assert.Equal(ProtocolAdvice.RETRY, refusal.Action);
        Assert.Equal(0, refusal.OpCode);
    }

    [Fact]
    public async Task StreamAsync_WhenRequestHasNoSequenceId_IgnoresDirectives()
    {
        // Only a session that is not a TransportSession leaves an unset sequence id as it is.
        Mock<ITransportSession> session = new();
        _ = session.SetupGet(s => s.IsConnected).Returns(true);
        _ = session.Setup(s => s.SendAsync(It.IsAny<IPacket>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                foreach (IPacket packet in (IPacket[])[Refusal(0), Chunk(0, 5, last: true)])
                {
                    using BufferLease lease = BufferLease.CopyFrom(packet.Serialize());
                    session.Raise(s => s.OnMessageReceived += null, session.Object, (IBufferLease)lease);
                }
            })
            .Returns(Task.CompletedTask);

        (List<int?> received, RequestRejectedException? refusal) = await ReadAsync(session.Object, Request(0));

        Assert.Equal([5], received);
        Assert.Null(refusal);
    }

    [Fact]
    public async Task StreamAsync_WhenDirectiveFollowsTheEndOfTheStream_CompletesNormally()
    {
        FakeStreamSession session = new(_ => [Chunk(Sequence, 1, last: true), Refusal(Sequence)]);

        (List<int?> received, RequestRejectedException? refusal) = await ReadAsync(session, Request(Sequence));

        Assert.Equal([1], received);
        Assert.Null(refusal);
    }

    [Fact]
    public async Task StreamAsync_WhenCallerStopsBeforeTheRefusal_DisposesUnreadChunks()
    {
        FakeStreamSession session = new(_ => [Chunk(Sequence, 1), Chunk(Sequence, 2), Chunk(Sequence, 3), Refusal(Sequence)]);
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(3));

        await foreach (NullableStreamItem _ in session.StreamAsync<NullableStreamItem>(Request(Sequence), ct: cts.Token))
        {
            break;
        }

        Assert.Equal(2, NullableStreamItem.DisposeCount);
    }

    [Fact]
    public async Task StreamAsync_WhenDispatcherDeliversAfterTheCallerStopped_DoesNotDeserializeTheChunk()
    {
        QueueDispatcher dispatcher = new();
        FakeStreamSession session = new(_ => [Chunk(Sequence, 1)]);
        session.Options.Dispatcher = dispatcher;
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(3));
        IAsyncEnumerator<NullableStreamItem> stream =
            session.StreamAsync<NullableStreamItem>(Request(Sequence), ct: cts.Token).GetAsyncEnumerator();

        ValueTask<bool> first = stream.MoveNextAsync();
        dispatcher.Run();
        Assert.True(await first);

        // Raised while the stream is open, delivered after it has ended.
        session.Emit(Chunk(Sequence, 2));
        await stream.DisposeAsync();
        dispatcher.Run();

        Assert.Equal(0, NullableStreamItem.DisposeCount);
    }

    [Fact]
    public async Task StreamAsync_WhenFrameCannotBeRead_ReportsItAndGoesOn()
    {
        byte[] chunk = Chunk(Sequence, 1).Serialize();
        FakeStreamSession session = new(_ => []);
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(3));
        using DiagnosticCapture diagnostics = new("Subscriptions.");
        IAsyncEnumerator<NullableStreamItem> stream =
            session.StreamAsync<NullableStreamItem>(Request(Sequence), ct: cts.Token).GetAsyncEnumerator();

        ValueTask<bool> first = stream.MoveNextAsync();
        session.Emit(chunk.AsSpan(0, PacketConstants.HeaderSize - 1).ToArray());
        session.Emit(chunk.AsSpan(0, PacketConstants.HeaderSize + 1).ToArray());
        session.Emit(Chunk(Sequence, 9, last: true));

        Assert.True(await first);
        Assert.Equal(9, stream.Current.Capacity);
        Assert.Contains(diagnostics.Events, e => e.Name == Nalix.SDK.DiagnosticsEvents.Subscriptions.HandlerFailed);
        await stream.DisposeAsync();
    }

    [Fact]
    public async Task GetStreamAsync_WhenServerRefuses_ThrowsRequestRejectedException()
    {
        FakeStreamSession session = new(_ => [Refusal(Sequence)]);
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(3));
        RpcStream<NullableStreamItem> stream = new(session, Request(Sequence), null, item => true, default);

        _ = await Assert.ThrowsAsync<RequestRejectedException>(async () =>
        {
            await foreach (NullableStreamItem item in stream.GetStreamAsync(cts.Token))
            {
                item.Dispose();
            }
        });
    }

    [Theory]
    [InlineData(Helper.Collect)]
    [InlineData(Helper.CollectByKey)]
    [InlineData(Helper.StreamInto)]
    public async Task Helpers_WhenRetryableAttemptIsFollowedByAnAcceptedOne_ReturnItsItems(Helper helper)
    {
        FakeStreamSession session = new(attempt => attempt == 1
            ? [Chunk(Sequence + 1, 1), Refusal(Sequence + 1, retryAfterMs: 1)]
            : [Chunk((ushort)(Sequence + attempt), 2, last: true)]);

        List<int?> items = await RunAsync(helper, session);

        Assert.Equal([2], items);
        Assert.Equal(2, session.SendCount);
        Assert.Equal(1, NullableStreamItem.DisposeCount);
    }

    [Theory]
    [InlineData(Helper.Collect)]
    [InlineData(Helper.CollectByKey)]
    [InlineData(Helper.StreamInto)]
    public async Task Helpers_WhenServerAsksToWait_WaitBeforeTheNextAttempt(Helper helper)
    {
        FakeStreamSession session = new(attempt => attempt == 1
            ? [Refusal(Sequence + 1, retryAfterMs: 300)]
            : [Chunk((ushort)(Sequence + attempt), 2, last: true)]);
        long started = Stopwatch.GetTimestamp();

        _ = await RunAsync(helper, session);

        // A little under the 300 ms asked for: a timer may fire a tick early.
        Assert.True(Stopwatch.GetElapsedTime(started) >= TimeSpan.FromMilliseconds(250));
    }

    [Theory]
    [InlineData(Helper.Collect)]
    [InlineData(Helper.CollectByKey)]
    [InlineData(Helper.StreamInto)]
    public async Task Helpers_WhenAdviceIsNotToRetry_ThrowAfterOneRequest(Helper helper)
    {
        FakeStreamSession session = new(attempt =>
        [
            Chunk((ushort)(Sequence + attempt), 1),
            Refusal((ushort)(Sequence + attempt), action: ProtocolAdvice.DO_NOT_RETRY)
        ]);

        _ = await Assert.ThrowsAsync<RequestRejectedException>(() => RunAsync(helper, session));

        Assert.Equal(1, session.SendCount);
        Assert.Equal(1, NullableStreamItem.DisposeCount);
    }

    [Theory]
    [InlineData(Helper.Collect)]
    [InlineData(Helper.CollectByKey)]
    [InlineData(Helper.StreamInto)]
    public async Task Helpers_WhenEveryAttemptIsRefused_ThrowTheLastRefusal(Helper helper)
    {
        FakeStreamSession session = new(attempt => [Refusal((ushort)(Sequence + attempt), retryAfterMs: 1, credit: (ushort)attempt)]);

        RequestRejectedException refusal = await Assert.ThrowsAsync<RequestRejectedException>(() => RunAsync(helper, session));

        Assert.Equal(2, session.SendCount);
        Assert.Equal(2, refusal.Credit);
    }

    [Theory]
    [InlineData(Helper.Collect)]
    [InlineData(Helper.CollectByKey)]
    [InlineData(Helper.StreamInto)]
    public async Task Helpers_WhenTheWaitDoesNotFitTheAttempt_ThrowAtOnce(Helper helper)
    {
        FakeStreamSession session = new(attempt => [Refusal((ushort)(Sequence + attempt), retryAfterMs: 60_000)]);

        _ = await Assert.ThrowsAsync<RequestRejectedException>(() => RunAsync(helper, session));

        Assert.Equal(1, session.SendCount);
    }

    [Fact]
    public async Task CollectStreamAsync_WhenRateLimitNamesNoWait_RepeatsOnlyAfterASecond()
    {
        List<long> sent = [];
        FakeStreamSession session = new(attempt =>
        {
            sent.Add(Stopwatch.GetTimestamp());
            return attempt == 1 ? [Refusal(Sequence + 1)] : [Chunk(Sequence + attempt, 2, last: true)];
        });

        _ = await RunAsync(Helper.Collect, session);

        // A little under the second: a timer may fire a tick early.
        Assert.Equal(2, sent.Count);
        Assert.True(Stopwatch.GetElapsedTime(sent[0], sent[1]) >= TimeSpan.FromMilliseconds(950));
    }

    // With one second per attempt, a wait of one second never fits and no wait always does.
    [Theory]
    [InlineData(ProtocolReason.RATE_LIMITED, 1)]
    [InlineData(ProtocolReason.INTERNAL_ERROR, 2)]
    public async Task CollectStreamAsync_WhenRefusalNamesNoWait_HoldsBackOnlyARateLimit(ProtocolReason reason, int requests)
    {
        FakeStreamSession session = new(attempt => [Refusal(Sequence + attempt, reason: reason)]);
        int made = 0;

        _ = await Assert.ThrowsAsync<RequestRejectedException>(() => session.CollectStreamAsync<NullableStreamItem>(
            () => Request((ushort)(Sequence + ++made)), timeoutMs: 1000));

        Assert.Equal(requests, session.SendCount);
    }

    [Fact]
    public async Task CollectStreamAsync_WhenTheWaitNoLongerFitsWhatIsLeft_ThrowsWithoutASecondRequest()
    {
        FakeStreamSession session = new(attempt => attempt == 1 ? [] : [Chunk(Sequence + attempt, 2, last: true)]);
        int made = 0;
        Task<List<NullableStreamItem>> call = session.CollectStreamAsync<NullableStreamItem>(
            () => Request((ushort)(Sequence + ++made)), timeoutMs: 5000);

        // The delay is the input of the test: the share of the attempt that has passed when the refusal arrives.
        // 4 s fit into the attempt's 5 s, not into what is left of them.
        await Task.Delay(1500);
        session.Emit(Refusal(Sequence + 1, retryAfterMs: 4000));

        _ = await Assert.ThrowsAsync<RequestRejectedException>(() => call);
        Assert.Equal(1, session.SendCount);
    }

    [Fact]
    public async Task CollectStreamAsync_WhenCallerCancelsDuringTheWait_ThrowsAtOnce()
    {
        FakeStreamSession session = new(_ => [Refusal(Sequence + 1, retryAfterMs: 20_000)]);
        using CancellationTokenSource cts = new();

        // The refusal is answered inside the send, so the call returns only once it is waiting to repeat.
        Task<List<NullableStreamItem>> call = session.CollectStreamAsync<NullableStreamItem>(
            () => Request(Sequence + 1), timeoutMs: 30_000, ct: cts.Token);
        Assert.False(call.IsCompleted);
        await cts.CancelAsync();

        _ = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(1, session.SendCount);
    }

    [Fact]
    public async Task StreamAsync_WhenSessionDisconnectsAfterAChunk_YieldsItBeforeThrowing()
    {
        FakeStreamSession session = new(_ => []);
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(3));
        InvalidOperationException lost = new("connection lost");
        await using IAsyncEnumerator<NullableStreamItem> stream =
            session.StreamAsync<NullableStreamItem>(Request(Sequence), ct: cts.Token).GetAsyncEnumerator();

        ValueTask<bool> first = stream.MoveNextAsync();
        session.Emit(Chunk(Sequence, 1));
        session.RaiseDisconnect(lost);

        Assert.True(await first);
        Assert.Equal(1, stream.Current.Capacity);
        InvalidOperationException thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () => await stream.MoveNextAsync());
        Assert.Same(lost, thrown);
    }

    [Fact]
    public async Task StreamIntoAsync_WhenAttemptIsRefused_EmptiesTheTargetAndReportsIt()
    {
        FakeStreamSession session = new(attempt =>
        [
            Chunk((ushort)(Sequence + attempt), 1),
            Refusal((ushort)(Sequence + attempt), action: ProtocolAdvice.DO_NOT_RETRY)
        ]);
        List<NullableStreamItem> target = [];
        List<int> sizes = [];
        int requests = 0;

        _ = await Assert.ThrowsAsync<RequestRejectedException>(() => session.StreamIntoAsync<NullableStreamItem, int?>(
            () => Request((ushort)(Sequence + ++requests)), target, item => item.Capacity, () => sizes.Add(target.Count), batchCount: 1));

        Assert.Empty(target);
        Assert.Equal([1, 0], sizes);
    }

    // The token bounds every call, so a helper that waited out a long retry-after fails the test instead of hanging it.
    private static async Task<List<int?>> RunAsync(Helper helper, FakeStreamSession session)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
        int requests = 0;
        IPacket Next() => Request((ushort)(Sequence + ++requests));

        List<NullableStreamItem> items = [];
        switch (helper)
        {
            case Helper.Collect:
                items = await session.CollectStreamAsync<NullableStreamItem>(Next, ct: cts.Token);
                break;
            case Helper.CollectByKey:
                items = await session.CollectStreamAsync<NullableStreamItem, int?>(Next, item => item.Capacity, ct: cts.Token);
                break;
            default:
                await session.StreamIntoAsync<NullableStreamItem, int?>(Next, items, item => item.Capacity, () => { }, ct: cts.Token);
                break;
        }

        return [.. items.Select(item => item.Capacity)];
    }

    private static async Task<(List<int?> Received, RequestRejectedException? Refusal)> ReadAsync(
        ITransportSession session, NullableStreamRequest request)
    {
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(3));
        List<int?> received = [];

        try
        {
            await foreach (NullableStreamItem item in session.StreamAsync<NullableStreamItem>(request, ct: cts.Token))
            {
                received.Add(item.Capacity);
            }
        }
        catch (RequestRejectedException refusal)
        {
            return (received, refusal);
        }

        return (received, null);
    }

    private static NullableStreamRequest Request(ushort sequenceId)
    {
        NullableStreamRequest request = new();
        request.Header = request.Header with { SequenceId = sequenceId };
        return request;
    }

    private static NullableStreamItem Chunk(int sequenceId, int capacity, bool last = false)
    {
        NullableStreamItem chunk = new() { Capacity = capacity, IsEndOfStream = last };
        chunk.Header = chunk.Header with { SequenceId = (ushort)sequenceId };
        return chunk;
    }

    private static Directive Refusal(
        int sequenceId, ControlType type = ControlType.FAIL, uint arg0 = 0,
        ProtocolReason reason = ProtocolReason.RATE_LIMITED, ProtocolAdvice action = ProtocolAdvice.RETRY,
        uint retryAfterMs = 0, ushort credit = 0)
    {
        Directive directive = new();
        directive.Initialize(type, reason, action, sequenceId: (ushort)sequenceId, arg0: arg0, arg1: retryAfterMs, arg2: credit);
        return directive;
    }

    private sealed class QueueDispatcher : IThreadDispatcher
    {
        private readonly Queue<Action> _work = new();

        public void Post(Action action) => _work.Enqueue(action);

        public void Run()
        {
            while (_work.TryDequeue(out Action? action))
            {
                action();
            }
        }
    }
}
