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
                this.DecodeRemainingRows();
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

            if (!this.HasBackingCopy)
            {
                return null;
            }

            EncodedPage page = this.ReadBackingCopy();
            try
            {
                return _backing!.DecodeRows(page);
            }
            finally
            {
                page.Release();
            }
        }
    }

    private EncodedPage ReadBackingCopy()
        => _hasSwapFile ? _backing!.ReadSwap(this.PageId) : _backing!.ReadSnapshot(_block!.Value, this.PageId);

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

    private TRow[] FaultInSlots()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lock (_pageGate!)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_slots is not null)
            {
                this.MarkAccessed();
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
                this.MarkAccessed();
                Volatile.Write(ref _slots, empty);
                _backing!.AddResidentBytes(this.TotalResidentBytes);
                return empty;
            }

            EncodedPage encoded = this.ReadBackingCopy();
            TRow[] slots = ArrayPool<TRow>.Shared.Rent(this.CapacitySlots);
            _backing!.AddEvictedPages(-1);
            _dirtySwap = false;
            _cowSlab = new CowPageSlab<TRow>(slots);
            this.MarkAccessed();

            // In this order: a reader that sees the new slots must also see that their rows are not decoded.
            Volatile.Write(ref _encoded, encoded);
            Volatile.Write(ref _slots, slots);
            _backing.AddResidentBytes(this.TotalResidentBytes);
            return slots;
        }
    }

    /// <summary>
    /// Makes this page the most recently used one. Rows are mostly read page by page, so usually it already is, and the counter that
    /// all threads share is left alone.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void MarkAccessed()
    {
        if (Volatile.Read(ref _lastAccessSequence) != Volatile.Read(ref s_accessClock))
        {
            Volatile.Write(ref _lastAccessSequence, Interlocked.Increment(ref s_accessClock));
        }
    }

    /// <summary>
    /// Determines whether every row of <paramref name="slots"/>, which the caller took from the page without a lock, is decoded.
    /// </summary>
    /// <remarks>
    /// The page can be evicted and loaded again in between. The second look at the slots makes sure that the first one at
    /// <see cref="_encoded"/> was about the same array, because an array is not used again while another reader is active.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsDecoded(TRow[] slots)
        => _pageGate is null || (Volatile.Read(ref _encoded) is null && ReferenceEquals(Volatile.Read(ref _slots), slots));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private TRow ReadRowOfEncodedPage(ushort slotIndex)
    {
        bool loaded;
        TRow row;
        lock (_pageGate!)
        {
            loaded = _slots is null;
            TRow[] slots = this.FaultInSlots();
            if (_encoded is not null)
            {
                if (_encoded.CountRead())
                {
                    this.DecodeRemainingRows();
                }
                else
                {
                    this.DecodeRow(slots, slotIndex);
                }
            }

            row = slots[slotIndex];
        }

        if (loaded)
        {
            _backing!.OnPageLoaded();
        }

        return row;
    }

    /// <summary>
    /// Starts an enumeration that reads every row, so a page that is not in memory is loaded and decoded as a whole.
    /// </summary>
    public void BeginScan(out int wordIndex, out ulong currentWord)
    {
        if (_pageGate is not null && _liveRowCount > 0)
        {
            _ = this.EnsureDecodedSlots();
        }

        this.BeginLiveEnumeration(out wordIndex, out currentWord);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private TRow[] EnsureDecodedSlots()
    {
        TRow[]? slots = Volatile.Read(ref _slots);
        if (slots is null || !this.IsDecoded(slots))
        {
            return this.LoadDecodedSlots();
        }

        if (_pageGate is not null)
        {
            this.MarkAccessed();
        }

        return slots;
    }

    /// <summary>Loads and decodes the page before the memory is trimmed, so that its payload does not push out other pages.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private TRow[] LoadDecodedSlots()
    {
        TRow[] slots;
        bool loaded;
        lock (_pageGate!)
        {
            loaded = _slots is null;
            slots = this.FaultInSlots();
            this.DecodeRemainingRows();
        }

        if (loaded)
        {
            _backing!.OnPageLoaded();
        }

        return slots;
    }

    private void DecodeRow(TRow[] slots, ushort slotIndex)
    {
        if (_backing!.TryDecodeRow(_encoded!, slotIndex, out TRow row))
        {
            slots[slotIndex] = row;
            this.UpdateSlotExtraBytes(slotIndex, in row, reportDelta: true);
        }
    }

    /// <summary>Decodes what is left of a loaded page and frees its payload. The caller holds the gate.</summary>
    private void DecodeRemainingRows()
    {
        if (_encoded is not { } encoded)
        {
            return;
        }

        TRow[] slots = _slots!;
        long residentBytes = this.TotalResidentBytes;
        _backing!.DecodeRows(encoded, slots);
        if (_rowVariableBytesSelector is not null)
        {
            int[] slotExtra = _slotExtraBytes ??= new int[this.CapacitySlots];
            long total = 0L;
            this.BeginLiveEnumeration(out int wordIndex, out ulong currentWord);
            while (this.TryGetNextLiveSlot(ref wordIndex, ref currentWord, out ushort slotIndex, out _))
            {
                int extra = _rowVariableBytesSelector(in slots[slotIndex]);
                slotExtra[slotIndex] = extra;
                total += extra;
            }

            _variablePayloadBytes = total;
        }

        Volatile.Write(ref _encoded, null);
        _backing.AddResidentBytes(this.TotalResidentBytes - residentBytes);
        encoded.Release();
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
            _backing!.AddEvictedPages(-1);
            this.MarkDirty();
            return discarded;
        }
    }

    private void DropResidentSlots(bool hasActiveReaders)
    {
        CowPageSlab<TRow>? slab = _cowSlab;
        long bytes = this.TotalResidentBytes;
        long slotBytes = _residentBytes + _variablePayloadBytes;
        Volatile.Write(ref _slots, null);
        _cowSlab = null;
        _encoded?.Release();
        _encoded = null;
        _backing!.AddResidentBytes(-bytes);
        _backing.CountDroppedRowBytes(_variablePayloadBytes);
        _slotExtraBytes = null;
        _variablePayloadBytes = 0L;
        if (slab is not null && hasActiveReaders)
        {
            // A reader may have taken the array just before and still copy a row from it without a lock.
            _backing.RetireSlots(slab, slotBytes);
        }
        else
        {
            slab?.Release();
        }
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
