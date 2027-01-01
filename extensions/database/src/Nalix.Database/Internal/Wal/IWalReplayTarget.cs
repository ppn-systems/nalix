// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Internal.Wal;

/// <summary>
/// Receives the commits that <see cref="WriteAheadLog.ReplayFrom"/> reads from the log.
/// </summary>
internal interface IWalReplayTarget
{
    void Replay(in WalOperation operation, WalReplayStep step);

    /// <summary>Called after all changes of a commit are applied. Salvaged commits are not reported.</summary>
    void CompleteCommit(LogSequenceNumber lsn);
}
