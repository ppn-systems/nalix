// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Internal.Wal;

internal readonly struct WalIndexEntry(ulong lsn, long byteOffset)
{
    public readonly ulong Lsn = lsn;
    public readonly long ByteOffset = byteOffset;
}
