// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading;
using Nalix.Abstractions;
using Nalix.Environment.Memory;
using Nalix.Environment.Tests.TestSupport;
using Nalix.Framework.Memory.Objects;

namespace Nalix.Environment.Tests.Memory;

/// <summary>Who returns the buffer when owners on several threads let go of a lease.</summary>
[Collection(LeasePoolCollection.Name)]
public sealed class BufferLeaseOwnershipTests : IDisposable
{
    private readonly TrackingPool _pool = new();
    private readonly IObjectPoolManager? _previousShellPool = BufferLease.ShellPoolManager;

    public BufferLeaseOwnershipTests() => BufferLease.ByteArrayPool.Configure(_pool);

    public void Dispose()
    {
        BufferLease.ShellPoolManager = _previousShellPool;
        BufferLease.ByteArrayPool.Configure(new SharedPool());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Dispose_WhenOwnersOnSeveralThreadsReleaseAndDetach_ReturnsEveryBufferOnce(bool configuredShellPool)
    {
        const int ThreadCount = 4;
        const int Rounds = 2_000;
        const int PerThread = 4;

        using ObjectPoolManager shells = new();
        BufferLease.ShellPoolManager = configuredShellPool ? shells : null;

        BufferLease[] leases = new BufferLease[ThreadCount * PerThread];
        ConcurrentQueue<Exception> failures = new();
        int detached = 0;
        using Barrier barrier = new(ThreadCount);
        Thread[] threads = new Thread[ThreadCount];

        for (int t = 0; t < ThreadCount; t++)
        {
            int thread = t;
            threads[t] = new Thread(() =>
            {
                System.Random random = new(thread);
                try
                {
                    for (int round = 0; round < Rounds; round++)
                    {
                        // Rent: one reference for every thread.
                        for (int i = thread * PerThread; i < (thread + 1) * PerThread; i++)
                        {
                            BufferLease lease = BufferLease.Rent(64);
                            lease.SpanFull[0] = (byte)i;
                            lease.CommitLength(1);
                            for (int owner = 1; owner < ThreadCount; owner++)
                            {
                                lease.Retain();
                            }

                            leases[i] = lease;
                        }

                        barrier.SignalAndWait();

                        // Release: each thread uses its own reference only, and never ReleaseOwnership and Dispose at once.
                        for (int i = 0; i < leases.Length; i++)
                        {
                            BufferLease lease = leases[i];
                            Assert.Equal((byte)i, lease.Span[0]);

                            if (random.Next(2) == 0)
                            {
                                lease.Retain();
                                lease.Dispose();
                            }

                            if (lease.ReleaseOwnership(out byte[]? buffer, out _, out _))
                            {
                                Interlocked.Increment(ref detached);
                                BufferLease.ByteArrayPool.Return(buffer!);
                            }

                            lease.Dispose();
                        }

                        barrier.SignalAndWait();
                    }
                }
                catch (Exception ex)
                {
                    failures.Enqueue(ex);
                    barrier.RemoveParticipant();
                }
            });
            threads[t].Start();
        }

        foreach (Thread thread in threads)
        {
            Assert.True(thread.Join(TimeSpan.FromMinutes(2)));
        }

        Assert.Empty(failures);
        Assert.Equal(0, _pool.ForeignReturns);
        Assert.Equal(0, _pool.Outstanding);
        Assert.True(detached > 0, "no thread ever was the last owner when it asked for the buffer");
    }

#if !DEBUG
    // Debug builds assert in BufferLease.Dispose on a double dispose; Release ignores it until the shell is rented again.
    [Fact]
    public void Dispose_WhenStaleBeforeTheShellIsRentedAgain_ChangesNothing()
    {
        BufferLease lease = BufferLease.Rent(64);
        lease.Dispose();
        int generation = lease.Generation;

        lease.Dispose();

        Assert.Equal(generation, lease.Generation);
        Assert.Equal(0, _pool.ForeignReturns);
        Assert.Equal(0, _pool.Outstanding);
    }
#endif

    /// <summary>Knows which arrays are out; a return of any other one is counted.</summary>
    private sealed class TrackingPool : IBufferPoolManager
    {
        private readonly ConcurrentDictionary<byte[], bool> _out = new();
        private int _foreignReturns;

        public int Outstanding => _out.Count;

        public int ForeignReturns => Volatile.Read(ref _foreignReturns);

        public byte[] Rent(int minimumLength = 256)
        {
            // Never reused, so that a second return of the same array cannot look like the first return of a new rent.
            byte[] array = new byte[minimumLength];
            _out[array] = true;
            return array;
        }

        public void Return(byte[]? array, bool arrayClear = false)
        {
            if (array is null || !_out.TryRemove(array, out _))
            {
                Interlocked.Increment(ref _foreignReturns);
            }
        }

        public string GenerateReport() => string.Empty;

        public void WriteReportData(Utf8JsonWriter writer) { }
    }
}
