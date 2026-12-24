// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using FluentAssertions;
using Nalix.Runtime.Internal.Pooling;
using Xunit;

namespace Nalix.Runtime.Tests.Internal.Pooling;

public sealed class FreeSlotsTests
{
    private sealed class Item
    {
        public int Holders;
    }

    [Fact]
    public void TryPut_WhenSetIsFull_ReturnsFalseAndKeepsWhatItHolds()
    {
        FreeSlots<Item> slots = new();
        HashSet<Item> put = [];
        for (int i = 0; i < FreeSlots<Item>.Capacity; i++)
        {
            Item item = new();
            put.Add(item);
            slots.TryPut(item).Should().BeTrue();
        }

        slots.TryPut(new Item()).Should().BeFalse();

        for (int i = 0; i < FreeSlots<Item>.Capacity; i++)
        {
            put.Remove(slots.Take()!).Should().BeTrue();
        }

        slots.Take().Should().BeNull();
    }

    [Fact]
    public void Take_FromManyThreadsAtOnce_NeverHandsAnObjectOutTwiceAndLosesNone()
    {
        const int Threads = 8;
        TimeSpan duration = TimeSpan.FromSeconds(2);
        FreeSlots<Item> slots = new();
        Item[] items = [new(), new(), new(), new()];
        foreach (Item item in items)
        {
            slots.TryPut(item).Should().BeTrue();
        }

        using Barrier start = new(Threads);
        int twice = 0;
        int refused = 0;
        Thread[] workers = new Thread[Threads];
        for (int i = 0; i < workers.Length; i++)
        {
            workers[i] = new Thread(() =>
            {
                start.SignalAndWait();
                long began = Stopwatch.GetTimestamp();
                while (Volatile.Read(ref twice) == 0 && Stopwatch.GetElapsedTime(began) < duration)
                {
                    Item? item = slots.Take();
                    if (item is null)
                    {
                        continue;
                    }

                    if (Interlocked.Increment(ref item.Holders) != 1)
                    {
                        _ = Interlocked.Increment(ref twice);
                    }

                    _ = Interlocked.Decrement(ref item.Holders);
                    if (!slots.TryPut(item))
                    {
                        _ = Interlocked.Increment(ref refused);
                    }
                }
            })
            { IsBackground = true };
            workers[i].Start();
        }

        foreach (Thread worker in workers)
        {
            worker.Join(TimeSpan.FromSeconds(30)).Should().BeTrue();
        }

        twice.Should().Be(0, "an object belongs to the one thread that took it");
        refused.Should().Be(0, "the set has room for far more than these");
        List<Item> left = [];
        for (Item? item = slots.Take(); item is not null && left.Count <= items.Length; item = slots.Take())
        {
            left.Add(item);
        }

        left.Should().HaveCount(items.Length, "no object got lost").And.OnlyHaveUniqueItems();
    }
}
