// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Schema;

/// <summary>
/// Strongly typed, zero-allocation descriptor for <c>O(1)</c> index lookup by ordinal.
/// </summary>
/// <typeparam name="TRow">The row struct type.</typeparam>
/// <typeparam name="TColumn">The indexed column or composite tuple type.</typeparam>
public readonly struct TableIndexHandle<TRow, TColumn> : IEquatable<TableIndexHandle<TRow, TColumn>>
    where TRow : struct
{
    /// <summary>
    /// Initializes a new instance of the <see cref="TableIndexHandle{TRow, TColumn}"/> struct.
    /// </summary>
    /// <param name="ordinal">The zero-based index ordinal on <typeparamref name="TRow"/>.</param>
    /// <param name="name">The canonical index name.</param>
    /// <param name="isUnique">Whether the index enforces uniqueness.</param>
    /// <param name="isOrdered">Whether the index maintains sorted order.</param>
    public TableIndexHandle(ushort ordinal, string name, bool isUnique, bool isOrdered)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        this.Ordinal = ordinal;
        this.Name = name;
        this.IsUnique = isUnique;
        this.IsOrdered = isOrdered;
    }

    /// <summary>
    /// Gets the zero-based index ordinal within the table's secondary index array.
    /// </summary>
    public ushort Ordinal { get; }

    /// <summary>
    /// Gets the canonical index name.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets a value indicating whether the index enforces uniqueness.
    /// </summary>
    public bool IsUnique { get; }

    /// <summary>
    /// Gets a value indicating whether the index maintains sorted order for range queries.
    /// </summary>
    public bool IsOrdered { get; }

    /// <inheritdoc/>
    public bool Equals(TableIndexHandle<TRow, TColumn> other)
        => this.Ordinal == other.Ordinal
        && string.Equals(this.Name, other.Name, StringComparison.Ordinal)
        && this.IsUnique == other.IsUnique
        && this.IsOrdered == other.IsOrdered;

    /// <inheritdoc/>
    public override bool Equals(object? obj)
        => obj is TableIndexHandle<TRow, TColumn> other && this.Equals(other);

    /// <inheritdoc/>
    public override int GetHashCode()
        => HashCode.Combine(this.Ordinal, this.Name, this.IsUnique, this.IsOrdered);

    /// <summary>
    /// Determines whether two <see cref="TableIndexHandle{TRow, TColumn}"/> values are equal.
    /// </summary>
    /// <param name="left">The left operand.</param>
    /// <param name="right">The right operand.</param>
    /// <returns><see langword="true"/> if equal; otherwise, <see langword="false"/>.</returns>
    public static bool operator ==(TableIndexHandle<TRow, TColumn> left, TableIndexHandle<TRow, TColumn> right)
        => left.Equals(right);

    /// <summary>
    /// Determines whether two <see cref="TableIndexHandle{TRow, TColumn}"/> values are not equal.
    /// </summary>
    /// <param name="left">The left operand.</param>
    /// <param name="right">The right operand.</param>
    /// <returns><see langword="true"/> if different; otherwise, <see langword="false"/>.</returns>
    public static bool operator !=(TableIndexHandle<TRow, TColumn> left, TableIndexHandle<TRow, TColumn> right)
        => !left.Equals(right);
}
