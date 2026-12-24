// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Threading;
using Nalix.Abstractions;
using Nalix.Framework.Memory.Objects;
using Nalix.Framework.Memory.Pools;
using Nalix.Framework.Options;
using Xunit;

namespace Nalix.Framework.Tests.Memory.Objects;

/// <summary>
/// The figures of a pool follow from counts that only rise: they must add up after threads rented, returned and
/// reshaped the pool at once, and a reset must not lose what overlaps it.
/// </summary>
[Collection(TestCollections.TypePoolPhase1)]
public sealed class ObjectPoolManagerConcurrencyTests
{
    private static int Workers => Math.Max(4, System.Environment.ProcessorCount);

    private static ObjectPoolManager CreateManager(int threadCacheDepth = 0)
        => new(new ObjectPoolOptions { EnableObjectTrimming = false, DefaultPreallocate = 0, ThreadCacheDepth = threadCacheDepth });

    [Fact]
    public void Get_WhileThePoolIsReshaped_KeepsTheFiguresRight()
    {
        for (int round = 0; round < 5; round++)
        {
            using ObjectPoolManager manager = CreateManager();
            TypedObjectPool<Marked> typed = manager.GetTypedPool<Marked>();
            long rents = 0, returns = 0;
            int doubleRented = 0;
            List<Marked> held = [];
            using CancellationTokenSource done = new();

            Thread shaper = new(() =>
            {
                int[] capacities = [256, 4, 0, 64, 1024, 1, 512];
                for (int i = 0; !done.IsCancellationRequested; i++)
                {
                    _ = manager.SetMaxCapacity<Marked>(capacities[i % capacities.Length]);
                    _ = manager.Prealloc<Marked>(8);
                    _ = typed.Trim(10);
                    if (i % 5 == 0)
                    {
                        _ = manager.ClearPool<Marked>();
                    }
                }
            });
            shaper.Start();

            Run(Workers, worker =>
            {
                Marked[] mine = new Marked[24];
                for (int i = 0; i < 10_000; i++)
                {
                    int slot = i % mine.Length;
                    if (mine[slot] is Marked old)
                    {
                        Volatile.Write(ref old.Renters, 0);
                        manager.Return(old);
                        _ = Interlocked.Increment(ref returns);
                    }

                    mine[slot] = manager.Get<Marked>();
                    _ = Interlocked.Increment(ref rents);
                    if (Interlocked.Exchange(ref mine[slot].Renters, 1) != 0)
                    {
                        _ = Interlocked.Increment(ref doubleRented);
                    }
                }

                lock (held)
                {
                    held.AddRange(mine);
                }
            });
            done.Cancel();
            shaper.Join();

            Assert.Equal(0, doubleRented);
            Assert.Equal(rents, manager.TotalCacheHits + manager.TotalCacheMisses);
            Assert.Equal(returns, manager.TotalReturnOperations);
            Dictionary<string, object> info = manager.GetTypeInfo<Marked>();
            Assert.Equal((long)held.Count, (long)info["Outstanding"]);

            int available = (int)info["AvailableCount"];
            long misses = manager.TotalCacheMisses;
            int drained = 0;
            while (true)
            {
                _ = manager.Get<Marked>();
                if (manager.TotalCacheMisses != misses)
                {
                    break;
                }

                drained++;
            }

            Assert.Equal(available, drained);
        }
    }

