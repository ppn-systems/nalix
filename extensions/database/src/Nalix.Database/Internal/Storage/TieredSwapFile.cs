// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Storage;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Storage;

/// <summary>
/// Single append-and-reuse swap segment (<c>tier_swap.swp</c>) holding every evicted
/// <see cref="Abstractions.Attributes.TableEvictionPolicy.Tiered"/> page of a data source.
/// </summary>
/// <remarks>
/// Records are placed in 4 KiB-aligned slots; a page re-evicted with a payload that still fits keeps its slot,
/// otherwise the old slot returns to a per-size free list. Released slots are not overwritten. The file is scratch space:
/// it is never fsynced and is deleted on open, on dispose and by a purging checkpoint, so no crash-consistency metadata
/// is persisted.
/// </remarks>
internal sealed class TieredSwapFile(IStorageDevice device)
{
    public const string FileName = "tier_swap.swp";

    private const int BlockSize = 4096;

    private readonly IStorageDevice _device = device;
    private readonly Lock _gate = new();
    private readonly Dictionary<ulong, SwapSlot> _slots = [];
    private readonly Dictionary<int, Stack<long>> _freeSlots = [];
    private IStorageFile? _file;
    private long _endOffset;

    /// <summary>
    /// Writes <paramref name="record"/> as the current swap image of the given page, reusing its slot when it fits.
    /// </summary>
    public void Write(TableId tableId, uint pageId, ReadOnlySpan<byte> record)
    {
        ulong key = GetKey(tableId, pageId);
        int blocks = GetBlockCount(record.Length);
        lock (_gate)
        {
            IStorageFile file = this.EnsureFile();
            if (_slots.TryGetValue(key, out SwapSlot existing) && existing.Blocks >= blocks)
            {
                file.WriteAt(existing.Offset, record);
                _slots[key] = existing with { Length = record.Length };
                return;
            }

            long offset = this.AllocateSlot(blocks);
            file.WriteAt(offset, record);
            if (_slots.Remove(key, out SwapSlot old))
            {
                this.ReturnSlot(old);
            }

            _slots[key] = new SwapSlot(offset, blocks, record.Length);
        }
    }

    /// <summary>
    /// Reads the swap image of the given page into a pooled buffer that the caller must return to
    /// <see cref="BufferLease.ByteArrayPool"/>.
    /// </summary>
    public byte[] RentRead(TableId tableId, uint pageId, out int length)
    {
        ulong key = GetKey(tableId, pageId);
        lock (_gate)
        {
            if (!_slots.TryGetValue(key, out SwapSlot slot))
            {
                throw new DatabaseCorruptionException($"Tiered swap image for table {tableId.Value} page {pageId} is missing.");
            }

            IStorageFile file = this.EnsureFile();
            byte[] buffer = BufferLease.ByteArrayPool.Rent(slot.Length);
            if (file.ReadAt(slot.Offset, buffer.AsSpan(0, slot.Length)) != slot.Length)
            {
                BufferLease.ByteArrayPool.Return(buffer);
                throw new DatabaseCorruptionException($"Tiered swap image for table {tableId.Value} page {pageId} is truncated.");
            }

            length = slot.Length;
            return buffer;
        }
    }

    /// <summary>
    /// Releases the slot of the given page so it can be reused by later evictions.
    /// </summary>
    public void Release(TableId tableId, uint pageId)
    {
        lock (_gate)
        {
            if (_slots.Remove(GetKey(tableId, pageId), out SwapSlot slot))
            {
                this.ReturnSlot(slot);
            }
        }
    }

    /// <summary>
    /// Closes the segment, forgets every slot, and deletes the file from the device. The instance stays usable.
    /// </summary>
    public void Clear()
    {
        lock (_gate)
        {
            this.ClearCore();
        }
    }

    /// <summary>
    /// Deletes the file when no page has its current content in it. Free slots still hold the bytes of earlier evictions,
    /// so this is what removes deleted rows from the segment while the store stays open.
    /// </summary>
    /// <returns><see langword="true"/> when no swap file is left; <see langword="false"/> when a page still needs it.</returns>
    public bool TryClearUnused()
    {
        lock (_gate)
        {
            if (_slots.Count > 0)
            {
                return false;
            }

            this.ClearCore();
            return true;
        }
    }

    /// <summary>
    /// Temporarily closes the underlying file handle (for full DEK key rotation) while retaining slot mappings.
    /// The next read or write reopens the existing file without truncating it.
    /// </summary>
    public void SuspendFile()
    {
        lock (_gate)
        {
            _file?.Dispose();
            _file = null;
        }
    }

    private void ClearCore()
    {
        _slots.Clear();
        _freeSlots.Clear();
        _endOffset = 0L;
        _file?.Dispose();
        _file = null;

        if (_device.FileExists(FileName))
        {
            _device.DeleteFile(FileName);
        }
    }

    private IStorageFile EnsureFile()
        => _file ??= _device.OpenFile(FileName, writable: true, truncate: _endOffset == 0L);

    private long AllocateSlot(int blocks)
    {
        if (_freeSlots.TryGetValue(blocks, out Stack<long>? free) && free.TryPop(out long reused))
        {
            return reused;
        }

        long offset = _endOffset;
        _endOffset += (long)blocks * BlockSize;
        return offset;
    }

    private void ReturnSlot(SwapSlot slot)
    {
        if (!_freeSlots.TryGetValue(slot.Blocks, out Stack<long>? free))
        {
            free = new Stack<long>();
            _freeSlots[slot.Blocks] = free;
        }

        free.Push(slot.Offset);
    }

    private static int GetBlockCount(int length) => (length + BlockSize - 1) / BlockSize;

    private static ulong GetKey(TableId tableId, uint pageId) => ((ulong)tableId.Value << 32) | pageId;

    private readonly record struct SwapSlot(long Offset, int Blocks, int Length);
}
