// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Primitives;
using Nalix.Environment.Memory;
using Nalix.Runtime.Extensions;
using Xunit;

namespace Nalix.Runtime.Tests.Extensions;

/// <summary>Runs alone: it swaps the process-wide byte array pool.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class BufferPoolSwapCollection
{
    public const string Name = "BufferPoolSwap";
}

[Collection(BufferPoolSwapCollection.Name)]
public sealed class BroadcastPreCompressionScrubTests
{
    private const int PayloadSize = 4096;
    private static readonly byte[] s_payload = CreatePayload();

    [Fact]
    public async Task BroadcastAsync_EncryptedIncompressiblePacket_ScrubsTheDiscardedCompressedFrame()
    {
        LeakCountingPool spy = new();
        BufferLease.ByteArrayPool.Configure(spy);
        try
        {
            await new NullBroadcaster().BroadcastAsync(new IncompressiblePacket(), enableEncrypt: true);
        }
        finally
        {
            BufferLease.ByteArrayPool.Configure(new SharedPool());
        }

        // The compressed attempt is discarded because it does not pay off; it held the plaintext and went back to the
        // pool unscrubbed. (Debug builds poison disposed leases, which hides this; CI runs Release.)
        Assert.Equal(0, spy.Leaks);
    }

    private static byte[] CreatePayload()
    {
        byte[] payload = new byte[PayloadSize];
        new Random(4321).NextBytes(payload);
        return payload;
    }

    private sealed class LeakCountingPool : IBufferPoolManager
    {
        public int Leaks;

        public byte[] Rent(int minimumLength = 256) => System.Buffers.ArrayPool<byte>.Shared.Rent(minimumLength);

        public void Return(byte[]? array, bool arrayClear = false)
        {
            if (array is null)
            {
                return;
            }

            if (!arrayClear && array.AsSpan().IndexOf(s_payload.AsSpan(100, 32)) >= 0)
            {
                _ = Interlocked.Increment(ref this.Leaks);
            }

            System.Buffers.ArrayPool<byte>.Shared.Return(array, arrayClear);
        }

        public string GenerateReport() => string.Empty;

        public void WriteReportData(Utf8JsonWriter writer)
        {
        }
    }

    /// <summary>The pool the process starts with: ArrayPool&lt;byte&gt;.Shared.</summary>
    private sealed class SharedPool : IBufferPoolManager
    {
        public byte[] Rent(int minimumLength = 256) => System.Buffers.ArrayPool<byte>.Shared.Rent(minimumLength);

        public void Return(byte[]? array, bool arrayClear = false)
        {
            if (array is not null)
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(array, arrayClear);
            }
        }

        public string GenerateReport() => string.Empty;

        public void WriteReportData(Utf8JsonWriter writer)
        {
        }
    }

    private sealed class IncompressiblePacket : IPacket
    {
        public int Length => PacketConstants.HeaderSize + PayloadSize;

        public PacketHeader Header { get; set; }

        public byte[] Serialize()
        {
            byte[] buffer = new byte[this.Length];
            _ = this.Serialize(buffer);
            return buffer;
        }

        public int Serialize(Span<byte> buffer)
        {
            buffer[..PacketConstants.HeaderSize].Clear();
            s_payload.CopyTo(buffer[PacketConstants.HeaderSize..]);
            return this.Length;
        }
    }

    private sealed class NullBroadcaster : IConnectionBroadcaster
    {
        public Task BroadcastAsync<TState, TSender>(TState state, TSender sender, CancellationToken cancellationToken = default)
            where TSender : struct, IConnectionSender<TState> => Task.CompletedTask;

        public Task MulticastAsync<TState, TSender>(IConnectionGroupRegistry groupProvider, string groupName, TState state, TSender sender, CancellationToken cancellationToken = default)
            where TSender : struct, IConnectionSender<TState> => Task.CompletedTask;

        public Task MulticastExceptAsync<TState, TSender>(IConnectionGroupRegistry groupProvider, string groupName, IConnection excludedConnection, TState state, TSender sender, CancellationToken cancellationToken = default)
            where TSender : struct, IConnectionSender<TState> => Task.CompletedTask;

        public Task BroadcastAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task MulticastAsync(IConnectionGroupRegistry groupProvider, string groupName, ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task MulticastExceptAsync(IConnectionGroupRegistry groupProvider, string groupName, IConnection excludedConnection, ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task BroadcastWhereAsync(ReadOnlyMemory<byte> message, Func<IConnection, bool> predicate, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
