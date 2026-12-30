// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Contracts.Replication;

/// <summary>
/// Bounded in-memory ring buffer retaining recent committed <c>ChangeBatchFormat</c> payloads
/// for applications that choose to stream deltas to reconnecting peers.
/// </summary>
public sealed class ReplicationCatchupBuffer
{
    /// <summary>
    /// Represents a retained committed batch in the catch-up ring.
    /// </summary>
    /// <param name="Lsn">The committed <see cref="LogSequenceNumber"/>.</param>
    /// <param name="BatchPayload">The encoded <c>ChangeBatchFormat</c> payload.</param>
    public readonly record struct BufferedCommit(
        LogSequenceNumber Lsn,
        ReadOnlyMemory<byte> BatchPayload);

    private readonly Lock _gate = new();
    private readonly Queue<BufferedCommit> _commits = new();
    private readonly int _maxCommits;
    private LogSequenceNumber _latestLsn;

    /// <summary>
    /// Initializes a new instance of the <see cref="ReplicationCatchupBuffer"/> class.
    /// </summary>
    /// <param name="maxCommits">Maximum number of committed batches retained in memory.</param>
    public ReplicationCatchupBuffer(int maxCommits = 4096)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxCommits, 1);
        _maxCommits = maxCommits;
    }

    /// <summary>
    /// Records a committed binary change batch into the ring buffer.
    /// </summary>
    /// <param name="lsn">The committed <see cref="LogSequenceNumber"/>.</param>
    /// <param name="batchPayload">The encoded <c>ChangeBatchFormat</c> payload.</param>
    public void RecordCommit(LogSequenceNumber lsn, ReadOnlySpan<byte> batchPayload)
    {
        byte[] copy = batchPayload.ToArray();
        lock (_gate)
        {
            if (_commits.Count >= _maxCommits)
            {
                _ = _commits.Dequeue();
            }

            _commits.Enqueue(new BufferedCommit(lsn, copy));
            _latestLsn = lsn;
        }
    }

    /// <summary>
    /// Attempts to retrieve all retained commits strictly newer than <paramref name="resumeFromLsn"/>.
    /// </summary>
    /// <param name="resumeFromLsn">The client's last applied LSN.</param>
    /// <param name="commits">Receives the ordered missed commits.</param>
    /// <returns><see langword="true"/> if the ring still covers <paramref name="resumeFromLsn"/>; otherwise, <see langword="false"/>.</returns>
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
