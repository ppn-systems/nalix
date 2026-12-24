// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions;
using Nalix.Framework.Memory.Objects;
using Nalix.Network.Internal.Pooling;
using Xunit;

namespace Nalix.Network.Tests.Internal.Pooling;

public sealed class LocalPoolTests
{
    private sealed class Item : IPoolRentable
    {
        public int Owner;

        /// <summary>1 while a caller holds the instance.</summary>
        public int Held;

        /// <summary>Resets of an instance a caller held, and all resets.</summary>
        public int ReturnResets;

        public int Resets;

        public void OnRent()
        {
        }

        public void ResetForPool()
        {
            _ = Interlocked.Increment(ref this.Resets);
            if (Interlocked.Exchange(ref this.Held, 0) == 1)
            {
                _ = Interlocked.Increment(ref this.ReturnResets);
            }
        }
    }

    private sealed class Holder(ObjectPoolManager manager)
    {
        public LocalPool<Item> Pool = new(manager);
    }

    [Fact]
    [Trait("Category", "Stress")]
    public void Acquire_WhenRacingWithDestroyAndSlotArrayReuse_NeverReturnsAnotherPoolsItem()
    {
        ObjectPoolManager manager = ObjectPoolManager.Shared;
        Stopwatch clock = Stopwatch.StartNew();
        int foreign = 0;
        int iterations = 0;
        int acquirers = Math.Max(4, System.Environment.ProcessorCount * 2);

        while (clock.Elapsed < TimeSpan.FromSeconds(5) && Volatile.Read(ref foreign) == 0)
        {
            int tag = ++iterations;
            Holder first = new(manager);
            Holder second = new(manager);

            // Warm up so the slot array exists and both slots are idle.
            Item warm = first.Pool.Acquire(tag, static (item, owner) => item.Owner = owner)!;
            first.Pool.Return(warm);

            using ManualResetEventSlim go = new(false);
            int destroyed = 0;

            Task[] tasks = new Task[acquirers + 1];
            for (int t = 0; t < acquirers; t++)
            {
                tasks[t] = Task.Factory.StartNew(() =>
                {
                    go.Wait();
                    while (Volatile.Read(ref destroyed) == 0)
                    {
                        Item? item = first.Pool.Acquire(tag, static (i, owner) => i.Owner = owner);
                        if (item is null)
                        {
                            continue;
                        }

                        if (item.Owner != tag)
                        {
                            _ = Interlocked.Increment(ref foreign);
                        }

                        first.Pool.Return(item);
                    }
                }, TaskCreationOptions.LongRunning);
            }

            tasks[acquirers] = Task.Factory.StartNew(() =>
            {
                go.Wait();
                Thread.SpinWait(200);
                first.Pool.Destroy();

                // Another connection's pool re-rents the slot array that Destroy just gave back.
                Item? other = second.Pool.Acquire(-tag, static (item, owner) => item.Owner = owner);
                if (other is not null)
                {
                    second.Pool.Return(other);
                }

                Volatile.Write(ref destroyed, 1);
            }, TaskCreationOptions.LongRunning);

            go.Set();
            Task.WaitAll(tasks);
            second.Pool.Destroy();
        }

        foreign.Should().Be(0, "an acquirer that won the slot must never observe an item owned by another connection's pool");
    }

    [Fact]
    public void Return_AfterDestroy_ResetsTheItemOnce()
    {
        using ObjectPoolManager manager = new();
        Holder holder = new(manager);
        Item item = holder.Pool.Acquire(0, static (_, _) => { })!;
        holder.Pool.Destroy();
        int before = item.Resets;

        holder.Pool.Return(item);

        _ = (item.Resets - before).Should().Be(1);
        _ = manager.TotalReturnOperations.Should().Be(manager.TotalGetOperations, "both slots are back in the shared pool");
    }

    [Fact]
    public async Task Acquire_WhenInitializeThrows_GivesBackWhatItTookAndFillsLater()
    {
        using ObjectPoolManager manager = new();
        Holder holder = new(manager);

        Action act = () => holder.Pool.Acquire(0, static (_, _) => throw new InvalidOperationException());

        _ = act.Should().Throw<InvalidOperationException>();
        _ = manager.TotalReturnOperations.Should().Be(manager.TotalGetOperations);
        Task<Item?> later = Task.Run(() => holder.Pool.Acquire(0, static (_, _) => { }));
        _ = (await later.WaitAsync(TimeSpan.FromSeconds(10))).Should().NotBeNull();
    }

    [Fact]
    [Trait("Category", "Stress")]
    public void AcquireAndReturn_WhenRacingWithDestroy_NeverSharesLosesOrResetsTwice()
    {
        const int Rounds = 10_000;
        const int Threads = 8;
        using ObjectPoolManager manager = new();
        Holder holder = new(manager);
        int destroyed = 0;
        int sharedByTwo = 0;
        int afterDestroy = 0;
        int wrongResets = 0;
        using Barrier start = new(Threads + 1);
        using Barrier end = new(Threads + 1);

        Thread[] workers = new Thread[Threads];
        for (int t = 0; t < Threads; t++)
        {
            workers[t] = new Thread(() =>
            {
                for (int round = 0; round < Rounds; round++)
                {
                    start.SignalAndWait();
                    for (int i = 0; i < 4; i++)
                    {
                        bool gone = Volatile.Read(ref destroyed) != 0;
                        Item? item = holder.Pool.Acquire(0, static (_, _) => { });
                        if (item is null)
                        {
                            continue;
                        }

                        if (gone)
                        {
                            _ = Interlocked.Increment(ref afterDestroy);
                        }

                        if (Interlocked.Exchange(ref item.Held, 1) != 0)
                        {
                            _ = Interlocked.Increment(ref sharedByTwo);
                        }

                        int before = Volatile.Read(ref item.ReturnResets);
                        holder.Pool.Return(item);

                        // Another round trip of the same instance can only add to the count.
                        if (Volatile.Read(ref item.ReturnResets) <= before)
                        {
                            _ = Interlocked.Increment(ref wrongResets);
                        }
                    }

                    end.SignalAndWait();
                }
            })
            { IsBackground = true };
            workers[t].Start();
        }

        for (int round = 0; round < Rounds; round++)
        {
            holder.Pool = new LocalPool<Item>(manager);
            Volatile.Write(ref destroyed, 0);

            _ = start.SignalAndWait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            Thread.SpinWait(round % 512);
            holder.Pool.Destroy();
            Volatile.Write(ref destroyed, 1);
            _ = end.SignalAndWait(TimeSpan.FromSeconds(30)).Should().BeTrue();

            _ = holder.Pool.Acquire(0, static (_, _) => { }).Should().BeNull();
        }

        foreach (Thread worker in workers)
        {
            worker.Join();
        }

        _ = sharedByTwo.Should().Be(0, "no instance is held by two callers");
        _ = afterDestroy.Should().Be(0, "a destroyed pool hands out nothing");
        _ = wrongResets.Should().Be(0, "every return resets the instance");
        _ = manager.TotalReturnOperations.Should().Be(manager.TotalGetOperations, "no instance is lost");
    }
}
