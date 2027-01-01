// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Internal.Wal;

/// <summary>
/// What a replayed <see cref="WalOperation"/> is read for.
/// </summary>
internal enum WalReplayStep : byte
{
    /// <summary>Applies the only change of a commit.</summary>
    Apply,

    /// <summary>First pass over a commit with several changes: takes the old rows out of the indexes, so that keys can trade places.</summary>
    Prepare,

    /// <summary>Second pass over a commit with several changes: puts the new rows in.</summary>
    Commit,

    /// <summary>Applies a change from behind a gap in the log, as far as the rows that are there allow it.</summary>
    Salvage,
}
