// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Globalization;

namespace Nalix.Database.Abstractions.Primitives;

/// <summary>
/// Represents a stable numeric identifier for an index within a table schema.
/// </summary>
public readonly struct IndexId : IEquatable<IndexId>, IComparable<IndexId>
{
    /// <summary>
    /// Gets the raw unsigned 32-bit identifier value.
    /// </summary>
    public uint Value { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="IndexId"/> struct.
    /// </summary>
    /// <param name="value">The raw index identifier value.</param>
    public IndexId(uint value) => this.Value = value;

    /// <inheritdoc/>
    public int CompareTo(IndexId other) => this.Value.CompareTo(other.Value);

    /// <inheritdoc/>
    public bool Equals(IndexId other) => this.Value == other.Value;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is IndexId other && this.Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => this.Value.GetHashCode();

    /// <inheritdoc/>
    public override string ToString() => this.Value.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Determines whether two <see cref="IndexId"/> instances are equal.
    /// </summary>
    public static bool operator ==(IndexId left, IndexId right) => left.Equals(right);

    /// <summary>
    /// Determines whether two <see cref="IndexId"/> instances are not equal.
    /// </summary>
    public static bool operator !=(IndexId left, IndexId right) => !left.Equals(right);

    /// <summary>
    /// Determines whether one <see cref="IndexId"/> is less than another.
    /// </summary>
    public static bool operator <(IndexId left, IndexId right) => left.Value < right.Value;

    /// <summary>
    /// Determines whether one <see cref="IndexId"/> is less than or equal to another.
    /// </summary>
    public static bool operator <=(IndexId left, IndexId right) => left.Value <= right.Value;

    /// <summary>
    /// Determines whether one <see cref="IndexId"/> is greater than another.
    /// </summary>
    public static bool operator >(IndexId left, IndexId right) => left.Value > right.Value;

    /// <summary>
    /// Determines whether one <see cref="IndexId"/> is greater than or equal to another.
    /// </summary>
    public static bool operator >=(IndexId left, IndexId right) => left.Value >= right.Value;
}
