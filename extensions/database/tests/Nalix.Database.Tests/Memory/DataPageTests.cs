// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Memory;

namespace Nalix.Database.Tests.Memory;

public sealed class DataPageTests
{
    [Fact]
    public void TryAllocateSlot_WhenFreeAndReused_IncrementsGenerationAndPreventsStaleAccess()
    {
        using PagePool pool = new(4096);
        using DataPage page = new(0U, 16, pool);

        bool allocated = page.TryAllocateSlot(out ushort slot, out ushort gen1, out Span<byte> span);
        Assert.True(allocated);
        Assert.Equal((ushort)1, gen1);
        span[0] = 0xAA;

        page.FreeSlot(slot, gen1);
        Assert.False(page.TryGetSlotReadOnly(slot, gen1, out _));

        bool reallocated = page.TryAllocateSlot(out ushort slot2, out ushort gen2, out _);
        Assert.True(reallocated);
        Assert.Equal(slot, slot2);
        Assert.Equal((ushort)2, gen2);
        Assert.False(page.TryGetSlotReadOnly(slot, gen1, out _));
        Assert.True(page.TryGetSlotReadOnly(slot2, gen2, out _));
    }
}
