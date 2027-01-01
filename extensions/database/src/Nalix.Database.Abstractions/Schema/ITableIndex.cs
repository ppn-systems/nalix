// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.ComponentModel;
using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Abstractions.Schema;

/// <summary>
/// Defines non-boxing maintenance hooks for a secondary or unique index on <typeparamref name="TRow"/>.
/// </summary>
/// <typeparam name="TRow">The row struct type.</typeparam>
public interface ITableIndex<TRow>
    where TRow : struct
{
    /// <summary>
    /// Gets the immutable metadata describing this index.
    /// </summary>
    IndexSchema Schema { get; }

    /// <summary>
    /// Validates that inserting <paramref name="row"/> does not violate uniqueness constraints.
    /// </summary>
    /// <param name="row">The candidate row.</param>
    void ValidateInsert(in TRow row);

    /// <summary>
    /// Validates that updating <paramref name="oldRow"/> to <paramref name="newRow"/> does not violate uniqueness constraints.
    /// </summary>
    /// <param name="oldRow">The existing row.</param>
    /// <param name="newRow">The updated row.</param>
    void ValidateUpdate(in TRow oldRow, in TRow newRow);

    /// <summary>
    /// Inserts <paramref name="address"/> into the index for <paramref name="row"/>.
    /// </summary>
    /// <remarks>
    /// Works in memory only, so it cannot fail on a storage error half-way through a row change or its undo. Uniqueness against
    /// entries of the on-disk snapshot is therefore not checked here: call <see cref="ValidateInsert"/> first.
    /// </remarks>
    /// <param name="address">The physical row address.</param>
    /// <param name="row">The inserted row.</param>
    void Insert(RowAddress address, in TRow row);

    /// <summary>
    /// Updates the index entry for <paramref name="address"/> from <paramref name="oldRow"/> to <paramref name="newRow"/>.
    /// </summary>
    /// <remarks>
    /// Works in memory only, like <see cref="Insert"/>: call <see cref="ValidateUpdate"/> first.
    /// </remarks>
    /// <param name="address">The physical row address.</param>
    /// <param name="oldRow">The prior row value.</param>
    /// <param name="newRow">The new row value.</param>
    void Update(RowAddress address, in TRow oldRow, in TRow newRow);

    /// <summary>
    /// Removes <paramref name="address"/> from the index for <paramref name="row"/>. Works in memory only.
    /// </summary>
    /// <param name="address">The physical row address.</param>
    /// <param name="row">The removed row.</param>
    void Remove(RowAddress address, in TRow row);

    /// <summary>
    /// Clears all entries in this index.
    /// </summary>
    void Clear();

    /// <summary>
    /// Estimates the managed heap held by this index. The value is a model-based estimate (entry counts times entry
    /// sizes), not an exact measurement; it ignores memory owned by composite key components other than strings.
    /// </summary>
    /// <returns>The estimated size in bytes.</returns>
    long EstimateResidentBytes();

    /// <summary>
    /// Gets a value indicating whether this index has a generated key codec and can persist blocks into a snapshot.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    bool SupportsDiskSnapshot { get; }

    /// <summary>
    /// Streams this index (merging any on-disk backing with in-memory overlay entries) into a snapshot.
    /// </summary>
    /// <param name="writer">The target snapshot index writer.</param>
    /// <returns>A pending handle adopted once the snapshot commits.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    DiskIndexPendingHandle WriteDiskSnapshot(IDiskIndexWriter writer);

    /// <summary>
    /// Loads this index's upper-level directory from a snapshot stream and clears any in-memory overlay.
    /// </summary>
    /// <param name="reader">The snapshot directory reader.</param>
    /// <param name="blockReader">The block reader pointing at the snapshot file.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    void LoadDiskSnapshot(IDiskIndexReader reader, IDiskBlockReader blockReader);

    /// <summary>
    /// Repoints this index at a freshly committed snapshot and clears the in-memory overlay.
    /// </summary>
    /// <param name="blockReader">The block reader pointing at the committed snapshot.</param>
    /// <param name="pending">The pending handle returned by <see cref="WriteDiskSnapshot"/>.</param>
    [EditorBrowsable(EditorBrowsableState.Never)]
    void AdoptDiskSnapshot(IDiskBlockReader blockReader, DiskIndexPendingHandle pending);

    /// <summary>
    /// Verifies the checksum of every on-disk leaf block belonging to this index.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    void VerifyDiskBlocks();

    /// <summary>
    /// Drops all cached on-disk leaf blocks held by this index to reclaim memory.
    /// </summary>
    /// <returns>The number of cached leaf blocks evicted.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    int EvictCachedDiskBlocks();
}
