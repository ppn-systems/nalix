// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Runtime.CompilerServices;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Internal.Snapshots;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Storage;

internal sealed partial class DataPage<TRow>
{
    /// <summary>
    /// Writes the page to the swap segment when no backing copy is current, and drops its resident slots.
    /// </summary>
    /// <param name="hasActiveReaders">
    /// Whether other threads may be reading the page (the caller holds the state lock shared, not exclusively).
    /// </param>
    /// <param name="canWriteSwap">Whether the page may be written to the swap segment. If not, a page that needs it stays.</param>
    public bool TryEvict(bool hasActiveReaders, bool canWriteSwap = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_pageGate is null)
        {
            return false;
        }

        lock (_pageGate)
        {
            return this.TryEvictCore(hasActiveReaders, canWriteSwap);
        }
    }

    private bool TryEvictCore(bool hasActiveReaders, bool canWriteSwap)
    {
        if (_slots is null)
        {
            return false;
        }

        if (_liveRowCount == 0 || this.IsSnapshotClean)
        {
            // Nothing to keep (empty) or the snapshot block already holds exactly this content: drop without a swap write.
            if (_hasSwapFile)
            {
                _hasSwapFile = false;
                this.DeleteSwapFileBestEffort();
            }
        }
        else if (_dirtySwap || !_hasSwapFile)
        {
            if (_backing!.IsReadOnly || !canWriteSwap)
            {
                return false;
            }

            _backing.WriteSwap(this.PageId, _slots, _occupiedBits, _liveRowCount);
            _hasSwapFile = true;
            _dirtySwap = false;
        }

        this.DropResidentSlots(hasActiveReaders);
        return true;
    }

    /// <summary>
    /// Drops the resident slots of a page that was only faulted in for reading when a backing copy (swap or snapshot) is still current.
    /// </summary>
    public bool ReleaseCleanBacking()
    {
        if (_pageGate is null || Volatile.Read(ref _slots) is null)
        {
            return false;
        }

        lock (_pageGate)
        {
            if (_slots is null || !(this.IsSnapshotClean || (_hasSwapFile && !_dirtySwap)))
            {
                return false;
            }

            this.DropResidentSlots(hasActiveReaders: false);
            return true;
        }
    }

    /// <summary>
    /// Copies the occupancy bits and generations that the snapshot directory records for this page.
    /// </summary>
    public void CopyDirectoryState(Span<ulong> occupiedBits, Span<ushort> generations)
    {
        _occupiedBits.CopyTo(occupiedBits);
        _generations.CopyTo(generations);
    }

    /// <summary>
    /// Returns the current content of the page as one verified record (the format shared by swap records and snapshot blocks)
    /// in a pooled buffer that the caller returns to <see cref="BufferLease.ByteArrayPool"/>.
    /// Clean pages are copied from their snapshot block, evicted pages from the swap segment, and resident pages are encoded,
    /// so no page is faulted in just to be checkpointed.
    /// </summary>
    public byte[] RentSnapshotRecord(out int length)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_pageGate!)
        {
            TRow[]? slots = Volatile.Read(ref _slots);
            if (this.IsSnapshotClean)
            {
                try
                {
                    return _backing!.RentSnapshotRecord(_block!.Value, this.PageId, out length);
                }
                catch (DatabasePageDamagedException) when (slots is not null)
                {
                    // The copy in memory is intact. It is now the only one, so an eviction has to write it to the swap file.
                    _dirtySnapshot = true;
                }
            }

            if (slots is not null)
            {
                return _backing!.EncodeRecord(this.PageId, slots, _occupiedBits, _liveRowCount, out length);
            }

            if (_hasSwapFile)
            {
                return _backing!.RentSwapRecord(this.PageId, out length);
            }

            throw new InvalidOperationException($"Evicted page {this.PageId} has neither a swap image nor a snapshot block.");
        }
    }

    /// <summary>
    /// Reads the rows of an evicted page into a temporary pooled array without making the page resident,
    /// or returns <see langword="null"/> when the page is resident (or has no content to read).
    /// </summary>
    public TRow[]? ReadEvictedCopy()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_pageGate is null || Volatile.Read(ref _slots) is not null)
        {
            return null;
        }

        lock (_pageGate)
        {
            if (_slots is not null)
            {
                return null;
            }

            if (_hasSwapFile)
            {
                return _backing!.ReadSwap(this.PageId);
            }

            return this.IsSnapshotClean ? _backing!.ReadSnapshot(_block!.Value, this.PageId) : null;
        }
    }

    /// <summary>
    /// Records that the page content now equals <paramref name="block"/> of a freshly committed snapshot. The swap image
    /// (if any) is redundant from then on and is released.
    /// </summary>
    public void RebaseOnSnapshot(SnapshotPageBlock? block)
    {
        lock (_pageGate!)
        {
            bool evictedWithBacking = _slots is null && this.HasBackingCopy;
            _block = block;
            _dirtySnapshot = false;
            if (_hasSwapFile)
            {
                _hasSwapFile = false;
                this.DeleteSwapFileBestEffort();
                if (evictedWithBacking && block is null)
                {
                    _backing!.AddEvictedPages(-1);
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private TRow[] FaultInSlotsSlow()
    {
        TRow[] slots = this.FaultInSlots();
        _backing!.OnPageLoaded();
        return slots;
    }

    private TRow[] FaultInSlots()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_pageGate!)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_slots is not null)
            {
                Volatile.Write(ref _lastAccessSequence, Interlocked.Increment(ref s_accessClock));
                return _slots;
            }

            if (!this.HasBackingCopy)
            {
                TRow[] empty = ArrayPool<TRow>.Shared.Rent(this.CapacitySlots);
                if (RuntimeHelpers.IsReferenceOrContainsReferences<TRow>())
                {
                    Array.Clear(empty, 0, this.CapacitySlots);
                }

                _dirtySwap = true;
                _cowSlab = new CowPageSlab<TRow>(empty);
                Volatile.Write(ref _lastAccessSequence, Interlocked.Increment(ref s_accessClock));
                Volatile.Write(ref _slots, empty);
                _backing!.AddResidentBytes(this.TotalResidentBytes);
                return empty;
            }

            TRow[] hydrated = _hasSwapFile ? _backing!.ReadSwap(this.PageId) : _backing!.ReadSnapshot(_block!.Value, this.PageId);
            _backing.AddEvictedPages(-1);
            _dirtySwap = false;
            if (!_extraBytesKnown)
            {
                this.RecomputeSlotExtraBytes(hydrated);
            }

            _cowSlab = new CowPageSlab<TRow>(hydrated);
            Volatile.Write(ref _lastAccessSequence, Interlocked.Increment(ref s_accessClock));
            Volatile.Write(ref _slots, hydrated);
            _backing.AddResidentBytes(this.TotalResidentBytes);
            return hydrated;
        }
    }

    /// <summary>
    /// Verifies the on-disk backing image of an evicted page without making it resident.
    /// </summary>
    public void VerifyEvictedBacking()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_pageGate is null || Volatile.Read(ref _slots) is not null || _liveRowCount == 0)
        {
            return;
        }

        lock (_pageGate)
        {
            if (_slots is not null || _liveRowCount == 0)
            {
                return;
            }

            if (_hasSwapFile)
            {
                byte[] rented = _backing!.RentSwapRecord(this.PageId, out _);
                BufferLease.ByteArrayPool.Return(rented);
            }
            else if (this.IsSnapshotClean)
            {
                byte[] rented = _backing!.RentSnapshotRecord(_block!.Value, this.PageId, out _);
                BufferLease.ByteArrayPool.Return(rented);
            }
        }
    }

    /// <summary>
    /// Empties an evicted page without reading it, because its rows can no longer be read.
    /// </summary>
    /// <returns>The number of rows that were on the page.</returns>
    public int DiscardEvictedRows()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_pageGate!)
        {
            if (_slots is not null || _liveRowCount == 0)
            {
                throw new InvalidOperationException($"Page {this.PageId} is not evicted.");
            }

            int discarded = _liveRowCount;
            _freeStack ??= new ushort[this.CapacitySlots];
            _freePos ??= new ushort[this.CapacitySlots];
            this.BeginLiveEnumeration(out int wordIndex, out ulong currentWord);
            while (this.TryGetNextLiveSlot(ref wordIndex, ref currentWord, out ushort slotIndex, out ushort generation))
            {
                this.ClearBit(slotIndex);
                this.PushFreeSlot(slotIndex, generation);
            }

            _liveRowCount = 0;
            _block = null;
            _extraBytesKnown = true;
            _backing!.AddEvictedPages(-1);
            this.MarkDirty();
            return discarded;
        }
    }

    private void DropResidentSlots(bool hasActiveReaders)
    {
        Volatile.Write(ref _slots, null);
        if (!hasActiveReaders)
        {
            _cowSlab?.Release();
        }

        // Otherwise a reader may have taken the array just before and still copy a row from it without a lock. Keeping the
        // page's reference unreleased means the array never goes back to the pool; the garbage collector frees it instead.
        _cowSlab = null;
        _backing!.AddResidentBytes(-this.TotalResidentBytes);
        if (_rowVariableBytesSelector is not null)
        {
            _slotExtraBytes = null;
            _variablePayloadBytes = 0L;
            _extraBytesKnown = false;
        }
    }


    private void RecomputeSlotExtraBytes(TRow[] hydrated)
    {
        if (_rowVariableBytesSelector is null)
        {
            return;
        }

        int[] slotExtra = _slotExtraBytes ??= new int[this.CapacitySlots];
        long total = 0;
        this.BeginLiveEnumeration(out int wordIndex, out ulong currentWord);
        while (this.TryGetNextLiveSlot(ref wordIndex, ref currentWord, out ushort slotIndex, out _))
        {
            int extra = _rowVariableBytesSelector(in hydrated[slotIndex]);
            slotExtra[slotIndex] = extra;
            total += extra;
        }

        _variablePayloadBytes = total;
        _extraBytesKnown = true;
    }

    private void DeleteSwapFileBestEffort()
    {
        if (_backing is null)
        {
            return;
        }

        try
        {
            _backing.ReleaseSwap(this.PageId);
        }
        catch (IOException)
        {
        }
    }

}
