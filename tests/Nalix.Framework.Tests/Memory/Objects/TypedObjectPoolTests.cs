// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;
using Nalix.Framework.Memory.Objects;
using Nalix.Framework.Memory.Pools;
using Nalix.Framework.Tests.TestSupport;

namespace Nalix.Framework.Tests.Memory.Objects;

public sealed class TypedObjectPoolTests
{
    [Fact]
    public void Get_WithTypedOperations_ReturnsExpectedResults()
    {
        ObjectPool pool = new(defaultMaxItemsPerType: 4);
        TypedObjectPool<TestPoolable> typedPool = pool.CreateTypedPool<TestPoolable>();

        int preallocated = typedPool.Prealloc(2);
        TestPoolable item = typedPool.Get();
        item.Value = 77;
        typedPool.Return(item);
        List<TestPoolable> rented = typedPool.GetMultiple(2);
        int returned = typedPool.ReturnMultiple(rented);
        typedPool.SetMaxCapacity(3);
        Dictionary<string, object> info = typedPool.GetInfo();
        int cleared = typedPool.Clear();

        Assert.True(preallocated >= 0);
        Assert.Equal(2, rented.Count);
        Assert.Equal(2, returned);
        Assert.Equal(nameof(TestPoolable), info["TypeName"]);
        Assert.True(cleared >= 0);
    }

    [Fact]
    public void ReturnMultiple_WithManagerAndDuplicateItem_CountsOnlyAcceptedReturns()
    {
        using ObjectPoolManager manager = new(new Nalix.Framework.Options.ObjectPoolOptions
        {
            EnableObjectTrimming = false,
            DefaultPreallocate = 0,
        });
        TypedObjectPool<TestPoolable> adapter = manager.GetTypedPool<TestPoolable>();

        TestPoolable item = adapter.Get();

        int returned = adapter.ReturnMultiple([item, item]);

        Assert.Equal(1, returned);
        Assert.Equal(1L, manager.TotalReturnOperations);
    }

    [Fact]
    public void Return_WhenArgumentsAreNull_ThrowsArgumentNullException()
    {
        ObjectPoolManager manager = new();
        TypedObjectPool<TestPoolable> adapter = manager.GetTypedPool<TestPoolable>();

        _ = Assert.Throws<ArgumentNullException>(() => adapter.Return(null!));
        _ = Assert.Throws<ArgumentNullException>(() => adapter.ReturnMultiple(null!));
    }

    [Fact]
    public void Trim_WhenParentPoolHoldsOtherTypes_TrimsOnlyItsOwnType()
    {
        ObjectPool pool = new(defaultMaxItemsPerType: 10);
        _ = pool.Prealloc<GenericPoolable<int>>(10);
        _ = pool.Prealloc<GenericPoolable<string>>(10);
        TypedObjectPool<GenericPoolable<int>> typedPool = pool.CreateTypedPool<GenericPoolable<int>>();

        int removed = typedPool.Trim(50);

        Assert.Equal(5, removed);
        Assert.Equal(5, pool.AvailableCountByType(typeof(GenericPoolable<int>)));
        Assert.Equal(10, pool.AvailableCountByType(typeof(GenericPoolable<string>)));
    }

    [Fact]
    public void Trim_WithManager_CountsTheRemovedObjectsInTrimCount()
    {
        using ObjectPoolManager manager = new(new Nalix.Framework.Options.ObjectPoolOptions
        {
            EnableObjectTrimming = false,
            DefaultPreallocate = 0,
        });
        TypedObjectPool<TestPoolable> adapter = manager.GetTypedPool<TestPoolable>();
        adapter.SetMaxCapacity(4);
        List<TestPoolable> rented = adapter.GetMultiple(4);
        Assert.Equal(4, adapter.ReturnMultiple(rented));

        int removed = adapter.Trim(50);

        Assert.Equal(2, removed);
        Assert.Equal(2L, (long)manager.GetTypeInfo<TestPoolable>()["TrimCount"]);
    }

    [Fact]
    public void Trim_WhenOwnTypeHasNoPooledObjects_RemovesNothing()
    {
        ObjectPool pool = new(defaultMaxItemsPerType: 10);
        _ = pool.Prealloc<GenericPoolable<string>>(10);
        TypedObjectPool<GenericPoolable<int>> typedPool = pool.CreateTypedPool<GenericPoolable<int>>();

        int removed = typedPool.Trim(50);

        Assert.Equal(0, removed);
        Assert.Equal(10, pool.AvailableCountByType(typeof(GenericPoolable<string>)));
    }
}
