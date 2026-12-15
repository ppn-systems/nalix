// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions;
using Nalix.Framework.Memory.Pools;
using Xunit;

namespace Nalix.Framework.Tests.Memory.Pools;

public sealed class ObjectPoolCapacityTests
{
    private sealed class PlainPoolable : IPoolable
    {
        public int Payload;

        public void ResetForPool() => this.Payload = 0;
    }

    [Fact]
    public void SetMaxCapacity_WhenIncreasedAfterTypePoolCreated_RetainsReturnedObjects()
    {
        ObjectPool pool = new(2);

        _ = pool.Get<PlainPoolable>();

        Assert.True(pool.SetMaxCapacity<PlainPoolable>(8));

        PlainPoolable[] objs = new PlainPoolable[8];
        for (int i = 0; i < objs.Length; i++)
        {
            objs[i] = pool.Get<PlainPoolable>();
        }

        foreach (PlainPoolable o in objs)
        {
            pool.Return(o);
        }

        Assert.Equal(0, pool.TotalDroppedCount);
    }
}
