// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Exceptions;

/// <summary>
/// Describes a block of a <see cref="Attributes.TableEvictionPolicy.Tiered"/> table that can no longer be read from the snapshot.
/// </summary>
public sealed record DatabaseDamagedPage
{
    /// <summary>
    /// Gets the name of the table.
    /// </summary>
    public required string Table { get; init; }

    /// <summary>
    /// Gets the id of the page, or <see langword="null"/> when the block belongs to an index of the table. Such a block holds no
    /// row, and the index can be built again without loss.
    /// </summary>
    public required uint? PageId { get; init; }

    /// <summary>
    /// Gets the number of rows on the page.
    /// </summary>
    public int RowCount { get; init; }

    /// <summary>
    /// Gets the lowest primary key on the page, or <see langword="null"/> when it is not known.
    /// </summary>
    /// <remarks>Rows with a key between the lowest and the highest one can also be on other, intact pages.</remarks>
    public object? LowestKey { get; init; }

    /// <summary>
    /// Gets the highest primary key on the page, or <see langword="null"/> when it is not known.
    /// </summary>
    public object? HighestKey { get; init; }

    /// <summary>
    /// Gets the time at which the damage was first noticed. It is kept over a restart.
    /// </summary>
    public required DateTimeOffset DetectedAt { get; init; }

    /// <summary>
    /// Gets a human-readable description of the damage.
    /// </summary>
    public required string Reason { get; init; }
}
