// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Attributes;

/// <summary>
/// Controls whether a table's data pages remain pinned in RAM or can be evicted to disk when cold.
/// </summary>
public enum TableEvictionPolicy : byte
{
    /// <summary>
    /// Always keep all data pages resident in RAM for ultra-low-latency hot state (default).
    /// </summary>
    Pinned = 0,

    /// <summary>
    /// Allow cold data pages to evict to LZ4-compressed swap files on <c>IStorageDevice</c> when exceeding
    /// the configured memory budget, while keeping primary/secondary indexes in RAM.
    /// </summary>
    Tiered = 1
}
