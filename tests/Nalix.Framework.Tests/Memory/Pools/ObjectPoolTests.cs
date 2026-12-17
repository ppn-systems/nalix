// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;
using Nalix.Framework.Memory.Pools;
using Nalix.Framework.Tests.TestSupport;

namespace Nalix.Framework.Tests.Memory.Pools;

[Collection(TestCollections.TypePoolPhase1)]
public sealed class ObjectPoolTests
{
    [Fact]
    public void Get_AfterRoundTrip_ResetsReturnedInstance()
    {
        ObjectPool pool = new(defaultMaxItemsPerType: 8);

        TestPoolable instance = pool.Get<TestPoolable>();
        instance.Value = 42;
        pool.Return(instance);
        TestPoolable reused = pool.Get<TestPoolable>();
        Dictionary<string, object> stats = pool.GetStatistics();

        Assert.Equal(0, reused.Value);
        Assert.True(pool.TotalCreatedCount >= 1);
        Assert.True(pool.TotalRentedCount >= 2);
        Assert.True(pool.TotalReturnedCount >= 1);
        Assert.True(pool.TotalAvailableCount >= 0);
        Assert.True(pool.TypeCount >= 1);
        Assert.True(pool.UptimeMs >= 0);
        Assert.Equal(pool.TypeCount, ((IReadOnlyCollection<Dictionary<string, object>>)pool.GetAllTypeInfo()).Count);
        Assert.Equal(pool.TotalCreatedCount, stats["TotalCreatedCount"]);
        Assert.NotNull(ObjectPool.Default);
    }

    [Fact]
    public void GetAndReturn_FromManyThreads_CountsEveryRentAndReturn()
    {
        ObjectPool pool = new(defaultMaxItemsPerType: 64);
        const int Threads = 8, PerThread = 5_000;

        _ = System.Threading.Tasks.Parallel.For(0, Threads, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Threads }, _ =>
        {
            for (int i = 0; i < PerThread; i++)
            {
                pool.Return(pool.Get<TestPoolable>());
            }
        });

        Assert.Equal(Threads * PerThread, pool.TotalRentedCount);
        Assert.Equal(Threads * PerThread, pool.TotalReturnedCount);

