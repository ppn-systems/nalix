// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Internal.Snapshots;

namespace Nalix.Database.Internal.Storage;

/// <summary>
/// Everything a <see cref="DataPage{TRow}"/> of a <see cref="Abstractions.Attributes.TableEvictionPolicy.Tiered"/> table
/// needs from the outside world: the shared swap segment, the committed snapshot blocks, and the memory accounting.
/// </summary>
/// <typeparam name="TRow">The table row struct type.</typeparam>
internal interface ITieredPageBacking<TRow>
    where TRow : struct
{
    /// <summary>Gets a value indicating whether the underlying store is read-only (rescue mode) and cannot write swap.</summary>
    bool IsReadOnly { get; }

    /// <summary>Adds <paramref name="delta"/> bytes to the resident-bytes counter that the budget is checked against.</summary>
    void AddResidentBytes(long delta);

    /// <summary>Adds <paramref name="delta"/> to the number of evicted pages that have a backing copy.</summary>
    void AddEvictedPages(int delta);

    /// <summary>Called after a page became resident, outside the page gate, so that reads stay near the budget too.</summary>
    void OnPageLoaded();

    /// <summary>Reads and verifies a page of the swap segment.</summary>
    EncodedPage ReadSwap(uint pageId);

    /// <summary>Writes a page into the swap segment.</summary>
    void WriteSwap(uint pageId, TRow[] slots, ulong[] occupiedBits, int liveRowCount);

    /// <summary>Releases the swap slot of a page.</summary>
    void ReleaseSwap(uint pageId);

    /// <summary>Reads and verifies a page of a snapshot.</summary>
    EncodedPage ReadSnapshot(in SnapshotPageBlock block, uint pageId);

    /// <summary>Decodes the row in a slot, or returns <see langword="false"/> when it is already decoded.</summary>
    bool TryDecodeRow(EncodedPage page, int slotIndex, out TRow row);

    /// <summary>Decodes every row into <paramref name="slots"/>.</summary>
    void DecodeRows(EncodedPage page, TRow[] slots);

    /// <summary>Decodes every row into a pooled array.</summary>
    TRow[] DecodeRows(EncodedPage page);

    /// <summary>Counts the strings and blobs of an evicted page, which wait for the garbage collector.</summary>
    void CountDroppedRowBytes(long bytes);

    /// <summary>Gives the slots of an evicted page back to the pool as soon as no reader can still copy a row from them.</summary>
    void RetireSlots(CowPageSlab<TRow> slots, long bytes);

    /// <summary>Returns the verified raw snapshot block of a page in a pooled buffer.</summary>
    byte[] RentSnapshotRecord(in SnapshotPageBlock block, uint pageId, out int length);

    /// <summary>Returns the verified raw swap record of a page in a pooled buffer.</summary>
    byte[] RentSwapRecord(uint pageId, out int length);

    /// <summary>Encodes a resident page into a pooled buffer (the format shared by swap records and snapshot blocks).</summary>
    byte[] EncodeRecord(uint pageId, TRow[] slots, ulong[] occupiedBits, int liveRowCount, out int length);
}
