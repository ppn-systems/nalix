// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Framework.Memory.Internal.PoolTypes;
using Nalix.Framework.Tests.TestSupport;

namespace Nalix.Framework.Tests.Memory.Internal.PoolTypes;

[Collection(TestCollections.TypePoolPhase1)]
public sealed class TypePoolTests
{
    [Fact]
    public void TryPushAndTryPop_WhenObjectPushed_ReturnsSameObject()
    {
        TypePool pool = new(maxCapacity: 16);
        TestPoolable obj = new TestPoolable { Value = 42 };

        Assert.True(pool.TryPush(obj));
        Assert.Equal(1, pool.AvailableCount);

        Assert.True(pool.TryPop(out IPoolable? popped));
        Assert.NotNull(popped);
        Assert.Same(obj, popped);
        Assert.Equal(0, pool.AvailableCount);
    }

    [Fact]
    public void TryPop_WhenPoolIsEmpty_ReturnsFalse()
    {
        TypePool pool = new(maxCapacity: 8);

        Assert.False(pool.TryPop(out IPoolable? obj));
        Assert.Null(obj);
        Assert.Equal(0, pool.AvailableCount);
    }

    [Fact]
    public void TryPushAndTryPop_WithMultipleObjects_RoundTrips()
    {
        TypePool pool = new(maxCapacity: 8);
        TestPoolable obj1 = new TestPoolable { Value = 1 };
        TestPoolable obj2 = new TestPoolable { Value = 2 };
        TestPoolable obj3 = new TestPoolable { Value = 3 };

        Assert.True(pool.TryPush(obj1));
        Assert.True(pool.TryPush(obj2));
        Assert.True(pool.TryPush(obj3));
        Assert.Equal(3, pool.AvailableCount);

        Assert.True(pool.TryPop(out IPoolable? p1));
        Assert.True(pool.TryPop(out IPoolable? p2));
        Assert.True(pool.TryPop(out IPoolable? p3));

        Assert.NotNull(p1);
        Assert.NotNull(p2);
        Assert.NotNull(p3);
        Assert.Equal(0, pool.AvailableCount);
    }

    [Fact]
    public void TryPush_WhenAtCapacity_ReturnsFalse()
    {
        TypePool pool = new(maxCapacity: 2);

        Assert.True(pool.TryPush(new TestPoolable()));
        Assert.True(pool.TryPush(new TestPoolable()));
        Assert.False(pool.TryPush(new TestPoolable()));
        Assert.Equal(2, pool.AvailableCount);
    }

    [Fact]
    public void TryPush_WhenOverflowing_DoesNotExceedCapacity()
    {
        TypePool pool = new(maxCapacity: 4);

        for (int i = 0; i < 4; i++)
        {
            Assert.True(pool.TryPush(new TestPoolable { Value = i }));
        }

        for (int i = 0; i < 10; i++)
        {
            Assert.False(pool.TryPush(new TestPoolable()));
        }

        Assert.Equal(4, pool.AvailableCount);
    }

    [Fact]
    public void SetMaxCapacity_WhenCapacityReduced_TrimsAvailableObjects()
    {
        TypePool pool = new(maxCapacity: 8);

        for (int i = 0; i < 8; i++)
        {
            pool.TryPush(new TestPoolable());
        }
        Assert.Equal(8, pool.AvailableCount);

        pool.SetMaxCapacity(4);
        Assert.Equal(4, pool.MaxCapacity);
        Assert.True(pool.AvailableCount <= 4, $"Expected AvailableCount <= 4 after capacity reduction, got {pool.AvailableCount}");
    }

    [Fact]
    public void Clear_WhenObjectsPooled_RemovesAllObjects()
    {
        TypePool pool = new(maxCapacity: 16);

        for (int i = 0; i < 10; i++)
        {
            pool.TryPush(new TestPoolable());
        }

        int removed = pool.Clear();

        Assert.Equal(10, removed);
        Assert.Equal(0, pool.AvailableCount);

        Assert.True(pool.TryPush(new TestPoolable()));
        Assert.Equal(1, pool.AvailableCount);
    }

