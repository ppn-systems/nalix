// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;
using Nalix.Environment.Memory;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;
using Nalix.SDK.Tests.TestSupport;

namespace Nalix.SDK.Tests.Transport.Extensions;

[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class StreamExtensionsTests
{
    public StreamExtensionsTests()
    {
        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }
    }

    [Fact]
    public async Task StreamAsync_WhenTerminalNullableFieldIsNull_YieldsItemAndCompletes()
    {
        NullableStreamRequest request = new();
        request.Header = request.Header with { SequenceId = 1001 };

        NullableStreamItem response = new()
        {
            IsEndOfStream = true,
            Capacity = null,
            Duration = TimeSpan.FromSeconds(1)
        };
        response.Header = response.Header with { SequenceId = request.Header.SequenceId };

        NullableStreamItem result = await ReadSingleStreamItemAsync(request, response);

        Assert.True(result.IsEndOfStream);
        Assert.Null(result.Capacity);
        Assert.Equal(TimeSpan.FromSeconds(1), result.Duration);
    }

    [Fact]
    public async Task StreamAsync_WhenTerminalNullableFieldHasValue_YieldsItemAndCompletes()
    {
        NullableStreamRequest request = new();
        request.Header = request.Header with { SequenceId = 1002 };

        NullableStreamItem response = new()
        {
            IsEndOfStream = true,
            Capacity = 128,
            Duration = null
        };
        response.Header = response.Header with { SequenceId = request.Header.SequenceId };

        NullableStreamItem result = await ReadSingleStreamItemAsync(request, response);

        Assert.True(result.IsEndOfStream);
        Assert.Equal(128, result.Capacity);
        Assert.Null(result.Duration);
    }

    [Fact]
    public async Task StreamAsync_WhenCallerDisposesTheLastChunkImmediately_StillCompletes()
    {
        NullableStreamRequest request = new();
        request.Header = request.Header with { SequenceId = 2001 };

        GatedStreamItem last = new() { IsEndOfStream = true };
        last.Header = last.Header with { SequenceId = 2001 };
        byte[] lastFrame = last.Serialize();

        FakeStreamSession session = new(_ => []);
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(5));
        IAsyncEnumerator<GatedStreamItem> stream = session.StreamAsync<GatedStreamItem>(request, ct: cts.Token).GetAsyncEnumerator();

        try
        {
            // The first MoveNextAsync sends the request and then waits for a chunk.
            ValueTask<bool> first = stream.MoveNextAsync();

            // Deliver the end-of-stream chunk from another thread while the caller is waiting for it. The chunk's end
            // flag reads as false once the caller has disposed it, as a pooled packet's would after it is recycled.
            GatedStreamItem.HoldEndFlagReads = true;
            Task delivery = Task.Run(() => session.Emit(lastFrame));

            Assert.True(await first);
            stream.Current.Dispose();

            // The stream must end after its last chunk instead of waiting for a chunk that never comes.
            Assert.False(await stream.MoveNextAsync());
            await delivery;
        }
        finally
        {
            GatedStreamItem.HoldEndFlagReads = false;
            await stream.DisposeAsync();
        }
    }

    [Fact]
    public async Task StreamAsync_WhenRequestSequenceIdIsUnset_StillReceivesReply()
    {
        // Regression test: the request is left at SequenceId 0, exactly as a caller who forgot to
        // stamp it would send it. The response below is stamped with the id a *fresh* session's own
        // outbound counter produces on its first send (1) — the same value TcpSession/UdpSession/
        // WebSocketSession's SendAsync would have stamped the wire packet with, had StreamAsync not
        // pre-stamped it itself. Before the fix, StreamAsync latched expectedSeqId = 0 (the request's
        // unset value) before ever sending, so this reply — matching what actually went out — would
        // never equal expectedSeqId and would be silently disposed: no exception, the stream just
        // never completes.
        NullableStreamRequest request = new();
        Assert.Equal(0, request.Header.SequenceId);

        NullableStreamItem response = new() { IsEndOfStream = true, Capacity = 42 };
        response.Header = response.Header with { SequenceId = 1 };

        FakeStreamSession session = new(response);
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(3));

        List<NullableStreamSnapshot> snapshots = [];
        await foreach (NullableStreamItem item in session.StreamAsync<NullableStreamItem>(request, ct: cts.Token))
        {
            snapshots.Add(new NullableStreamSnapshot(
                item.Header.SequenceId, item.IsEndOfStream, item.Capacity, item.Duration));
        }

        // The request must have been stamped with a real id before send, matching the reply's id.
        Assert.Equal(1, request.Header.SequenceId);
        NullableStreamSnapshot snapshot = Assert.Single(snapshots);
        Assert.Equal(42, snapshot.Capacity);
    }

    [Fact]
    public async Task StreamAsync_WhenSequenceDoesNotMatch_DoesNotDeserializeThePacket()
    {
        NullableStreamItem.DisposeCount = 0;

        NullableStreamRequest request = new();
        request.Header = request.Header with { SequenceId = 1003 };

        NullableStreamItem ignored = new()
        {
            IsEndOfStream = false,
            Capacity = 64,
            Duration = null
        };
        ignored.Header = ignored.Header with { SequenceId = 9999 };

        NullableStreamItem response = new()
        {
            IsEndOfStream = true,
            Capacity = 128,
            Duration = null
        };
        response.Header = response.Header with { SequenceId = request.Header.SequenceId };

        FakeStreamSession session = new(ignored, response);
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(3));

        List<NullableStreamSnapshot> snapshots = await ReadAllSnapshotsAsync(session, request, cts.Token);

        NullableStreamSnapshot snapshot = Assert.Single(snapshots);
        Assert.Equal(request.Header.SequenceId, snapshot.SequenceId);

        // A deserialized packet of another stream would have to be disposed: the header alone rules it out.
        Assert.Equal(0, NullableStreamItem.DisposeCount);
    }

    [Fact]
    public async Task StreamAsync_WhenOptionsAreInvalid_ThrowsBeforeSending()
    {
        NullableStreamRequest request = new();
        request.Header = request.Header with { SequenceId = 1004 };

        NullableStreamItem response = new() { IsEndOfStream = true };
        response.Header = response.Header with { SequenceId = request.Header.SequenceId };

        int sends = 0;
        FakeStreamSession session = new(attempt =>
        {
            sends = attempt;
            return [response];
        });
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(3));

        _ = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
        {
            await foreach (NullableStreamItem item in session.StreamAsync<NullableStreamItem>(
                request, RequestOptions.Default.WithTimeout(-1), cts.Token))
            {
                item.Dispose();
            }
        });

        Assert.Equal(0, sends);
    }

    [Fact]
    public async Task CollectStreamAsync_WhenExplicitTerminatorArrives_SkipsTerminator()
    {
        NullableStreamRequest request = new();
        request.Header = request.Header with { SequenceId = 1004 };

        NullableStreamItem item = new() { Capacity = 10 };
        item.Header = item.Header with { SequenceId = request.Header.SequenceId };

        NullableStreamItem terminator = new() { IsEndOfStream = true, IsTerminator = true };
        terminator.Header = terminator.Header with { SequenceId = request.Header.SequenceId };

        FakeStreamSession session = new(item, terminator);

        List<NullableStreamItem> items = await session.CollectStreamAsync<NullableStreamItem>(() => request);

        NullableStreamItem result = Assert.Single(items);
        Assert.Equal(10, result.Capacity);
    }

    [Fact]
    public async Task CollectStreamAsync_WhenRetrySucceeds_UsesFreshRequest()
    {
        int requestCount = 0;

        FakeStreamSession session = new(attempt =>
        {
            NullableStreamItem item = new() { Capacity = attempt };
            item.Header = item.Header with { SequenceId = (ushort)(2000 + attempt) };

            if (attempt == 1)
            {
                return [item];
            }

            item.IsEndOfStream = true;
            return [item];
        });

        List<NullableStreamItem> items = await session.CollectStreamAsync<NullableStreamItem>(
            () =>
            {
                requestCount++;
                NullableStreamRequest request = new();
                request.Header = request.Header with { SequenceId = (ushort)(2000 + requestCount) };
                return request;
            },
            timeoutMs: 25,
            maxAttempts: 2);

        NullableStreamItem result = Assert.Single(items);
        Assert.Equal(2, requestCount);
        Assert.Equal(2, result.Capacity);
    }

    [Fact]
    public async Task CollectStreamAsync_WhenDuplicateKeyArrives_DisposesDuplicate()
    {
        NullableStreamItem.DisposeCount = 0;

        NullableStreamRequest request = new();
        request.Header = request.Header with { SequenceId = 1005 };

        NullableStreamItem first = new() { Capacity = 7 };
        first.Header = first.Header with { SequenceId = request.Header.SequenceId };

        NullableStreamItem duplicate = new() { Capacity = 7 };
        duplicate.Header = duplicate.Header with { SequenceId = request.Header.SequenceId };

        NullableStreamItem terminal = new() { Capacity = 8, IsEndOfStream = true };
        terminal.Header = terminal.Header with { SequenceId = request.Header.SequenceId };

        FakeStreamSession session = new(first, duplicate, terminal);

        List<NullableStreamItem> items = await session.CollectStreamAsync<NullableStreamItem, int?>(
            () => request,
            item => item.Capacity);

        Assert.Collection(
            items,
            item => Assert.Equal(7, item.Capacity),
            item => Assert.Equal(8, item.Capacity));
        Assert.Equal(1, NullableStreamItem.DisposeCount);
    }

    [Fact]
    public async Task StreamIntoAsync_WithBatchCountOfOne_InvokesCallbackPerItem()
    {
        NullableStreamRequest request = new();
        request.Header = request.Header with { SequenceId = 1006 };

        NullableStreamItem first = new() { Capacity = 1 };
        first.Header = first.Header with { SequenceId = request.Header.SequenceId };

        NullableStreamItem second = new() { Capacity = 2, IsEndOfStream = true };
        second.Header = second.Header with { SequenceId = request.Header.SequenceId };

        FakeStreamSession session = new(first, second);
        List<NullableStreamItem> target = [];
        int callbackCount = 0;

        await session.StreamIntoAsync<NullableStreamItem, int?>(
            () => request,
            target,
            item => item.Capacity,
            () => callbackCount++,
            batchCount: 1);

        Assert.Collection(
            target,
            item => Assert.Equal(1, item.Capacity),
            item => Assert.Equal(2, item.Capacity));
        Assert.Equal(2, callbackCount);
    }

    [Fact]
    public async Task StreamAsync_WhenCallerCancelsWhileInactivityTimeoutActive_ThrowsOperationCanceledExceptionPromptly()
    {
        NullableStreamRequest request = new();
        request.Header = request.Header with { SequenceId = 1007 };

        // Server sends nothing
        FakeStreamSession session = new(_ => []);
        using CancellationTokenSource cts = new();
        cts.CancelAfter(50);

        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (NullableStreamItem _ in session.StreamAsync<NullableStreamItem>(
                request, ct: cts.Token, inactivityTimeoutMs: 10_000))
            {
            }
        });

        TimeSpan elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(start);
        Assert.True(elapsed < TimeSpan.FromSeconds(2), $"Expected prompt cancellation, but took {elapsed.TotalMilliseconds}ms.");
    }

    private static async Task<NullableStreamItem> ReadSingleStreamItemAsync(NullableStreamRequest request, NullableStreamItem response)
    {
        FakeStreamSession session = new(response);
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(3));

        Task<List<NullableStreamSnapshot>> readTask = ReadAllSnapshotsAsync(session, request, cts.Token);
        Task completed = await Task.WhenAny(readTask, Task.Delay(TimeSpan.FromSeconds(3), cts.Token));

        Assert.Same(readTask, completed);

        List<NullableStreamSnapshot> snapshots = await readTask;
        NullableStreamSnapshot snapshot = Assert.Single(snapshots);

        Assert.Equal(response.Header.SequenceId, snapshot.SequenceId);

        return new NullableStreamItem
        {
            Header = new PacketHeader { SequenceId = snapshot.SequenceId },
            IsEndOfStream = snapshot.IsEndOfStream,
            Capacity = snapshot.Capacity,
            Duration = snapshot.Duration
        };
    }

    [Fact]
    public async Task StreamAsync_WhenCallerStopsEarly_DisposesBufferedChunks()
    {
        NullableStreamItem.DisposeCount = 0;

        NullableStreamRequest request = new();
        request.Header = request.Header with { SequenceId = 1006 };

        NullableStreamItem first = new() { Capacity = 1 };
        NullableStreamItem second = new() { Capacity = 2 };
        NullableStreamItem last = new() { Capacity = 3, IsEndOfStream = true };
        first.Header = first.Header with { SequenceId = request.Header.SequenceId };
        second.Header = second.Header with { SequenceId = request.Header.SequenceId };
        last.Header = last.Header with { SequenceId = request.Header.SequenceId };

        FakeStreamSession session = new(first, second, last);
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(3));

        int? taken = null;
        await foreach (NullableStreamItem item in session.StreamAsync<NullableStreamItem>(request, ct: cts.Token))
        {
            taken = item.Capacity;
            break;
        }

        Assert.Equal(1, taken);
        Assert.Equal(2, NullableStreamItem.DisposeCount);
    }

    [Fact]
    public async Task CollectStreamAsync_WhenAttemptTimesOut_DisposesPartialItems()
    {
        NullableStreamItem.DisposeCount = 0;
        int requestCount = 0;

        List<NullableStreamItem> items = await CreatePartialFirstAttemptSession().CollectStreamAsync<NullableStreamItem>(
            () => NextRequest(ref requestCount),
            timeoutMs: 25,
            maxAttempts: 2);

        NullableStreamItem result = Assert.Single(items);
        Assert.Equal(2, result.Capacity);
        Assert.Equal(1, NullableStreamItem.DisposeCount);
    }

    [Fact]
    public async Task CollectStream_WithKeySelectorOnTimeout_DisposesPartialItems()
    {
        NullableStreamItem.DisposeCount = 0;
        int requestCount = 0;

        List<NullableStreamItem> items = await CreatePartialFirstAttemptSession().CollectStreamAsync<NullableStreamItem, int?>(
            () => NextRequest(ref requestCount),
            item => item.Capacity,
            timeoutMs: 25,
            maxAttempts: 2);

        NullableStreamItem result = Assert.Single(items);
        Assert.Equal(2, result.Capacity);
        Assert.Equal(1, NullableStreamItem.DisposeCount);
    }

    [Fact]
    public async Task StreamIntoAsync_WhenAttemptTimesOut_DisposesPartialItems()
    {
        NullableStreamItem.DisposeCount = 0;
        int requestCount = 0;
        List<NullableStreamItem> target = [];

        await CreatePartialFirstAttemptSession().StreamIntoAsync<NullableStreamItem, int?>(
            () => NextRequest(ref requestCount),
            target,
            item => item.Capacity,
            () => { },
            batchCount: 1,
            timeoutMs: 25,
            maxAttempts: 2);

        NullableStreamItem result = Assert.Single(target);
        Assert.Equal(2, result.Capacity);
        Assert.Equal(1, NullableStreamItem.DisposeCount);
    }

    [Fact]
    public async Task CollectStreamAsync_WhenKeySelectorThrows_DisposesTheItemBeingKeyed()
    {
        NullableStreamItem.DisposeCount = 0;
        FakeStreamSession session = CreateThreeItemSession(1010, out NullableStreamRequest request);

        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => session.CollectStreamAsync<NullableStreamItem, int?>(
            () => request,
            item => item.Capacity == 2 ? throw new InvalidOperationException("bad key") : item.Capacity));

        // The collected first item, the item whose key failed and the unread terminal chunk all go back.
        Assert.Equal(3, NullableStreamItem.DisposeCount);
    }

    [Fact]
    public async Task StreamIntoAsync_WhenKeySelectorThrows_DisposesTheItemBeingKeyed()
    {
        NullableStreamItem.DisposeCount = 0;
        FakeStreamSession session = CreateThreeItemSession(1011, out NullableStreamRequest request);
        List<NullableStreamItem> target = [];

        _ = await Assert.ThrowsAsync<InvalidOperationException>(() => session.StreamIntoAsync<NullableStreamItem, int?>(
            () => request,
            target,
            item => item.Capacity == 2 ? throw new InvalidOperationException("bad key") : item.Capacity,
            () => { }));

        // The first item stays in the caller's list; the item whose key failed and the unread terminal chunk go back.
        NullableStreamItem kept = Assert.Single(target);
        Assert.Equal(1, kept.Capacity);
        Assert.Equal(2, NullableStreamItem.DisposeCount);
    }

    private static FakeStreamSession CreateThreeItemSession(ushort sequenceId, out NullableStreamRequest request)
    {
        request = new NullableStreamRequest();
        request.Header = request.Header with { SequenceId = sequenceId };

        NullableStreamItem first = new() { Capacity = 1 };
        first.Header = first.Header with { SequenceId = sequenceId };

        NullableStreamItem second = new() { Capacity = 2 };
        second.Header = second.Header with { SequenceId = sequenceId };

        NullableStreamItem terminal = new() { Capacity = 3, IsEndOfStream = true };
        terminal.Header = terminal.Header with { SequenceId = sequenceId };

        return new FakeStreamSession(first, second, terminal);
    }

    // The first attempt sends one item and never ends; the second sends one item that ends the stream.
    private static FakeStreamSession CreatePartialFirstAttemptSession() => new(attempt =>
    {
        NullableStreamItem item = new() { Capacity = attempt, IsEndOfStream = attempt > 1 };
        item.Header = item.Header with { SequenceId = (ushort)(3000 + attempt) };
        return [item];
    });

    private static NullableStreamRequest NextRequest(ref int requestCount)
    {
        requestCount++;
        NullableStreamRequest request = new();
        request.Header = request.Header with { SequenceId = (ushort)(3000 + requestCount) };
        return request;
    }

    private static async Task<List<NullableStreamSnapshot>> ReadAllSnapshotsAsync(
        FakeStreamSession session,
        NullableStreamRequest request,
        CancellationToken cancellationToken)
    {
        List<NullableStreamSnapshot> snapshots = [];

        await foreach (NullableStreamItem item in session.StreamAsync<NullableStreamItem>(request, ct: cancellationToken))
        {
            snapshots.Add(new NullableStreamSnapshot(
                item.Header.SequenceId,
                item.IsEndOfStream,
                item.Capacity,
                item.Duration));
        }

        return snapshots;
    }

    private readonly record struct NullableStreamSnapshot(
        ushort SequenceId,
        bool IsEndOfStream,
        int? Capacity,
        TimeSpan? Duration);
}
