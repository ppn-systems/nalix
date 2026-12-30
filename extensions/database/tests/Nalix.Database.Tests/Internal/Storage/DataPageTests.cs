// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Internal.Storage;

namespace Nalix.Database.Tests.Internal.Storage;

public sealed class DataPageTests
{
    private readonly struct SampleSlot
    {
        public ulong Id { get; init; }
        public int Value { get; init; }
    }

    [Fact]
    public void FreeSlot_WhenReallocated_IncrementsGenerationAndInvalidatesOldHandle()
    {
        using DataPage<SampleSlot> page = new(pageId: 0U, capacitySlots: 64);

        Assert.True(page.TryAllocateSlot(out ushort slot, out ushort gen1));
        page.SetRowUnchecked(slot, new SampleSlot { Id = 1UL, Value = 42 });

        Assert.True(page.TryGetRow(slot, gen1, out SampleSlot read1));
        Assert.Equal(42, read1.Value);

        page.FreeSlot(slot, gen1);
        Assert.False(page.TryGetRow(slot, gen1, out _));

        Assert.True(page.TryAllocateSlot(out ushort slot2, out ushort gen2));
        Assert.Equal(slot, slot2);
        Assert.NotEqual(gen1, gen2);
        Assert.False(page.TryGetRow(slot, gen1, out _));
        Assert.True(page.TryGetRow(slot2, gen2, out _));
    }

    [Fact]
    public void RestoreSlotAt_AfterFreeSlot_RestoresExactGenerationAndRowData()
    {
        using DataPage<SampleSlot> page = new(pageId: 0U, capacitySlots: 64);

        Assert.True(page.TryAllocateSlot(out ushort slot, out ushort gen));
        page.SetRowUnchecked(slot, new SampleSlot { Id = 99UL, Value = 777 });
        page.FreeSlot(slot, gen);

        page.RestoreSlotAt(slot, gen, new SampleSlot { Id = 99UL, Value = 777 });

        Assert.True(page.TryGetRow(slot, gen, out SampleSlot restored));
        Assert.Equal(99UL, restored.Id);
        Assert.Equal(777, restored.Value);
    }
}
