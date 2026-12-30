// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Internal.Tables;

namespace Nalix.Database.Internal.Storage;

internal readonly struct TieredPageCandidate(
    ITableStorage table,
    uint pageId,
    long lastAccessSequence,
    long residentBytes)
{
    public readonly ITableStorage Table = table;
    public readonly uint PageId = pageId;
    public readonly long LastAccessSequence = lastAccessSequence;
    public readonly long ResidentBytes = residentBytes;
}