    [Fact]
    public void ResetStatistics_WhileThreadsRentAndReturn_KeepsWhatIsCheckedOut()
    {
        const int PerThread = 16;
        using ObjectPoolManager manager = CreateManager();
        ObjectPool pool = new(1024);
        using CancellationTokenSource done = new();

        Thread resetter = new(() =>
        {
            while (!done.IsCancellationRequested)
            {
                manager.ResetMetrics();
                manager.ResetStatistics();
                pool.ResetStatistics();
            }
        });
        resetter.Start();

        Run(Workers, worker =>
        {
            Marked[] fromManager = new Marked[PerThread];
            Marked[] fromPool = new Marked[PerThread];
            for (int i = 0; i < 30_000; i++)
            {
                int slot = i % PerThread;
                if (fromManager[slot] is not null)
                {
                    manager.Return(fromManager[slot]);
                    pool.Return(fromPool[slot]);
                }

                fromManager[slot] = manager.Get<Marked>();
                fromPool[slot] = pool.Get<Marked>();
            }
        });
        done.Cancel();
        resetter.Join();

        long held = (long)Workers * PerThread;
        Assert.Equal(held, (long)manager.GetTypeInfo<Marked>()["Outstanding"]);
        Assert.Equal(held, (long)pool.GetStatistics()["ActiveRentals"]);
    }

    [Fact]
    public void Get_OnEveryProcessorAtOnce_NeverHandsAnObjectToTwoRenters()
    {
        using ObjectPoolManager manager = CreateManager();

        // Four slots: every processor takes from the same ones.
        _ = manager.SetMaxCapacity<Marked>(4);
        _ = manager.Prealloc<Marked>(4);
        int doubleRented = 0;

        Run(Workers, worker =>
        {
            for (int i = 0; i < 50_000; i++)
            {
                Marked rented = manager.Get<Marked>();
                if (Interlocked.Exchange(ref rented.Renters, 1) != 0)
                {
                    _ = Interlocked.Increment(ref doubleRented);
                }

                Volatile.Write(ref rented.Renters, 0);
                manager.Return(rented);
            }
        });

        Assert.Equal(0, doubleRented);
    }

    /// <summary>
    /// Read while threads rent and return, what is out may read low but not high by more than the operations in
    /// flight, and what is available stays at what the pool holds: neither millions above it nor near empty.
    /// </summary>
    [Fact]
    public void GetTypeInfo_WhileThreadsRentAndReturn_NeverReadsOutHighOrThePoolEmpty()
    {
        using ObjectPoolManager manager = CreateManager();
        const int Pooled = 256;
        _ = manager.Prealloc<Marked>(Pooled);
        long highestOut = 0;
        int lowestAvailable = int.MaxValue;
        int highestAvailable = 0;
        using CancellationTokenSource done = new();

        Thread reader = new(() =>
        {
            while (!done.IsCancellationRequested)
            {
                Dictionary<string, object> info = manager.GetTypeInfo<Marked>();
                highestOut = Math.Max(highestOut, (long)info["Outstanding"]);
                lowestAvailable = Math.Min(lowestAvailable, (int)info["AvailableCount"]);
                highestAvailable = Math.Max(highestAvailable, (int)info["AvailableCount"]);
            }
        });
        reader.Start();

        // More threads than processors, so that the reader is also held up in the middle of a read.
        int threads = 2 * Workers;
        Run(threads, worker =>
        {
            for (int i = 0; i < 500_000; i++)
            {
                manager.Return(manager.Get<Marked>());
            }
        });
        done.Cancel();
        reader.Join();

        Assert.InRange(highestOut, 0, 2L * threads);
        Assert.InRange(lowestAvailable, Pooled - (2 * threads), Pooled);
        Assert.InRange(highestAvailable, 0, Pooled + (2 * threads));
    }

    /// <summary>A trim acts on what is in the pool: under load it must not take a pool below its target for one above.</summary>
    [Fact]
    public void Trim_WhileThreadsRentAndReturn_RemovesNothingBelowTheTarget()
    {
        const int Pooled = 1024;
        using ObjectPoolManager manager = CreateManager();
        _ = manager.SetMaxCapacity<Marked>(4 * Pooled);
        _ = manager.Prealloc<Marked>(Pooled);
        TypedObjectPool<Marked> typed = manager.GetTypedPool<Marked>();
        int removed = 0;
        using CancellationTokenSource done = new();

        // Half of the capacity is the target, twice what the pool can hold here.
        Thread trimmer = new(() =>
        {
            while (!done.IsCancellationRequested)
            {
                removed += typed.Trim(50);
            }
        });
        trimmer.Start();

        Run(2 * Workers, worker =>
        {
            for (int i = 0; i < 500_000; i++)
            {
                manager.Return(manager.Get<Marked>());
            }
        });
        done.Cancel();
        trimmer.Join();

        Assert.Equal(0, removed);
    }