    [Fact]
    public void Clear_WhenPoolIsEmpty_ReturnsZero()
    {
        TypePool pool = new(maxCapacity: 8);

        int removed = pool.Clear();

        Assert.Equal(0, removed);
        Assert.Equal(0, pool.AvailableCount);
    }

    [Fact]
    public void Trim_WhenPercentageIsZero_RemovesNothing()
    {
        TypePool pool = new(maxCapacity: 8);
        for (int i = 0; i < 6; i++)
        {
            pool.TryPush(new TestPoolable());
        }

        int before = pool.AvailableCount;
        int removed = pool.Trim(percentage: 0);

        Assert.Equal(0, removed);
        Assert.Equal(before, pool.AvailableCount);
    }

    [Fact]
    public void Trim_WhenPercentageIs100_RemovesNothing()
    {
        TypePool pool = new(maxCapacity: 10);

        for (int i = 0; i < 10; i++)
        {
            pool.TryPush(new TestPoolable());
        }

        int removed = pool.Trim(percentage: 100);
        Assert.Equal(0, removed);
        Assert.Equal(10, pool.AvailableCount);
    }

    [Fact]
    public void Trim_WhenPercentageIs50_RemovesHalf()
    {
        TypePool pool = new(maxCapacity: 10);

        for (int i = 0; i < 10; i++)
        {
            pool.TryPush(new TestPoolable());
        }

        int removed = pool.Trim(percentage: 50);
        Assert.Equal(5, removed);
        Assert.Equal(5, pool.AvailableCount);
    }

    [Fact]
    public void Trim_WhenPercentageIsNegative_ClearsAll()
    {
        TypePool pool = new(maxCapacity: 8);

        for (int i = 0; i < 6; i++)
        {
            pool.TryPush(new TestPoolable());
        }

        int removed = pool.Trim(percentage: -1);
        Assert.Equal(6, removed);
        Assert.Equal(0, pool.AvailableCount);
    }

    [Fact]
    public void Trim_WithDecayFactor_RemovesFractionalExcess()
    {
        TypePool pool = new(maxCapacity: 100);

        for (int i = 0; i < 80; i++)
        {
            pool.TryPush(new TestPoolable());
        }

        int removed = pool.Trim(percentage: 50, decayFactor: 0.5);
        Assert.Equal(15, removed);
        Assert.Equal(65, pool.AvailableCount);
    }

    [Fact]
    public void ToArray_WhenObjectsPooled_ReturnsCurrentObjects()
    {
        TypePool pool = new(maxCapacity: 8);

        TestPoolable obj1 = new TestPoolable { Value = 10 };
        TestPoolable obj2 = new TestPoolable { Value = 20 };
        pool.TryPush(obj1);
        pool.TryPush(obj2);

        IPoolable[] arr = pool.ToArray();

        Assert.Equal(2, arr.Length);
        Assert.Contains(arr, o => ReferenceEquals(o, obj1));
        Assert.Contains(arr, o => ReferenceEquals(o, obj2));
    }

    [Fact]
    public void ToArray_WhenPoolIsEmpty_ReturnsEmptyArray()
    {
        TypePool pool = new(maxCapacity: 8);

        IPoolable[] arr = pool.ToArray();

        Assert.Empty(arr);
    }

