// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database;

/// <summary>
/// Describes one damaged region found while opening a store with <see cref="DatabaseDataSourceBuilder.OpenRescue"/>.
/// </summary>
public sealed class DatabaseRescueDamage
{
    internal DatabaseRescueDamage(DatabaseRescueDamageKind kind, string fileName, long offset, string reason)
    {
        this.Kind = kind;
        this.FileName = fileName;
        this.Offset = offset;
        this.Reason = reason;
    }

    /// <summary>
    /// Gets the kind of file that is damaged.
    /// </summary>
    public DatabaseRescueDamageKind Kind { get; }

    /// <summary>
    /// Gets the name of the damaged file, relative to the store directory.
    /// </summary>
    public string FileName { get; }

    /// <summary>
    /// Gets the byte offset where the damage begins. For snapshots this is the start of the first unreadable chunk;
    /// for write-ahead log segments this is the start of the first damaged commit frame (or, for an encrypted log,
    /// the physical offset of the first record that failed authentication). <c>0</c> when the position is unknown.
    /// </summary>
    public long Offset { get; internal set; }

    /// <summary>
    /// Gets the number of bytes from <see cref="Offset"/> to the end of the file that were not used, when known.
    /// </summary>
    public long? Length { get; internal set; }

    /// <summary>
    /// Gets a human-readable description of the damage.
    /// </summary>
    public string Reason { get; internal set; }

    /// <summary>
    /// Gets the first <see cref="LogSequenceNumber"/> that could not be recovered, for write-ahead log damage.
    /// </summary>
    public LogSequenceNumber? FirstLostLsn { get; internal set; }

    /// <summary>
    /// Gets the number of commits that were lost after the last recovered commit, for write-ahead log damage.
    /// The value counts the damaged commit itself plus every intact commit behind the damage that was deliberately
    /// not applied, so the log was not guessed past the damage. Commits that sit inside an unreadable encrypted
    /// record cannot be counted, so for encrypted stores this is a lower bound.
    /// </summary>
    public long? LostCommitCount { get; internal set; }
}