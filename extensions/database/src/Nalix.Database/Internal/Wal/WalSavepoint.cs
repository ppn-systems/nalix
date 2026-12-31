// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Internal.Wal;

internal readonly struct WalSavepoint(
    int segmentCount,
    long activeWriteOffset,
    int bufferedCount,
    LogSequenceNumber activeMaxLsn,
    int activeIndexEntryCount,
    bool activeFileWasOpen)
{
    public readonly int SegmentCount = segmentCount;
    public readonly long ActiveWriteOffset = activeWriteOffset;
    public readonly int BufferedCount = bufferedCount;
    public readonly LogSequenceNumber ActiveMaxLsn = activeMaxLsn;
    public readonly int ActiveIndexEntryCount = activeIndexEntryCount;
    public readonly bool ActiveFileWasOpen = activeFileWasOpen;
}
