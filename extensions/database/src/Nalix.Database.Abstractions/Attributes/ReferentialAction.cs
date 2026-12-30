// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Attributes;

/// <summary>
/// Specifies the referential action applied to dependent rows when a principal row is deleted.
/// </summary>
public enum ReferentialAction : byte
{
    /// <summary>
    /// Rejects deleting the principal row while any dependent row references it.
    /// </summary>
    Restrict = 0,

    /// <summary>
    /// Automatically deletes all dependent rows referencing the deleted principal row within the same transaction.
    /// </summary>
    Cascade = 1,

    /// <summary>
    /// Resets the foreign key column on dependent rows to <c>default</c> when the principal row is deleted.
    /// </summary>
    SetDefault = 2
}
