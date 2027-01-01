// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Internal.Locking;

/// <summary>
/// Releases the read lock that its creator entered.
/// </summary>
internal readonly ref struct ReadScope
{
    private readonly ReaderWriterLockSlim _stateLock;

    public ReadScope(ReaderWriterLockSlim stateLock) => _stateLock = stateLock;

    public void Dispose() => _stateLock.ExitReadLock();
}
