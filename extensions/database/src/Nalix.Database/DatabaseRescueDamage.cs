// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database;

/// <summary>
/// Describes one damaged region found while opening a store with <see cref="DatabaseDataSourceBuilder.OpenRescue()"/>.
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
    /// for write-ahead log segments this is the start of the first damaged commit frame, counted in the decrypted log for
    /// an encrypted store. <c>0</c> when the position is unknown.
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
    /// <see langword="null"/> when it is not known whether any commit was lost, which happens when the newest log segment
    /// cannot be read at all.
    /// </summary>
    public LogSequenceNumber? FirstLostLsn { get; internal set; }

    /// <summary>
    /// Gets the number of commits that were lost after the last recovered commit, for write-ahead log damage, or
    /// <see langword="null"/> when it is not known. It counts every commit behind the last recovered one: the damaged
    /// commits themselves, the intact ones behind the damage that were deliberately not applied so that the log was not
    /// guessed past it, and commits that changed only ephemeral tables. It is not known when the log does not end with an
    /// intact commit, because then the last commit that existed cannot be told.
    /// </summary>
    public long? LostCommitCount { get; internal set; }
}