    [Fact]
    public void TryPushAndTryPop_WhenCalledConcurrently_DoesNotDuplicateObjects()
    {
        const int capacity = 64;
        const int threadCount = 8;
        const int opsPerThread = 1000;

        TypePool pool = new(maxCapacity: capacity);
        ConcurrentBag<TestPoolable> pushed = new ConcurrentBag<TestPoolable>();
        ConcurrentBag<IPoolable> popped = new ConcurrentBag<IPoolable>();

        for (int i = 0; i < capacity / 2; i++)
        {
            TestPoolable obj = new TestPoolable { Value = i };
            pool.TryPush(obj);
            pushed.Add(obj);
        }

        Barrier barrier = new Barrier(threadCount);
        Task[] tasks = new Task[threadCount];

        for (int t = 0; t < threadCount; t++)
        {
            int threadIdx = t;
            tasks[t] = Task.Run(() =>
            {
                barrier.SignalAndWait();
                List<TestPoolable> localPushed = new List<TestPoolable>();
                List<IPoolable> localPopped = new List<IPoolable>();

                for (int i = 0; i < opsPerThread; i++)
                {
                    if (i % 2 == 0)
                    {
                        TestPoolable obj = new TestPoolable { Value = threadIdx * opsPerThread + i };
                        if (pool.TryPush(obj))
                        {
                            localPushed.Add(obj);
                        }
                    }
                    else
                    {
                        if (pool.TryPop(out IPoolable? obj))
                        {
                            localPopped.Add(obj!);
                        }
                    }
                }

                foreach (TestPoolable p in localPushed)
                {
                    pushed.Add(p);
                }

                foreach (IPoolable p in localPopped)
                {
                    popped.Add(p);
                }
            });
        }

        Task.WaitAll(tasks);

        HashSet<TestPoolable> pushedSet = new HashSet<TestPoolable>(pushed);
        foreach (IPoolable obj in popped)
        {
            Assert.True(pushedSet.Contains((TestPoolable)obj), "Popped object was never pushed or was duplicated.");
        }

        HashSet<IPoolable> poppedSet = new HashSet<IPoolable>(ReferenceEqualityComparer.Instance);
        foreach (IPoolable obj in popped)
        {
            Assert.True(poppedSet.Add(obj), "Object was popped more than once (duplication).");
        }
    }

    [Fact]
    public void AvailableCount_WhenPushedAndPoppedConcurrently_NeverGoesNegative()
    {
        const int capacity = 32;
        const int threadCount = 8;
        const int opsPerThread = 2000;

        TypePool pool = new(maxCapacity: capacity);
        Barrier barrier = new Barrier(threadCount);
        Task[] tasks = new Task[threadCount];

        for (int t = 0; t < threadCount; t++)
        {
            tasks[t] = Task.Run(() =>
            {
                barrier.SignalAndWait();

                for (int i = 0; i < opsPerThread; i++)
                {
                    if (i % 2 == 0)
                    {
                        pool.TryPush(new TestPoolable());
                    }
                    else
                    {
                        pool.TryPop(out _);
                    }

                    int count = pool.AvailableCount;
                    Assert.True(count >= 0, $"AvailableCount went negative: {count}");
                }
            });
        }

        Task.WaitAll(tasks);
    }

    [Fact]
    public void TryPush_WhenCalledConcurrently_FillsExactlyToCapacity()
    {
        const int capacity = 16;
        const int threadCount = 8;

        TypePool pool = new(maxCapacity: capacity);
        int successCount = 0;
        Barrier barrier = new Barrier(threadCount);
        Task[] tasks = new Task[threadCount];
        int pushesPerThread = capacity / threadCount;

        for (int t = 0; t < threadCount; t++)
        {
            tasks[t] = Task.Run(() =>
            {
                barrier.SignalAndWait();
                for (int i = 0; i < pushesPerThread; i++)
                {
                    if (pool.TryPush(new TestPoolable()))
                    {
                        Interlocked.Increment(ref successCount);
                    }
                }
            });
        }

        Task.WaitAll(tasks);

        Assert.Equal(capacity, successCount);
        Assert.Equal(capacity, pool.AvailableCount);
    }

    [Fact]
    public void TryPop_WhenDrainedConcurrently_PopsEachObjectOnce()
    {
        const int capacity = 32;
        const int threadCount = 8;

        TypePool pool = new(maxCapacity: capacity);

        for (int i = 0; i < capacity; i++)
        {
            pool.TryPush(new TestPoolable { Value = i });
        }

        int popCount = 0;
        Barrier barrier = new Barrier(threadCount);
        Task[] tasks = new Task[threadCount];

        for (int t = 0; t < threadCount; t++)
        {
            tasks[t] = Task.Run(() =>
            {
                barrier.SignalAndWait();

                while (pool.TryPop(out _))
                {
                    Interlocked.Increment(ref popCount);
                }
            });
        }

        Task.WaitAll(tasks);

        Assert.Equal(capacity, popCount);
        Assert.Equal(0, pool.AvailableCount);
    }

