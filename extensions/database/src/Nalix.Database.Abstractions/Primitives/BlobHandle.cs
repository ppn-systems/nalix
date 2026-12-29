// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Primitives;

/// <summary>
/// Identifies a variable-length payload slice stored inside a <c>BlobArena</c>.
/// </summary>
public readonly struct BlobHandle : IEquatable<BlobHandle>
{
    /// <summary>
    /// Gets the fixed serialized byte size of a <see cref="BlobHandle"/> inside a fixed row slot.
    /// </summary>
    public const int ByteSize = 12;

    /// <summary>
    /// Gets an empty <see cref="BlobHandle"/> representing a <see langword="null"/> or empty value.
    /// </summary>
    public static BlobHandle Empty => default;

    /// <summary>
    /// Gets the zero-based blob segment identifier.
    /// </summary>
    public uint SegmentId { get; }

    /// <summary>
    /// Gets the byte offset within the blob segment.
    /// </summary>
    public int Offset { get; }

    /// <summary>
    /// Gets the payload length in bytes.
    /// </summary>
    public int Length { get; }

    /// <summary>
    /// Gets a value indicating whether this handle refers to an empty or null blob.
    /// </summary>
    public bool IsEmpty => this.Length <= 0;

    /// <summary>
    /// Initializes a new instance of the <see cref="BlobHandle"/> struct.
    /// </summary>
    /// <param name="segmentId">The zero-based blob segment identifier.</param>
    /// <param name="offset">The byte offset within the segment.</param>
    /// <param name="length">The payload length in bytes.</param>
    public BlobHandle(uint segmentId, int offset, int length)
    {
        this.SegmentId = segmentId;
        this.Offset = offset;
        this.Length = length;
    }

    /// <inheritdoc/>
    public bool Equals(BlobHandle other)
        => this.SegmentId == other.SegmentId &&
           this.Offset == other.Offset &&
           this.Length == other.Length;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is BlobHandle other && this.Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => HashCode.Combine(this.SegmentId, this.Offset, this.Length);

    /// <summary>
    /// Determines whether two <see cref="BlobHandle"/> instances are equal.
    /// </summary>
    public static bool operator ==(BlobHandle left, BlobHandle right) => left.Equals(right);

    /// <summary>
    /// Determines whether two <see cref="BlobHandle"/> instances are not equal.
    /// </summary>
    public static bool operator !=(BlobHandle left, BlobHandle right) => !left.Equals(right);
}
