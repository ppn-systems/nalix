// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Linq;
using System.Reflection;
using Nalix.Framework.Memory.Buffers;
using Nalix.Framework.Options;
using Xunit;

namespace Nalix.Framework.Tests.Memory.Buffers;

public sealed class BufferPoolManagerSafetyTests
{
    [Fact]
    public void Return_WhenSameBufferReturnedTwice_DoesNotHandOutDuplicateReference()
    {
        BufferPoolManager manager = new(new BufferOptions());

        byte[] a = manager.Rent(4096);
        manager.Return(a);
        manager.Return(a);

        byte[][] rented = new byte[16][];
        for (int i = 0; i < rented.Length; i++)
        {
            rented[i] = manager.Rent(4096);
        }

        int distinct = rented.Distinct(ReferenceEqualityComparer.Instance).Count();
        Assert.Equal(rented.Length, distinct);
    }

    [Fact]
    public void Rent_WhenLeakDetectionEnabledAndBuffersReturned_BoundsTrackerGrowth()
    {
        BufferOptions options = new() { EnableBufferLeakDetection = true };
        BufferPoolManager manager = new(options);

        for (int i = 0; i < 5000; i++)
        {
            byte[] buf = manager.Rent(256);
            manager.Return(buf);
        }

        FieldInfo field = typeof(BufferPoolManager).GetField(
            "_sentinelTracker", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("_sentinelTracker field not found.");

        object tracker = field.GetValue(manager)
            ?? throw new InvalidOperationException("_sentinelTracker is null.");

        int count = ((System.Collections.ICollection)tracker).Count;

        Assert.True(count <= 1000, $"Tracker retained {count} entries for 5000 fully returned buffers.");
    }
}