    [Fact]
    public void TryPushAndTryPop_WhenFilledToCapacity_DoesNotLoseObjects()
    {
        const int capacity = 16;
        TypePool pool = new(maxCapacity: capacity);
        List<TestPoolable> objects = new List<TestPoolable>();

        for (int i = 0; i < capacity; i++)
        {
            TestPoolable obj = new TestPoolable { Value = i };
            objects.Add(obj);
            Assert.True(pool.TryPush(obj));
        }

        List<IPoolable> popped = new List<IPoolable>();
        for (int i = 0; i < capacity; i++)
        {
            Assert.True(pool.TryPop(out IPoolable? obj));
            popped.Add(obj!);
        }

        HashSet<TestPoolable> pushedSet = new HashSet<TestPoolable>(objects, ReferenceEqualityComparer.Instance);
        foreach (IPoolable p in popped)
        {
            Assert.True(pushedSet.Remove((TestPoolable)p), "Unexpected or duplicate popped object.");
        }
        Assert.Empty(pushedSet);
    }

    [Fact]
    public void TryPush_WhenPoolIsFull_DoesNotStoreRejectedObject()
    {
        TypePool pool = new(maxCapacity: 2);

        TestPoolable obj1 = new TestPoolable { Value = 1 };
        TestPoolable obj2 = new TestPoolable { Value = 2 };
        TestPoolable obj3 = new TestPoolable { Value = 3 };

        Assert.True(pool.TryPush(obj1));
        Assert.True(pool.TryPush(obj2));
        Assert.False(pool.TryPush(obj3));

        HashSet<IPoolable> popped = new HashSet<IPoolable>(ReferenceEqualityComparer.Instance);
        while (pool.TryPop(out IPoolable? o))
        {
            Assert.True(popped.Add(o!), "Duplication detected.");
        }

        Assert.Equal(2, popped.Count);
        Assert.Contains(obj1, popped);
        Assert.Contains(obj2, popped);
        Assert.DoesNotContain(obj3, popped);
    }

    [Fact]
    public void TryPop_WhenPoolDrained_ReturnsFalse()
    {
        const int capacity = 4;
        TypePool pool = new(maxCapacity: capacity);

        for (int i = 0; i < capacity; i++)
        {
            Assert.True(pool.TryPush(new TestPoolable()));
        }

        for (int i = 0; i < capacity; i++)
        {
            Assert.True(pool.TryPop(out _));
        }

        Assert.False(pool.TryPop(out _));
        Assert.Equal(0, pool.AvailableCount);
    }

    [Fact]
    public void TryPushAndTryPop_WhenRepeated_StaysConsistent()
    {
        TypePool pool = new(maxCapacity: 4);

        for (int cycle = 0; cycle < 100; cycle++)
        {
            TestPoolable obj = new TestPoolable { Value = cycle };
            Assert.True(pool.TryPush(obj));
            Assert.True(pool.TryPop(out IPoolable? popped));
            Assert.Same(obj, popped);
            Assert.Equal(0, pool.AvailableCount);
        }
    }

    /// <summary>
    /// TryPop looks in the calling core's run of slots first and answers an empty pool from its counts; an
    /// object anywhere else in the array must still be found.
    /// </summary>
    [Fact]
    public async Task TryPop_ObjectsPushedOnOtherThreads_AreAllFound()
    {
        TypePool pool = new(256);
        HashSet<IPoolable> pushed = new(ReferenceEqualityComparer.Instance);

        // Pushed from thread-pool threads, so most land outside this core's run of slots.
        for (int i = 0; i < 40; i++)
        {
            TestPoolable obj = new();
            _ = pushed.Add(obj);
            Assert.True(await Task.Run(() => pool.TryPush(obj)));
        }

        HashSet<IPoolable> popped = new(ReferenceEqualityComparer.Instance);
        while (pool.TryPop(out IPoolable? obj))
        {
            Assert.True(popped.Add(obj!));
        }

        Assert.Equal(pushed, popped);
        Assert.Equal(0, pool.AvailableCount);
    }
    /// <summary>
    /// Lowering the capacity moves the pool into a slot array of that size: it keeps as many objects as fit, refuses
    /// pushes beyond the new capacity and still hands out every object it kept.
    /// </summary>
    [Fact]
    public void SetMaxCapacity_WhenLowered_KeepsCapacityObjectsAndBoundsPushes()
    {
        TypePool pool = new(maxCapacity: 64);
        for (int i = 0; i < 40; i++)
        {
            Assert.True(pool.TryPush(new TestPoolable { Value = i }));
        }

        pool.SetMaxCapacity(8);

        Assert.Equal(8, pool.MaxCapacity);
        Assert.Equal(8, pool.AvailableCount);
        Assert.False(pool.TryPush(new TestPoolable()));

        int popped = 0;
        while (pool.TryPop(out IPoolable? obj))
        {
            Assert.NotNull(obj);
            popped++;
        }

        Assert.Equal(8, popped);
        Assert.Equal(0, pool.AvailableCount);

        // The smaller pool fills back up to its new capacity, and no further.
        for (int i = 0; i < 8; i++)
        {
            Assert.True(pool.TryPush(new TestPoolable()));
        }

        Assert.False(pool.TryPush(new TestPoolable()));
    }

