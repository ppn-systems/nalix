// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using Nalix.Codec.DataFrames;
using Nalix.SDK.Transport.Rpc;
using Nalix.SDK.Tests.TestSupport;

namespace Nalix.SDK.Tests.Transport.Rpc;

[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class RpcStreamTests
{
    public RpcStreamTests()
    {
        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }
    }

    [Fact]
    public async Task GetStreamAsync_WhenPredicateRejectsChunk_DisposesRejectedChunk()
    {
        NullableStreamItem.DisposeCount = 0;

        NullableStreamRequest request = new();
        request.Header = request.Header with { SequenceId = 2001 };

        NullableStreamItem rejected = new() { IsEndOfStream = false, Capacity = 1 };
        rejected.Header = rejected.Header with { SequenceId = request.Header.SequenceId };
        NullableStreamItem accepted = new() { IsEndOfStream = true, Capacity = 2 };
        accepted.Header = accepted.Header with { SequenceId = request.Header.SequenceId };

        FakeStreamSession session = new(rejected, accepted);
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(3));
        RpcStream<NullableStreamItem> stream = new(session, request, null, item => item.Capacity == 2, default);

        List<int?> received = [];
        await foreach (NullableStreamItem item in stream.GetStreamAsync(cts.Token))
        {
            received.Add(item.Capacity);
            item.Dispose();
        }

        Assert.Equal([2], received);
        Assert.Equal(2, NullableStreamItem.DisposeCount);
    }

    [Fact]
    public async Task GetStreamAsync_WhenPredicateThrows_DisposesChunkAndRethrows()
    {
        NullableStreamItem.DisposeCount = 0;

        NullableStreamRequest request = new();
        request.Header = request.Header with { SequenceId = 2002 };

        NullableStreamItem chunk = new() { IsEndOfStream = true, Capacity = 1 };
        chunk.Header = chunk.Header with { SequenceId = request.Header.SequenceId };

        FakeStreamSession session = new(chunk);
        using CancellationTokenSource cts = new(TimeSpan.FromSeconds(3));
        RpcStream<NullableStreamItem> stream = new(
            session, request, null, _ => throw new InvalidOperationException("predicate failed"), default);

        _ = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (NullableStreamItem item in stream.GetStreamAsync(cts.Token))
            {
                item.Dispose();
            }
        });

        Assert.Equal(1, NullableStreamItem.DisposeCount);
    }
}
