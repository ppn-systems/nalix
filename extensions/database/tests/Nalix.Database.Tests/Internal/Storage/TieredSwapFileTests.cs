// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Storage;
using Nalix.Database.Storage;
using Nalix.Database.Tests.TestSupport;
using Nalix.Environment.Memory;

namespace Nalix.Database.Tests.Internal.Storage;

public sealed class TieredSwapFileTests
{
    private static readonly TableId s_table = new(7U);

    [Fact]
    public void Write_WhenPageReEvictedWithSmallerPayload_ReusesSlotWithoutGrowingFile()
    {
        using InMemoryStorageDevice device = new();
        TieredSwapFile swap = new(device);

        swap.Write(s_table, 1U, Fill(6000, 0x11));
        long lengthAfterFirst = GetLength(device);
        swap.Write(s_table, 1U, Fill(5000, 0x22));

        Assert.Equal(lengthAfterFirst, GetLength(device));
        Assert.Equal(Fill(5000, 0x22), ReadAll(swap, 1U));
    }

    [Fact]
    public void Write_WhenSlotReleased_ReusesFreedSlotForSameSizeClass()
    {
        using InMemoryStorageDevice device = new();
        TieredSwapFile swap = new(device);

        swap.Write(s_table, 1U, Fill(3000, 0x01));
        swap.Write(s_table, 2U, Fill(3000, 0x02));
        long lengthBeforeRelease = GetLength(device);

        swap.Release(s_table, 1U);
        swap.Write(s_table, 3U, Fill(2500, 0x03));

        Assert.Equal(lengthBeforeRelease, GetLength(device));
        Assert.Equal(Fill(3000, 0x02), ReadAll(swap, 2U));
        Assert.Equal(Fill(2500, 0x03), ReadAll(swap, 3U));
    }

    [Fact]
    public void RentRead_WhenPageReleased_ThrowsDatabaseCorruptionException()
    {
        using InMemoryStorageDevice device = new();
        TieredSwapFile swap = new(device);
        swap.Write(s_table, 1U, Fill(100, 0x05));

        swap.Release(s_table, 1U);

        _ = Assert.Throws<DatabaseCorruptionException>(() => swap.RentRead(s_table, 1U, out _));
    }

    [Fact]
    public void Clear_WhenCalled_DeletesSegmentAndStaysUsable()
    {
        using InMemoryStorageDevice device = new();
        TieredSwapFile swap = new(device);
        swap.Write(s_table, 1U, Fill(100, 0x05));

        swap.Clear();

        Assert.False(device.FileExists(TieredSwapFile.FileName));
        swap.Write(s_table, 2U, Fill(64, 0x06));
        Assert.Equal(Fill(64, 0x06), ReadAll(swap, 2U));
    }

    [Fact]
    public void GetHeapSize_WhenStringColumnSet_CountsUtf16ObjectBytes()
    {
        ColdAuditLogRow withText = new() { Message = "abc" };
        ColdAuditLogRow withoutText = new() { Message = null! };

        Assert.Equal(32, ColdAuditLogRow.GetHeapSize(in withText));
        Assert.Equal(0, ColdAuditLogRow.GetHeapSize(in withoutText));
    }

    private static byte[] Fill(int length, byte value)
    {
        byte[] data = new byte[length];
        Array.Fill(data, value);
        return data;
    }

    private static byte[] ReadAll(TieredSwapFile swap, uint pageId)
    {
        byte[] rented = swap.RentRead(s_table, pageId, out int length);
        try
        {
            return rented.AsSpan(0, length).ToArray();
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(rented);
        }
    }

    private static long GetLength(InMemoryStorageDevice device)
    {
        using IStorageFile file = device.OpenFile(TieredSwapFile.FileName, writable: false);
        return file.Length;
    }
}
