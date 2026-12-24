// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Dispatching;

[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class InlinePacketDispatcherTests
{
    /// <summary>
    /// A malformed frame can make the opcode extractor throw. The dispatcher runs on a thread-pool work item, so the
    /// exception must be contained: the lease released and the connection's error count incremented.
    /// </summary>
    [Fact]
    public void ExecutePacketAsync_WhenOpCodeExtractorThrows_DisposesLeaseAndCountsError()
    {
        InlinePacketDispatcher dispatcher = new();
        MethodInfo execute = typeof(InlinePacketDispatcher).GetMethod("ExecutePacketAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

        using FakeConnection connection = new() { PacketClassifier = new ThrowingExtractor() };
        CountingLease lease = new(new byte[16]);

        ValueTask result = default;
        Exception? thrown = null;
        try
        {
            result = (ValueTask)execute.Invoke(dispatcher, [connection, lease, CancellationToken.None])!;
        }
        catch (TargetInvocationException ex)
        {
            thrown = ex.InnerException;
        }

        Assert.Null(thrown);
        Assert.True(result.IsCompletedSuccessfully);
        Assert.Equal(1, lease.DisposeCount);
        Assert.Equal(1, connection.ErrorCount);
    }

    /// <summary>
    /// The lease is borrowed: when the dispatcher rejects a packet without queuing it, the caller still owns the
    /// lease and releases it. Disposing it here as well would release the caller's reference a second time.
    /// </summary>
    [Theory]
    [InlineData(false, 16)]
    [InlineData(true, 1)]
    public void HandlePacket_WhenPacketIsRejected_DoesNotDisposeBorrowedLease(bool running, int frameLength)
    {
        using InlinePacketDispatcher dispatcher = new();
        if (running)
        {
            dispatcher.Activate();
        }

        using FakeConnection connection = new();
        CountingLease lease = new(new byte[frameLength]);

        dispatcher.HandlePacket(lease, connection);
        dispatcher.HandlePacket(lease, null!);

        Assert.Equal(0, lease.DisposeCount);
        Assert.Equal(running ? 1 : 0, connection.ErrorCount);
    }

    /// <summary>
    /// Every queued packet runs exactly once, also when the pooled work items are reused across many packets.
    /// </summary>
    [Fact]
    public async Task HandlePacket_ManyPackets_RunsEachOnceAndReleasesEveryLease()
    {
        using InlinePacketDispatcher dispatcher = new();
        dispatcher.Activate();
        using FakeConnection connection = new() { PacketClassifier = new ThrowingExtractor() };

        CountingLease[] leases = new CountingLease[500];
        for (int i = 0; i < leases.Length; i++)
        {
            leases[i] = new CountingLease(new byte[16]);
            dispatcher.HandlePacket(leases[i], connection);
        }

        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (Array.Exists(leases, l => l.DisposeCount == 0) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.All(leases, l => Assert.Equal(1, l.DisposeCount));
    }

    /// <summary>
    /// Queuing a packet uses a pooled work item instead of a callback with a state tuple (48 B per packet).
    /// Only one packet is in flight at a time: with a backlog, the calling thread's work queue doubles its array and
    /// the pool creates more work items, and how large the backlog gets depends on how busy the thread pool is.
    /// </summary>
    [Fact]
    public async Task HandlePacket_AfterWarmUp_DoesNotAllocatePerPacket()
    {
        using InlinePacketDispatcher dispatcher = new();
        dispatcher.Activate();
        using FakeConnection connection = new() { PacketClassifier = new ThrowingExtractor() };
        CountingLease lease = new(new byte[16]);

        const int Count = 1000;
        long allocated = 0;
        for (int i = 0; i < 2 * Count; i++)
        {
            TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
            lease.Released = released;

            long before = GC.GetAllocatedBytesForCurrentThread();
            dispatcher.HandlePacket(lease, connection);
            long after = GC.GetAllocatedBytesForCurrentThread();

            // The first half warms up the pool and the queue.
            if (i >= Count)
            {
                allocated += after - before;
            }

            await released.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }

        Assert.True(allocated < Count * 16, $"Queuing {Count} packets allocated {allocated} bytes on the calling thread.");
    }

    private static async Task WaitForDisposeCountAsync(CountingLease lease, int expected)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (lease.DisposeCount < expected && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.Equal(expected, lease.DisposeCount);
    }

    private sealed class ThrowingExtractor : IOpCodeExtractor
    {
        public ushort Extract(ReadOnlySpan<byte> payload) => throw new InvalidOperationException("malformed frame");
    }

    private sealed class CountingLease(byte[] buffer) : IBufferLease
    {
        private int _disposeCount;

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public int Length => buffer.Length;


        public bool EncryptedOnWire { get; set; }

        public TaskCompletionSource? Released { get; set; }

        public int Capacity => buffer.Length;

        public Span<byte> Span => buffer;

        public Span<byte> SpanFull => buffer;

        public ReadOnlyMemory<byte> Memory => buffer;

        public void Retain() { }

        public void CommitLength(int length) { }

        public bool ReleaseOwnership(out byte[]? buf, out int start, out int length)
        {
            buf = buffer;
            start = 0;
            length = buffer.Length;
            return true;
        }

        public void Dispose()
        {
            _ = Interlocked.Increment(ref _disposeCount);
            _ = this.Released?.TrySetResult();
        }
    }
}
