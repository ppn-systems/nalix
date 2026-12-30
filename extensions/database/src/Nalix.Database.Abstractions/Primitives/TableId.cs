// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Primitives;

/// <summary>
/// Represents a stable numeric identifier for a table in a database schema.
/// </summary>
public readonly struct TableId : IEquatable<TableId>, IComparable<TableId>
{
    /// <summary>
    /// Gets the raw unsigned 32-bit identifier value.
    /// </summary>
    public uint Value { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="TableId"/> struct.
    /// </summary>
    /// <param name="value">The raw table identifier value.</param>
    public TableId(uint value) => this.Value = value;

    /// <inheritdoc/>
    public int CompareTo(TableId other) => this.Value.CompareTo(other.Value);

    /// <inheritdoc/>
    public bool Equals(TableId other) => this.Value == other.Value;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is TableId other && this.Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => this.Value.GetHashCode();

    /// <inheritdoc/>
    public override string ToString() => this.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// Determines whether two <see cref="TableId"/> instances are equal.
    /// </summary>
    public static bool operator ==(TableId left, TableId right) => left.Equals(right);

    /// <summary>
    /// Determines whether two <see cref="TableId"/> instances are not equal.
    /// </summary>
    public static bool operator !=(TableId left, TableId right) => !left.Equals(right);

    /// <summary>
    /// Determines whether one <see cref="TableId"/> is less than another.
    /// </summary>
    public static bool operator <(TableId left, TableId right) => left.Value < right.Value;

    /// <summary>
    /// Determines whether one <see cref="TableId"/> is less than or equal to another.
    /// </summary>
    public static bool operator <=(TableId left, TableId right) => left.Value <= right.Value;

    /// <summary>
    /// Determines whether one <see cref="TableId"/> is greater than another.
    /// </summary>
    public static bool operator >(TableId left, TableId right) => left.Value > right.Value;

    /// <summary>
    /// Determines whether one <see cref="TableId"/> is greater than or equal to another.
    /// </summary>
    public static bool operator >=(TableId left, TableId right) => left.Value >= right.Value;
}
