// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Primitives;

/// <summary>
/// Identifies a physical row slot inside a storage page, guarded by a slot generation counter.
/// </summary>
public readonly struct RowAddress : IEquatable<RowAddress>
{
    /// <summary>
    /// Gets the null/unassigned <see cref="RowAddress"/>.
    /// </summary>
    public static RowAddress Null => default;

    /// <summary>
    /// Gets the zero-based page identifier containing the row.
    /// </summary>
    public uint PageId { get; }

    /// <summary>
    /// Gets the slot index within the page.
    /// </summary>
    public ushort SlotIndex { get; }

    /// <summary>
    /// Gets the slot generation used to detect stale row addresses after deletion and reuse.
    /// </summary>
    public ushort Generation { get; }

    /// <summary>
    /// Gets a value indicating whether this address represents the null address.
    /// </summary>
    public bool IsNull => this.PageId == 0 && this.SlotIndex == 0 && this.Generation == 0;

    /// <summary>
    /// Initializes a new instance of the <see cref="RowAddress"/> struct.
    /// </summary>
    /// <param name="pageId">The page identifier.</param>
    /// <param name="slotIndex">The slot index within the page.</param>
    /// <param name="generation">The slot generation.</param>
    public RowAddress(uint pageId, ushort slotIndex, ushort generation)
    {
        this.PageId = pageId;
        this.SlotIndex = slotIndex;
        this.Generation = generation;
    }

    /// <inheritdoc/>
    public bool Equals(RowAddress other)
        => this.PageId == other.PageId &&
           this.SlotIndex == other.SlotIndex &&
           this.Generation == other.Generation;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is RowAddress other && this.Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(this.PageId, this.SlotIndex, this.Generation);

    /// <summary>
    /// Determines whether two <see cref="RowAddress"/> instances are equal.
    /// </summary>
    public static bool operator ==(RowAddress left, RowAddress right) => left.Equals(right);

    /// <summary>
    /// Determines whether two <see cref="RowAddress"/> instances are not equal.
    /// </summary>
    public static bool operator !=(RowAddress left, RowAddress right) => !left.Equals(right);
}