    /// <summary>The first misses are looked at one by one, sixteen for each processor, so their burst is seen whole.</summary>
    [Fact]
    public void Get_ForABurstOfFirstMisses_SamplesThePeakAtEveryOne()
    {
        using ObjectPoolManager manager = CreateManager();
        int burst = System.Environment.ProcessorCount > 1 ? 30 : 16;
        Marked[] rented = new Marked[burst];
        for (int i = 0; i < burst; i++)
        {
            rented[i] = manager.Get<Marked>();
        }

        foreach (Marked obj in rented)
        {
            manager.Return(obj);
        }

        Assert.Equal((long)burst, (long)manager.GetTypeInfo<Marked>()["PeakOutstanding"]);
    }

    [Fact]
    public void ResetMetrics_AfterManyMisses_SamplesThePeakAtTheFirstMissesAgain()
    {
        using ObjectPoolManager manager = CreateManager();
        RentAndReturn(100);

        manager.ResetMetrics();
        _ = manager.ClearAllPools();
        RentAndReturn(10);

        Assert.Equal(10L, (long)manager.GetTypeInfo<Marked>()["PeakOutstanding"]);

        void RentAndReturn(int count)
        {
            Marked[] rented = new Marked[count];
            for (int i = 0; i < count; i++)
            {
                rented[i] = manager.Get<Marked>();
            }

            foreach (Marked obj in rented)
            {
                manager.Return(obj);
            }
        }
    }

    [Fact]
    public void GetTypeInfo_WithAThreadCache_ReportsTheSameTrafficAsWithout()
    {
        Assert.Equal(Traffic(threadCacheDepth: 0), Traffic(threadCacheDepth: 1));

        static (long, long, long, long, long, double, long, long) Traffic(int threadCacheDepth)
        {
            (long, long, long, long, long, double, long, long) figures = default;

            // Its own thread: the thread-local slot starts empty.
            Run(1, worker =>
            {
                using ObjectPoolManager manager = CreateManager(threadCacheDepth);
                _ = manager.SetMaxCapacity<Marked>(2);
                Marked[] rented = [manager.Get<Marked>(), manager.Get<Marked>(), manager.Get<Marked>(), manager.Get<Marked>()];
                foreach (Marked obj in rented)
                {
                    manager.Return(obj);
                }

                _ = manager.Get<Marked>();
                _ = manager.Get<Marked>();

                Dictionary<string, object> info = manager.GetTypeInfo<Marked>();
                figures = (
                    (long)info["TotalGets"],
                    (long)info["TotalReturns"],
                    (long)info["CacheMisses"],
                    (long)info["TotalCreated"],
                    (long)info["Outstanding"],
                    (double)info["CacheHitRate"],
                    manager.TotalCacheHits,
                    manager.TotalReturnOperations);
            });

            return figures;
        }
    }

    private static void Run(int threads, Action<int> body)
    {
        Thread[] workers = new Thread[threads];
        using Barrier start = new(threads);
        for (int i = 0; i < threads; i++)
        {
            int index = i;
            workers[i] = new Thread(() =>
            {
                start.SignalAndWait();
                body(index);
            });
            workers[i].Start();
        }

        foreach (Thread worker in workers)
        {
            worker.Join();
        }
    }

    private sealed class Marked : IPoolable
    {
        public int Renters;

        public void ResetForPool()
        {
        }
    }
}
