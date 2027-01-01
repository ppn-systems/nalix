// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Globalization;

namespace Nalix.Database.Abstractions.Exceptions;

/// <summary>
/// The exception that is thrown when a block of a <see cref="Attributes.TableEvictionPolicy.Tiered"/> table cannot be read from
/// the snapshot because it is damaged. <see cref="Page"/> tells which rows are affected.
/// </summary>
public sealed class DatabasePageDamagedException : DatabaseCorruptionException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="DatabasePageDamagedException"/> class.
    /// </summary>
    /// <param name="page">The damaged page.</param>
    /// <param name="innerException">The error that the read of the block failed with.</param>
    public DatabasePageDamagedException(DatabaseDamagedPage page, Exception innerException)
        : base(Describe(page), innerException)
        => this.Page = page;

    /// <summary>
    /// Gets the damaged page.
    /// </summary>
    public DatabaseDamagedPage Page { get; }

    private static string Describe(DatabaseDamagedPage page)
    {
        ArgumentNullException.ThrowIfNull(page);
        return page.PageId is { } pageId
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"Page {pageId} of table '{page.Table}' ({page.RowCount} rows, keys '{page.LowestKey}' to '{page.HighestKey}') is damaged: {page.Reason}")
            : $"An index block of table '{page.Table}' is damaged: {page.Reason}";
    }
}