        pool.ResetStatistics();
        Assert.Equal(0, pool.TotalRentedCount);
        Assert.Equal(0, pool.TotalReturnedCount);
    }

    [Fact]
    public void Return_WhenInstanceReturnedTwice_RejectsSecondReturn()
    {
        ObjectPool pool = new(defaultMaxItemsPerType: 8);

        TestPoolable instance = pool.Get<TestPoolable>();
        pool.Return(instance);
        pool.Return(instance);

        TestPoolable first = pool.Get<TestPoolable>();
        TestPoolable second = pool.Get<TestPoolable>();

        Assert.Same(instance, first);
        Assert.NotSame(first, second);
        Assert.Equal(1, pool.TotalRejectedReturnCount);
    }

    [Fact]
    public void SetMaxCapacity_WithBatchOperations_ReturnsExpectedResults()
    {
        ObjectPool pool = new(defaultMaxItemsPerType: 4);

        bool negativeCapacity = pool.SetMaxCapacity<TestPoolable>(-1);
        bool configuredCapacity = pool.SetMaxCapacity<TestPoolable>(2);
        int preallocated = pool.Prealloc<TestPoolable>(3);
        List<TestPoolable> rented = pool.GetMultiple<TestPoolable>(2);
        int returned = pool.ReturnMultiple(rented);
        int trimmed = pool.Trim(0);
        Dictionary<string, object> typeInfo = pool.GetTypeInfo<TestPoolable>();
        int clearedType = pool.ClearType<TestPoolable>();
        int clearedAll = pool.Clear();
        pool.ResetStatistics();

        Assert.False(negativeCapacity);
        Assert.True(configuredCapacity);
        Assert.True(preallocated >= 0);
        Assert.Equal(2, rented.Count);
        Assert.Equal(2, returned);
        Assert.True(trimmed >= 0);
        Assert.Equal(nameof(TestPoolable), typeInfo["TypeName"]);
        Assert.True(clearedType >= 0);
        Assert.True(clearedAll >= 0);
        Assert.Equal(0L, pool.TotalCreatedCount);
        Assert.Equal(0L, pool.TotalRentedCount);
        Assert.Equal(0L, pool.TotalReturnedCount);
    }

    [Fact]
    public void Get_WhenSecondPoolCreated_DoesNotReuseOtherPoolsInstance()
    {
        ObjectPool sourcePool = new(defaultMaxItemsPerType: 4);
        TestPoolable source = sourcePool.Get<TestPoolable>();
        source.Value = 123;
        sourcePool.Return(source);

        ObjectPool targetPool = new(defaultMaxItemsPerType: 4);
        TestPoolable target = targetPool.Get<TestPoolable>();

        Assert.NotSame(source, target);
        Assert.Equal(1, targetPool.TotalCreatedCount);
    }

    [Fact]
    public void GetMultiple_WhenCountIsInvalid_ThrowsArgumentException()
    {
        ObjectPool pool = new();

        static void Act(ObjectPool objectPool) => _ = objectPool.GetMultiple<TestPoolable>(0);

        ArgumentException exception = Assert.Throws<ArgumentException>(() => Act(pool));

        Assert.Equal("count", exception.ParamName);
    }

    [Fact]
    public void Return_ThenGet_ResetsInstanceAndCountsOperations()
    {
        ObjectPool pool = new(defaultMaxItemsPerType: 8);

        TestPoolable first = pool.Get<TestPoolable>();
        first.Value = 77;
        pool.Return(first);

        TestPoolable second = pool.Get<TestPoolable>();

        Assert.Equal(0, second.Value);
        Assert.True(pool.TotalCreatedCount >= 1);
        Assert.True(pool.TotalRentedCount >= 2);
        Assert.True(pool.TotalReturnedCount >= 1);
    }

    [Fact]
    public void Prealloc_WhenCalled_FillsPoolWithRequestedCount()
    {
        ObjectPool pool = new(defaultMaxItemsPerType: 16);

        int preallocated = pool.Prealloc<TestPoolable>(8);

        Assert.Equal(8, preallocated);
        Assert.Equal(8, pool.TotalAvailableCount);

        for (int i = 0; i < 8; i++)
        {
            TestPoolable obj = pool.Get<TestPoolable>();
            Assert.Equal(0, obj.Value);
        }
    }

    [Fact]
    public void Clear_AfterPrealloc_RemovesAllObjects()
    {
        ObjectPool pool = new(defaultMaxItemsPerType: 16);

        pool.Prealloc<TestPoolable>(8);
        Assert.Equal(8, pool.TotalAvailableCount);

        int cleared = pool.Clear();
        Assert.Equal(8, cleared);
        Assert.Equal(0, pool.TotalAvailableCount);
    }

    [Fact]
    public void GetStatistics_AfterPreallocAndRoundTrip_ReportsZeroActiveRentals()
    {
        ObjectPool pool = new(defaultMaxItemsPerType: 16);
        _ = pool.Prealloc<TestPoolable>(4);

        Assert.Equal(0L, pool.GetStatistics()["ActiveRentals"]);

        TestPoolable instance = pool.Get<TestPoolable>();
        Assert.Equal(1L, pool.GetStatistics()["ActiveRentals"]);

        pool.Return(instance);
        Assert.Equal(0L, pool.GetStatistics()["ActiveRentals"]);
    }

    [Fact]
    public void ResetStatistics_WhileObjectsAreRented_KeepsActiveRentals()
    {
        ObjectPool pool = new(defaultMaxItemsPerType: 16);
        List<TestPoolable> rented = pool.GetMultiple<TestPoolable>(3);

        pool.ResetStatistics();
        Assert.Equal(0L, pool.TotalRentedCount);
        Assert.Equal(0L, pool.TotalReturnedCount);
        Assert.Equal(3L, pool.GetStatistics()["ActiveRentals"]);

        pool.Return(rented[0]);
        Assert.Equal(2L, pool.GetStatistics()["ActiveRentals"]);

        pool.Return(rented[1]);
        pool.Return(rented[2]);
        Assert.Equal(0L, pool.GetStatistics()["ActiveRentals"]);
    }

    [Fact]
    public void Return_WhenPoolIsFull_CountsReturnAndDrop()
    {
        ObjectPool pool = new(defaultMaxItemsPerType: 1);
        TestPoolable first = pool.Get<TestPoolable>();
        TestPoolable second = pool.Get<TestPoolable>();

        pool.Return(first);
        pool.Return(second);

        Assert.Equal(1L, pool.TotalDroppedCount);
        Assert.Equal(2L, pool.TotalReturnedCount);
        Assert.Equal(0L, pool.GetStatistics()["ActiveRentals"]);
    }

    [Fact]
    public void ReturnMultiple_WhenPoolIsFull_CountsDroppedObjects()
    {
        ObjectPool pool = new(defaultMaxItemsPerType: 1);
        List<TestPoolable> rented = pool.GetMultiple<TestPoolable>(3);

        int kept = pool.ReturnMultiple(rented);

        Assert.Equal(1, kept);
        Assert.Equal(2L, pool.TotalDroppedCount);
        Assert.Equal(0L, pool.GetStatistics()["ActiveRentals"]);
    }

    [Fact]
    public void ClearType_WithThreadCache_DoesNotHandOutCachedInstance()
    {
        ObjectPool pool = new(defaultMaxItemsPerType: 8, threadCacheDepth: 1);
        _ = PoolThreadLocalCacheProbe.Pop<TestPoolable>();

        TestPoolable first = pool.Get<TestPoolable>();
        TestPoolable second = pool.Get<TestPoolable>();
        pool.Return(first);  // the central pool is empty, so this one goes there
        pool.Return(second); // this one lands in the calling thread's cache slot

        _ = pool.ClearType<TestPoolable>();
        (TestPoolable obj, bool isCacheHit) = pool.GetWithInfo<TestPoolable>();

        Assert.False(isCacheHit);
        Assert.NotSame(first, obj);
        Assert.NotSame(second, obj);
    }

    [Fact]
    public void Clear_WithThreadCache_DoesNotHandOutCachedInstance()
    {
        ObjectPool pool = new(defaultMaxItemsPerType: 8, threadCacheDepth: 1);
        _ = PoolThreadLocalCacheProbe.Pop<TestPoolable>();

        TestPoolable first = pool.Get<TestPoolable>();
        TestPoolable second = pool.Get<TestPoolable>();
        pool.Return(first);
        pool.Return(second);

        _ = pool.Clear();
        (TestPoolable obj, bool isCacheHit) = pool.GetWithInfo<TestPoolable>();

        Assert.False(isCacheHit);
        Assert.NotSame(second, obj);
    }

    [Fact]
    public void Get_WithThreadCache_ReusesCachedInstance()
    {
        ObjectPool pool = new(defaultMaxItemsPerType: 8, threadCacheDepth: 1);
        _ = PoolThreadLocalCacheProbe.Pop<TestPoolable>();

        TestPoolable first = pool.Get<TestPoolable>();
        TestPoolable second = pool.Get<TestPoolable>();
        pool.Return(first);
        pool.Return(second);

        (TestPoolable obj, bool isCacheHit) = pool.GetWithInfo<TestPoolable>();

        Assert.True(isCacheHit);
        Assert.Same(second, obj);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void SetMaxCapacity_WhenLoweredToZero_DropsThePooledObject(int initialCapacity)
    {
        ObjectPool pool = new(defaultMaxItemsPerType: initialCapacity);
        CapacityZeroPoolable pooled = pool.Get<CapacityZeroPoolable>();
        pool.Return(pooled);
        Assert.Equal(1, (int)pool.GetTypeInfo<CapacityZeroPoolable>()["AvailableCount"]);

        _ = pool.SetMaxCapacity<CapacityZeroPoolable>(0);

        Assert.Equal(0, (int)pool.GetTypeInfo<CapacityZeroPoolable>()["AvailableCount"]);
        Assert.NotSame(pooled, pool.Get<CapacityZeroPoolable>());
    }

    [Fact]
    public void Return_WhenCapacityIsZeroWithThreadCache_DoesNotKeepTheObject()
    {
        ObjectPool pool = new(defaultMaxItemsPerType: 8, threadCacheDepth: 1);
        _ = PoolThreadLocalCacheProbe.Pop<ThreadCacheCapacityZeroPoolable>();
        _ = pool.SetMaxCapacity<ThreadCacheCapacityZeroPoolable>(0);

        ThreadCacheCapacityZeroPoolable returned = pool.Get<ThreadCacheCapacityZeroPoolable>();
        pool.Return(returned);
        (ThreadCacheCapacityZeroPoolable obj, bool isCacheHit) = pool.GetWithInfo<ThreadCacheCapacityZeroPoolable>();

        Assert.False(isCacheHit);
        Assert.NotSame(returned, obj);
        Assert.Equal(1L, pool.TotalDroppedCount);
    }

    [Fact]
    public void SetMaxCapacity_WhenLoweredToZeroWithThreadCache_DropsTheThreadCachedObject()
    {
        ObjectPool pool = new(defaultMaxItemsPerType: 8, threadCacheDepth: 1);
        _ = PoolThreadLocalCacheProbe.Pop<ThreadCacheCapacityZeroPoolable>();

        ThreadCacheCapacityZeroPoolable first = pool.Get<ThreadCacheCapacityZeroPoolable>();
        ThreadCacheCapacityZeroPoolable second = pool.Get<ThreadCacheCapacityZeroPoolable>();
        pool.Return(first);  // the central pool is empty, so this one goes there
        pool.Return(second); // this one lands in the calling thread's cache slot

        _ = pool.SetMaxCapacity<ThreadCacheCapacityZeroPoolable>(0);
        (ThreadCacheCapacityZeroPoolable obj, bool isCacheHit) = pool.GetWithInfo<ThreadCacheCapacityZeroPoolable>();

        Assert.False(isCacheHit);
        Assert.NotSame(first, obj);
        Assert.NotSame(second, obj);
    }

    private sealed class ThreadCacheCapacityZeroPoolable : Nalix.Abstractions.IPoolable
    {
        public void ResetForPool()
        {
        }
    }

    private sealed class CapacityZeroPoolable : Nalix.Abstractions.IPoolable
    {
        public void ResetForPool()
        {
        }
    }
}
