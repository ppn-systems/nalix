// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Primitives;

/// <summary>
/// Specifies the storage residency policy for a database table's pages and blobs.
/// </summary>
public enum TableCachePolicy : byte
{
    /// <summary>
    /// All pages and blobs of the table must remain resident in memory.
    /// </summary>
    InMemory = 0,

    /// <summary>
    /// Cold pages may be evicted to disk and faulted back in on demand.
    /// </summary>
    TieredDisk = 1
}
