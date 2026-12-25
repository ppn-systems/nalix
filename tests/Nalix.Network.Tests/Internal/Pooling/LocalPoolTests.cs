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

        /// <summary>Run by the next reset, once.</summary>
        public Action? DuringReset;

        public void OnRent()
        {
        }

        public void ResetForPool()
        {
            Action? during = this.DuringReset;
            this.DuringReset = null;
            during?.Invoke();

            _ = Interlocked.Increment(ref this.Resets);
            if (Interlocked.Exchange(ref this.Held, 0) == 1)
            {
                _ = Interlocked.Increment(ref this.ReturnResets);
            }
        }
    }

    private sealed class FailingItem : IPoolRentable
    {
        public static int FailOn;
        public static int Created;

        public FailingItem()
        {
            if (++Created == FailOn)
            {
                throw new InvalidOperationException();
            }
        }

        public void OnRent()
        {
        }

        public void ResetForPool()
        {
        }
    }

    private sealed class BlockingItem : IPoolRentable
    {
        public static ManualResetEventSlim? Constructing;
        public static ManualResetEventSlim? Release;

        public BlockingItem()
        {
            ManualResetEventSlim? release = Release;
            if (release is not null)
            {
                Constructing!.Set();
                _ = release.Wait(TimeSpan.FromSeconds(10));
            }
        }

        public void OnRent()
        {
        }

        public void ResetForPool()
        {
        }
    }

    private sealed class BlockingHolder(ObjectPoolManager manager)
    {
        public LocalPool<BlockingItem> Pool = new(manager);
    }

    private sealed class Holder(ObjectPoolManager manager)
    {
        public LocalPool<Item> Pool = new(manager);
    }

    // Fills the pool and marks both of its items.
    private static void Tag(Holder holder, int tag)
    {
        Item one = holder.Pool.Acquire()!;
        Item two = holder.Pool.Acquire()!;
        one.Owner = tag;
        two.Owner = tag;
        holder.Pool.Return(one);
        holder.Pool.Return(two);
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
            Tag(first, tag);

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
                        Item? item = first.Pool.Acquire();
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
                Tag(second, -tag);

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
        Item item = holder.Pool.Acquire()!;
        holder.Pool.Destroy();
        int before = item.Resets;

        holder.Pool.Return(item);

        _ = (item.Resets - before).Should().Be(1);
        _ = manager.TotalReturnOperations.Should().Be(manager.TotalGetOperations, "both slots are back in the shared pool");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Return_WithTwoInFlight_FreesEachSlotInEitherOrder(bool secondFirst)
    {
        using ObjectPoolManager manager = new();
        Holder holder = new(manager);
        Item one = holder.Pool.Acquire()!;
        Item two = holder.Pool.Acquire()!;
        _ = two.Should().NotBeSameAs(one);
        _ = holder.Pool.Acquire().Should().BeNull();

        Item returned = secondFirst ? two : one;
        int resets = returned.Resets;
        holder.Pool.Return(returned);
        _ = (returned.Resets - resets).Should().Be(1, "a usual return resets the item exactly once");
        _ = holder.Pool.Acquire().Should().BeSameAs(returned, "that slot is the free one");
        _ = holder.Pool.Acquire().Should().BeNull();

        holder.Pool.Return(secondFirst ? one : two);
        _ = holder.Pool.Acquire().Should().BeSameAs(secondFirst ? one : two);
        holder.Pool.Return(one);
        holder.Pool.Return(two);
        _ = manager.TotalReturnOperations.Should().Be(0, "both went back to their slots");
    }

    [Fact]
    public void Return_WhenOtherSlotChangesDuringReset_PutsItemBackIntoItsSlot()
    {
        using ObjectPoolManager manager = new();
        Holder holder = new(manager);
        Item item = holder.Pool.Acquire()!;
        item.DuringReset = () => _ = holder.Pool.Acquire();

        holder.Pool.Return(item);

        _ = holder.Pool.Acquire().Should().BeSameAs(item);
        _ = manager.TotalReturnOperations.Should().Be(0);
    }

    [Theory]
    [Trait("Category", "Stress")]
    [InlineData(false)]
    [InlineData(true)]
    public void Acquire_WhenTwoCallersRace_GivesTheLoserTheOtherSlotOrNothing(bool secondSlotTaken)
    {
        const int Rounds = 20_000;
        using ObjectPoolManager manager = new();
        Holder holder = new(manager);
        Item one = holder.Pool.Acquire()!;
        Item two = holder.Pool.Acquire()!;
        holder.Pool.Return(one);
        if (!secondSlotTaken)
        {
            holder.Pool.Return(two);
        }

        Item?[] got = new Item?[2];
        int wrong = 0;
        using Barrier start = new(2);
        using Barrier end = new(2, _ =>
        {
            Item? a = got[0];
            Item? b = got[1];
            bool right = secondSlotTaken
                ? (a ?? b) == one && (a is null || b is null)
                : a is not null && b is not null && a != b;
            wrong += right ? 0 : 1;
            foreach (Item? item in got)
            {
                if (item is not null)
                {
                    holder.Pool.Return(item);
                }
            }
        });

        void Race(int index)
        {
            for (int round = 0; round < Rounds; round++)
            {
                start.SignalAndWait();
                got[index] = holder.Pool.Acquire();
                end.SignalAndWait();
            }
        }

        Thread other = new(() => Race(1)) { IsBackground = true };
        other.Start();
        Race(0);
        other.Join();

        _ = wrong.Should().Be(0);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Return_AfterDestroy_GivesEitherSlotToTheSharedPool(int slot)
    {
        using ObjectPoolManager manager = new();
        Holder holder = new(manager);
        Item[] items = [holder.Pool.Acquire()!, holder.Pool.Acquire()!];
        holder.Pool.Destroy();
        int before = items[slot].Resets;

        holder.Pool.Return(items[slot]);

        _ = (items[slot].Resets - before).Should().Be(1);
        _ = manager.TotalReturnOperations.Should().Be(1);
        _ = holder.Pool.Acquire().Should().BeNull();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void Return_AfterTheNextUseHasBegun_LeavesItsSlotsTaken(int slot)
    {
        using ObjectPoolManager manager = new();
        Holder holder = new(manager);
        Item[] old = [holder.Pool.Acquire()!, holder.Pool.Acquire()!];
        holder.Pool.Destroy();
        holder.Pool.Reuse();
        Item one = holder.Pool.Acquire()!;
        Item two = holder.Pool.Acquire()!;

        holder.Pool.Return(old[slot]);

        _ = manager.TotalReturnOperations.Should().Be(1);
        _ = holder.Pool.Acquire().Should().BeNull("both slots of the new use are still taken");
        _ = old.Should().NotContain(one).And.NotContain(two);
    }

    [Fact]
    public async Task Acquire_WhenConstructorThrows_GivesBackWhatItTookAndFillsLater()
    {
        using ObjectPoolManager manager = new();
        LocalPool<FailingItem> pool = new(manager);

        // The first rent of a type preallocates a batch. Do that now, then empty it, so that filling constructs.
        manager.Return(manager.Get<FailingItem>());
        _ = manager.ClearPool<FailingItem>();
        FailingItem.Created = 0;
        FailingItem.FailOn = 2;
        long gets = manager.TotalGetOperations;
        long returns = manager.TotalReturnOperations;

        Action act = () => pool.Acquire();

        _ = act.Should().Throw<Exception>();
        _ = (manager.TotalGetOperations - gets).Should().Be(1);
        _ = (manager.TotalReturnOperations - returns).Should().Be(1);
        Task<FailingItem?> later = Task.Run(() => pool.Acquire());
        _ = (await later.WaitAsync(TimeSpan.FromSeconds(10))).Should().NotBeNull();
    }

    [Fact]
    public void Return_WhenPoolIsUsedAgainMeanwhile_GivesTheItemToTheSharedPool()
    {
        using ObjectPoolManager manager = new();
        Holder holder = new(manager);
        Item late = holder.Pool.Acquire()!;
        Item? rented = null;
        late.DuringReset = () =>
        {
            holder.Pool.Destroy();
            holder.Pool.Reuse();
            rented = holder.Pool.Acquire();
        };

        holder.Pool.Return(late);
        Item? other = holder.Pool.Acquire();

        _ = other.Should().NotBeNull().And.NotBeSameAs(rented);
        _ = holder.Pool.Acquire().Should().BeNull("the slot rented in the new use is still taken");
        _ = manager.TotalReturnOperations.Should().Be(2, "the idle item and the late one are in the shared pool");
    }

    [Fact]
    public async Task Destroy_WhileThePoolIsBeingFilled_WaitsForTheFill()
    {
        using ObjectPoolManager manager = new();
        BlockingHolder holder = new(manager);

        // The first rent of a type preallocates a batch. Do that now, then empty it, so that filling constructs.
        manager.Return(manager.Get<BlockingItem>());
        _ = manager.ClearPool<BlockingItem>();
        using ManualResetEventSlim constructing = new(false);
        using ManualResetEventSlim release = new(false);
        BlockingItem.Constructing = constructing;
        BlockingItem.Release = release;
        long gets = manager.TotalGetOperations;
        long returns = manager.TotalReturnOperations;

        Task<BlockingItem?> fill = Task.Factory.StartNew(() => holder.Pool.Acquire(), TaskCreationOptions.LongRunning);
        _ = constructing.Wait(TimeSpan.FromSeconds(10)).Should().BeTrue();
        Thread destroyer = new(() => holder.Pool.Destroy()) { IsBackground = true };
        destroyer.Start();

        // Until Destroy has either returned or gone to sleep waiting.
        _ = SpinWait.SpinUntil(
            () => !destroyer.IsAlive || (destroyer.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(10))
            .Should().BeTrue();
        bool waits = destroyer.IsAlive;
        release.Set();
        BlockingItem? item = await fill.WaitAsync(TimeSpan.FromSeconds(10));
        bool ended = destroyer.Join(TimeSpan.FromSeconds(10));
        BlockingItem.Release = null;
        if (item is not null)
        {
            holder.Pool.Return(item);
        }

        _ = waits.Should().BeTrue("Destroy does not end before the fill does");
        _ = ended.Should().BeTrue();
        _ = holder.Pool.Acquire().Should().BeNull();
        _ = (manager.TotalGetOperations - gets).Should().Be(2);
        _ = (manager.TotalReturnOperations - returns).Should().Be(2, "both items are back in the shared pool, once each");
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
                        Item? item = holder.Pool.Acquire();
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
            holder.Pool.Reuse();
            Volatile.Write(ref destroyed, 0);

            _ = start.SignalAndWait(TimeSpan.FromSeconds(30)).Should().BeTrue();
            Thread.SpinWait(round % 512);
            holder.Pool.Destroy();
            Volatile.Write(ref destroyed, 1);
            _ = end.SignalAndWait(TimeSpan.FromSeconds(30)).Should().BeTrue();

            _ = holder.Pool.Acquire().Should().BeNull();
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