    /// <summary>A capacity raised again after it was lowered grows the slot array back.</summary>
    [Fact]
    public void SetMaxCapacity_WhenRaisedAfterLowering_AcceptsTheNewCapacity()
    {
        TypePool pool = new(maxCapacity: 64);
        pool.SetMaxCapacity(4);
        pool.SetMaxCapacity(32);

        for (int i = 0; i < 32; i++)
        {
            Assert.True(pool.TryPush(new TestPoolable()));
        }

        Assert.False(pool.TryPush(new TestPoolable()));
        Assert.Equal(32, pool.AvailableCount);
    }

    /// <summary>A capacity of zero keeps nothing.</summary>
    [Fact]
    public void SetMaxCapacity_WhenZero_RefusesEveryPush()
    {
        TypePool pool = new(maxCapacity: 16);
        Assert.True(pool.TryPush(new TestPoolable()));

        pool.SetMaxCapacity(0);

        Assert.Equal(0, pool.AvailableCount);
        Assert.False(pool.TryPush(new TestPoolable()));
    }

    [Fact]
    public void GrowSlots_ConcurrentTryPopAndIncreaseCapacity_NeverDuplicatesObject()
    {
        for (int round = 0; round < 30; round++)
        {
            const int initialCap = 32;
            TypePool pool = new(maxCapacity: initialCap);
            ConcurrentBag<IPoolable> popped = new ConcurrentBag<IPoolable>();

            for (int i = 0; i < initialCap; i++)
            {
                Assert.True(pool.TryPush(new TestPoolable { Value = i }));
            }

            using ManualResetEventSlim go = new(false);
            Task[] poppers = new Task[4];
            for (int t = 0; t < poppers.Length; t++)
            {
                poppers[t] = Task.Run(() =>
                {
                    go.Wait();
                    while (pool.TryPop(out IPoolable? obj))
                    {
                        if (obj is not null)
                        {
                            popped.Add(obj);
                        }
                    }
                });
            }

            Task grower = Task.Run(() =>
            {
                go.Wait();
                pool.SetMaxCapacity(256);
            });

            go.Set();
            Task.WaitAll([.. poppers, grower]);

            HashSet<IPoolable> distinct = new HashSet<IPoolable>(ReferenceEqualityComparer.Instance);
            foreach (IPoolable obj in popped)
            {
                Assert.True(distinct.Add(obj), $"TypePool.GrowSlots duplicated pooled instance in round {round}.");
            }
        }
    }

