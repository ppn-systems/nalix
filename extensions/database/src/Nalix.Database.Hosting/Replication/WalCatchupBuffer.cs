// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Contracts.Replication;

namespace Nalix.Database.Hosting.Replication;

/// <summary>
/// Bounded in-memory ring buffer retaining recent committed <see cref="ChangeSetEntry"/> batches
/// so reconnecting clients can resume replication from <c>ResumeFromLsn</c> without re-downloading full snapshots.
/// </summary>
internal sealed class WalCatchupBuffer
{
    internal readonly struct BufferedCommit(
        LogSequenceNumber lsn,
        IReadOnlyList<ChangeSetEntry> entries)
    {
        public readonly LogSequenceNumber Lsn = lsn;
        public readonly IReadOnlyList<ChangeSetEntry> Entries = entries;
    }

    private readonly Lock _gate = new();
    private readonly Queue<BufferedCommit> _commits = new();
    private readonly int _maxCommits;
    private LogSequenceNumber _latestLsn;

    public WalCatchupBuffer(int maxCommits = 4096)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCommits, 1);
        _maxCommits = maxCommits;
    }

    public void RecordCommit(LogSequenceNumber lsn, IReadOnlyList<ChangeSetEntry> entries)
    {
        lock (_gate)
        {
            if (_commits.Count >= _maxCommits)
            {
                _ = _commits.Dequeue();
            }

            _commits.Enqueue(new BufferedCommit(lsn, entries));
            _latestLsn = lsn;
        }
    }

    public bool TryGetCommitsAfter(
        LogSequenceNumber resumeFromLsn,
        out IReadOnlyList<BufferedCommit> commits)
    {
        lock (_gate)
        {
            if (resumeFromLsn == LogSequenceNumber.Zero)
            {
                commits = [];
                return false;
            }

            if (resumeFromLsn >= _latestLsn)
            {
                commits = [];
                return true;
            }

            if (_commits.Count == 0)
            {
                commits = [];
                return false;
            }

            BufferedCommit oldest = _commits.Peek();
            if (resumeFromLsn.Value + 1UL < oldest.Lsn.Value)
            {
                commits = [];
                return false;
            }

            List<BufferedCommit> result = [];
            foreach (BufferedCommit item in _commits)
            {
                if (item.Lsn > resumeFromLsn)
                {
                    result.Add(item);
                }
            }

            commits = result;
            return true;
        }
    }
}
