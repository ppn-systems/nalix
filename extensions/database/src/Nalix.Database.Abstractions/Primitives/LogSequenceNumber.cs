// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Globalization;

namespace Nalix.Database.Abstractions.Primitives;

/// <summary>
/// Represents a monotonically increasing Write-Ahead Log (WAL) sequence number.
/// </summary>
public readonly struct LogSequenceNumber : IEquatable<LogSequenceNumber>, IComparable<LogSequenceNumber>
{
    /// <summary>
    /// Gets the initial zero log sequence number.
    /// </summary>
    public static LogSequenceNumber Zero => new(0UL);

    /// <summary>
    /// Gets the raw unsigned 64-bit log sequence number value.
    /// </summary>
    public ulong Value { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="LogSequenceNumber"/> struct.
    /// </summary>
    /// <param name="value">The raw log sequence number value.</param>
    public LogSequenceNumber(ulong value) => this.Value = value;

    /// <summary>
    /// Returns the next sequential log sequence number.
    /// </summary>
    /// <returns>A <see cref="LogSequenceNumber"/> incremented by one.</returns>
    public LogSequenceNumber Next() => new(this.Value + 1UL);

    /// <inheritdoc/>
    public int CompareTo(LogSequenceNumber other) => this.Value.CompareTo(other.Value);

    /// <inheritdoc/>
    public bool Equals(LogSequenceNumber other) => this.Value == other.Value;

    /// <inheritdoc/>
    public override bool Equals(object? obj) => obj is LogSequenceNumber other && this.Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode() => this.Value.GetHashCode();

    /// <inheritdoc/>
    public override string ToString() => this.Value.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Determines whether two <see cref="LogSequenceNumber"/> instances are equal.
    /// </summary>
    public static bool operator ==(LogSequenceNumber left, LogSequenceNumber right) => left.Equals(right);

    /// <summary>
    /// Determines whether two <see cref="LogSequenceNumber"/> instances are not equal.
    /// </summary>
    public static bool operator !=(LogSequenceNumber left, LogSequenceNumber right) => !left.Equals(right);

    /// <summary>
    /// Determines whether one <see cref="LogSequenceNumber"/> is less than another.
    /// </summary>
    public static bool operator <(LogSequenceNumber left, LogSequenceNumber right) => left.Value < right.Value;

    /// <summary>
    /// Determines whether one <see cref="LogSequenceNumber"/> is less than or equal to another.
    /// </summary>
    public static bool operator <=(LogSequenceNumber left, LogSequenceNumber right) => left.Value <= right.Value;

    /// <summary>
    /// Determines whether one <see cref="LogSequenceNumber"/> is greater than another.
    /// </summary>
    public static bool operator >(LogSequenceNumber left, LogSequenceNumber right) => left.Value > right.Value;

    /// <summary>
    /// Determines whether one <see cref="LogSequenceNumber"/> is greater than or equal to another.
    /// </summary>
    public static bool operator >=(LogSequenceNumber left, LogSequenceNumber right) => left.Value >= right.Value;
}