    /// <summary>
    /// Behind the run of a processor, in another processor's run, in the last slot: wherever the one pooled object
    /// lies, and wherever the previous one was found, it is found.
    /// </summary>
    [Fact]
    public void TryPop_WithTheObjectInAnySlot_FindsIt()
    {
        TypePool pool = new(maxCapacity: 256);
        System.Reflection.FieldInfo field = typeof(TypePool).GetField("_slots", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        IPoolable?[] slots = (IPoolable?[])field.GetValue(pool)!;
        TestPoolable obj = new();

        for (int target = 0; target < slots.Length; target++)
        {
            Assert.True(pool.TryPush(obj));
            slots[Array.IndexOf(slots, obj)] = null;
            slots[target] = obj;

            Assert.True(pool.TryPop(out IPoolable? popped), $"The object in slot {target} was not found.");
            Assert.Same(obj, popped);
            Assert.Equal(0, pool.AvailableCount);
        }
    }

    /// <summary>Where an object was last found can lie beyond a slot array that has shrunk since.</summary>
    [Fact]
    public void TryPop_WhenTheCapacityShrankSinceAnObjectWasFound_StillFindsObjects()
    {
        TypePool pool = new(maxCapacity: 256);
        System.Reflection.FieldInfo field = typeof(TypePool).GetField("_slots", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        TestPoolable obj = new();

        foreach ((int capacity, int target) in new[] { (256, 200), (32, 31) })
        {
            pool.SetMaxCapacity(capacity);
            Assert.True(pool.TryPush(obj));
            IPoolable?[] slots = (IPoolable?[])field.GetValue(pool)!;
            slots[Array.IndexOf(slots, obj)] = null;
            slots[target] = obj;

            Assert.True(pool.TryPop(out IPoolable? popped));
            Assert.Same(obj, popped);
        }
    }

    /// <summary>
    /// A thread can move to another processor between reading its number and counting, so two processors can write
    /// one slot at once: a count raised without the locked instruction loses some of those. The pool gets a single
    /// slot here, so that every processor writes it.
    /// </summary>
    [Fact]
    public void TryPop_WhenProcessorsShareACountSlot_CountsEveryPopAndPush()
    {
        const int PerThread = 200_000;
        TypePool pool = new(maxCapacity: 256);
        System.Reflection.FieldInfo field = typeof(TypePool).GetField("_counts", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

        // Slot 0 is never used, so two elements are one slot.
        field.SetValue(pool, Array.CreateInstance(field.FieldType.GetElementType()!, 2));
        for (int i = 0; i < 64; i++)
        {
            Assert.True(pool.TryAdd(new TestPoolable()));
        }

        long popped = 0;
        Thread[] workers = new Thread[Math.Max(4, System.Environment.ProcessorCount)];
        for (int t = 0; t < workers.Length; t++)
        {
            workers[t] = new Thread(() =>
            {
                long mine = 0;
                for (int i = 0; i < PerThread; i++)
                {
                    if (pool.TryPop(out IPoolable? obj))
                    {
                        mine++;
                        _ = pool.TryPush(obj!);
                    }
                }

                _ = Interlocked.Add(ref popped, mine);
            });
            workers[t].Start();
        }

        foreach (Thread worker in workers)
        {
            worker.Join();
        }

        TypeCounts counts = pool.ReadCounts().Traffic;
        Assert.Equal(popped, counts.Hits);
        Assert.Equal(popped, counts.Returns);
    }

    /// <summary>"Is it empty" reads what was taken before what was put in, so a pool that holds objects never is.</summary>
    [Fact]
    public void TryPop_WhileThreadsPopAndPush_NeverTakesTheHoldingPoolForEmpty()
    {
        const int Pooled = 256;
        TypePool pool = new(maxCapacity: 1024);
        Func<long> check = typeof(TypePool)
            .GetMethod("HeldForEmptyAndFullChecks", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .CreateDelegate<Func<long>>(pool);
        for (int i = 0; i < Pooled; i++)
        {
            Assert.True(pool.TryAdd(new TestPoolable()));
        }

        int running = Math.Max(4, System.Environment.ProcessorCount);
        Thread[] workers = new Thread[running];
        for (int t = 0; t < workers.Length; t++)
        {
            workers[t] = new Thread(() =>
            {
                for (int i = 0; i < 500_000; i++)
                {
                    if (pool.TryPop(out IPoolable? obj))
                    {
                        _ = pool.TryPush(obj!);
                    }
                }

                _ = Interlocked.Decrement(ref running);
            });
            workers[t].Start();
        }

        long lowest = long.MaxValue;
        while (Volatile.Read(ref running) > 0)
        {
            lowest = Math.Min(lowest, check());
        }

        foreach (Thread worker in workers)
        {
            worker.Join();
        }

        Assert.True(lowest >= Pooled - (2 * workers.Length), $"A pool that held {Pooled} objects read {lowest}.");
    }
}
