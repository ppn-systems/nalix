// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Globalization;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Rescue;
using Nalix.Database.Internal.Storage;
using Nalix.Database.Internal.Tables;

namespace Nalix.Database.Internal.Snapshots;

/// <summary>
/// Writes and restores point-in-time checksummed, LZ4-compressed database snapshots using 64 KiB streaming chunks,
/// schema evolution, fallback recovery, and snapshot retention pruning.
/// </summary>
internal sealed class SnapshotStore
{
    private readonly IStorageDevice _device;
    private readonly Lock _sourcesGate = new();
    private readonly HashSet<SnapshotPageSource> _liveSources = [];

    public SnapshotStore(IStorageDevice device)
    {
        ArgumentNullException.ThrowIfNull(device);
        _device = device;
    }

    public void WriteSnapshotToTempFile(
        LogSequenceNumber lsn,
        IReadOnlyCollection<ITableStorage> tables,
        bool compress,
        out string tempName,
        out string finalName,
        int schemaVersion)
    {
        ArgumentNullException.ThrowIfNull(tables);

        int persistentCount = 0;
        foreach (ITableStorage table in tables)
        {
            if (!table.Schema.IsEphemeral)
            {
                persistentCount++;
            }
        }

        tempName = string.Format(CultureInfo.InvariantCulture, "snap_{0:D20}.tmp", lsn.Value);
        finalName = FormatFinalName(lsn);

        try
        {
            using IStorageFile file = _device.OpenFile(tempName, writable: true, truncate: true);
            using SnapshotChunkWriter writer = new(file, lsn, persistentCount, compress, schemaVersion);

            foreach (ITableStorage table in tables)
            {
                if (table.Schema.IsEphemeral)
                {
                    continue;
                }

                table.WriteSnapshotStream(writer);
            }

            writer.Finish();
        }
        catch
        {
            ClearPendingPages(tables);
            _device.DeleteFile(tempName);
            throw;
        }
    }

    /// <summary>
    /// Atomically commits the temp snapshot, repoints Tiered pages of <paramref name="tablesToRebase"/> at their blocks in
    /// the committed file (so the previous snapshot is no longer referenced), then prunes superseded snapshots.
    /// </summary>
    /// <param name="tempName">The completed temp snapshot.</param>
    /// <param name="finalName">The final snapshot name.</param>
    /// <param name="retainedSnapshotCount">How many newest snapshots to keep.</param>
    /// <param name="tablesToRebase">The tables written to the snapshot, or <see langword="null"/> when no page may be repointed (shutdown).</param>
    /// <param name="withWriteLock">Optional lock scope that acquires the engine write lock while repointing tables.</param>
    /// <param name="replacePinnedFinal">
    /// Whether to suspend open page sources and atomically replace <paramref name="finalName"/> under
    /// <paramref name="withWriteLock"/> even when it is already pinned (for example when upgrading disk indexes at the same LSN).
    /// </param>
    /// <param name="purge">
    /// Whether the previous content must be gone afterwards. It is then an error when the committed snapshot cannot be opened for
    /// the pages, or when an old file cannot be deleted.
    /// </param>
    public LogSequenceNumber CommitTempSnapshot(
        string tempName,
        string finalName,
        int retainedSnapshotCount,
        IReadOnlyCollection<ITableStorage>? tablesToRebase = null,
        Action<Action>? withWriteLock = null,
        bool replacePinnedFinal = false,
        bool purge = false)
    {
        if (this.IsReferencedByPages(finalName))
        {
            if (replacePinnedFinal && tablesToRebase is not null && withWriteLock is not null)
            {
                this.ReplacePinnedFinalSnapshot(tempName, finalName, tablesToRebase, withWriteLock);
                return this.PruneSnapshots(retainedSnapshotCount, purge);
            }

            if (_device.FileExists(tempName))
            {
                _device.DeleteFile(tempName);
            }

            ClearPendingPages(tablesToRebase);
            return this.PruneSnapshots(retainedSnapshotCount, purge);
        }

        try
        {
            _device.MoveFile(tempName, finalName, overwrite: true);
        }
        catch
        {
            ClearPendingPages(tablesToRebase);
            throw;
        }

        if (tablesToRebase is not null)
        {
            this.RebaseTables(finalName, tablesToRebase, withWriteLock, requireRebase: purge);
        }

        return this.PruneSnapshots(retainedSnapshotCount, purge);
    }

    /// <summary>Deletes what failed checkpoints left behind because it could not be deleted at once. Not while one is running.</summary>
    public void DeleteUnfinishedSnapshots()
    {
        foreach (string name in _device.ListFiles())
        {
            if (IsUnfinished(name))
            {
                _device.DeleteFile(name);
            }
        }
    }

    /// <summary>Closes the handles of all page sources while their files are replaced; the next read reopens them.</summary>
    public void SuspendOpenPageSources()
    {
        List<SnapshotPageSource>? snapshot = this.SnapshotLiveSources();
        if (snapshot is null)
        {
            return;
        }

        for (int i = 0; i < snapshot.Count; i++)
        {
            snapshot[i].Suspend();
        }
    }

    private List<SnapshotPageSource>? SnapshotLiveSources()
    {
        lock (_sourcesGate)
        {
            return _liveSources.Count == 0 ? null : [.. _liveSources];
        }
    }

    private static bool IsUnfinished(string name)
        => name.StartsWith("snap_", StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.Ordinal);

    private static string FormatFinalName(LogSequenceNumber lsn)
        => string.Format(CultureInfo.InvariantCulture, "snap_{0:D20}.dat", lsn.Value);

    private static void ClearPendingPages(IReadOnlyCollection<ITableStorage>? tables)
    {
        if (tables is null)
        {
            return;
        }

        foreach (ITableStorage table in tables)
        {
            table.ClearPendingSnapshotPages();
        }
    }

    private static void AdoptPendingPages(SnapshotPageSource source, IReadOnlyCollection<ITableStorage> tables)
    {
        foreach (ITableStorage table in tables)
        {
            if (table.HasPendingSnapshotPages)
            {
                table.AdoptCommittedSnapshot(source);
            }
        }
    }

    private void ReplacePinnedFinalSnapshot(
        string tempName,
        string finalName,
        IReadOnlyCollection<ITableStorage> tables,
        Action<Action> withWriteLock)
    {
        withWriteLock(() =>
        {
            foreach (ITableStorage table in tables)
            {
                if (table.HasPendingSnapshotPages && !table.CanAdoptPendingSnapshotPages)
                {
                    if (_device.FileExists(tempName))
                    {
                        _device.DeleteFile(tempName);
                    }

                    ClearPendingPages(tables);
                    return;
                }
            }

            // Open the new file before it replaces the old one: once it is in place, the pages must not stay on a source whose
            // offsets belong to the old file, so nothing may fail between the move and the adoption.
            SnapshotPageSource? source = null;
            try
            {
                source = this.OpenPageSource(tempName, finalName);
                this.SuspendOpenPageSources();
                _device.MoveFile(tempName, finalName, overwrite: true);
                AdoptPendingPages(source, tables);
            }
            catch
            {
                ClearPendingPages(tables);
                throw;
            }
            finally
            {
                source?.Release();
            }
        });
    }

    private void RebaseTables(string finalName, IReadOnlyCollection<ITableStorage> tables, Action<Action>? withWriteLock, bool requireRebase)
    {
        bool any = false;
        foreach (ITableStorage table in tables)
        {
            if (table.HasPendingSnapshotPages)
            {
                any = true;
                break;
            }
        }

        if (!any)
        {
            return;
        }

        SnapshotPageSource source;
        try
        {
            source = this.OpenPageSource(finalName, finalName);
        }
        catch (IOException)
        {
            // The snapshot is committed; pages keep pointing at the previous file (still pinned) until the next checkpoint.
            ClearPendingPages(tables);
            if (requireRebase)
            {
                throw;
            }

            return;
        }

        try
        {
            if (withWriteLock is not null)
            {
                withWriteLock(() => AdoptPendingPages(source, tables));
            }
            else
            {
                AdoptPendingPages(source, tables);
            }
        }
        finally
        {
            source.Release();
        }
    }

    private SnapshotPageSource OpenPageSource(string currentName, string fileName)
    {
        IStorageFile file = _device.OpenFile(currentName, writable: false);
        SnapshotPageSource source;
        try
        {
            source = new SnapshotPageSource(_device, fileName, file, this.OnPageSourceClosed);
        }
        catch
        {
            file.Dispose();
            throw;
        }

        lock (_sourcesGate)
        {
            _ = _liveSources.Add(source);
        }

        return source;
    }

    private void OnPageSourceClosed(SnapshotPageSource source)
    {
        lock (_sourcesGate)
        {
            _ = _liveSources.Remove(source);
        }
    }

    public bool IsReferencedByPages(string fileName)
    {
        lock (_sourcesGate)
        {
            foreach (SnapshotPageSource source in _liveSources)
            {
                if (string.Equals(source.FileName, fileName, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
    }

    public bool HasPinnedSnapshotAt(LogSequenceNumber lsn)
    {
        string finalName = FormatFinalName(lsn);
        return this.IsReferencedByPages(finalName) && _device.FileExists(finalName);
    }

    /// <summary>
    /// Deletes all but the newest snapshots, and what unfinished checkpoints left behind.
    /// </summary>
    /// <param name="retainedCount">How many newest snapshots to keep.</param>
    /// <param name="purge">
    /// Whether a file that cannot be deleted is an error. Otherwise it stays, and the next checkpoint tries again.
    /// </param>
    /// <returns>The LSN of the oldest snapshot to keep.</returns>
    public LogSequenceNumber PruneSnapshots(int retainedCount, bool purge)
    {
        if (purge)
        {
            this.DeleteUnfinishedSnapshots();
        }

        List<(ulong Lsn, string FileName)> candidates = this.DiscoverSnapshots(deleteTemps: true);
        if (candidates.Count == 0)
        {
            return LogSequenceNumber.Zero;
        }

        int keepCount = retainedCount < 1 ? candidates.Count : Math.Min(retainedCount, candidates.Count);
        for (int i = keepCount; i < candidates.Count; i++)
        {
            // A snapshot that evicted pages are still read from stays until a newer checkpoint has repointed them.
            if (this.IsReferencedByPages(candidates[i].FileName))
            {
                continue;
            }

            if (purge)
            {
                _device.DeleteFile(candidates[i].FileName);
            }
            else
            {
                _ = StorageFileIO.TryDeleteFile(_device, candidates[i].FileName);
            }
        }

        return new LogSequenceNumber(candidates[keepCount - 1].Lsn);
    }

    /// <summary>
    /// Gets the LSN of the newest snapshot file that the last load found, even if it could not be read: every commit up to it
    /// was on the disk.
    /// </summary>
    public LogSequenceNumber NewestLsn { get; private set; }

    public bool TryLoadLatestValidSnapshot(
        Dictionary<TableId, ITableStorage> tables,
        LogSequenceNumber minFallbackWalBaseLsn,
        bool allowAutomaticSchemaUpgrade,
        int currentSchemaVersion,
        out LogSequenceNumber snapshotLsn,
        bool verifyTieredPagesOnOpen = true,
        RescueRecorder? rescue = null)
    {
        ArgumentNullException.ThrowIfNull(tables);

        List<(ulong Lsn, string FileName)> candidates = this.DiscoverSnapshots(deleteTemps: rescue is null);
        if (candidates.Count == 0)
        {
            snapshotLsn = LogSequenceNumber.Zero;
            return false;
        }

        this.NewestLsn = new LogSequenceNumber(candidates[0].Lsn);
        DatabaseException? primaryFailure = null;
        List<(string FileName, string Reason)> skipped = [];
        for (int i = 0; i < candidates.Count; i++)
        {
            (ulong candidateLsn, string fileName) = candidates[i];
            if (i > 0)
            {
                bool walCoversCandidate = minFallbackWalBaseLsn.Value > 0UL &&
                                          minFallbackWalBaseLsn.Value <= candidateLsn + 1UL;
                if (!walCoversCandidate)
                {
                    if (rescue is not null)
                    {
                        break;
                    }

                    throw primaryFailure!;
                }
            }

            try
            {
                snapshotLsn = this.LoadSingleSnapshot(
                    fileName,
                    tables,
                    allowAutomaticSchemaUpgrade,
                    currentSchemaVersion,
                    verifyTieredPagesOnOpen: rescue is not null || verifyTieredPagesOnOpen);
                if (rescue is not null)
                {
                    rescue.UseSnapshot(fileName, snapshotLsn);
                    RecordSkippedSnapshots(rescue, skipped);
                }

                return true;
            }
            catch (DatabaseException ex) when (rescue is not null
                ? RescueRecorder.IsPassedOver(ex)
                : i < candidates.Count - 1 && RescueRecorder.IsDamage(ex))
            {
                primaryFailure ??= ex;
                skipped.Add((fileName, ex.Message));
            }
        }

        if (rescue is not null)
        {
            return this.TryRescueDamagedSnapshot(
                candidates[0].FileName,
                skipped,
                tables,
                minFallbackWalBaseLsn,
                allowAutomaticSchemaUpgrade,
                currentSchemaVersion,
                rescue,
                out snapshotLsn);
        }

        throw primaryFailure ?? new DatabaseCorruptionException("Failed to load any valid snapshot.");
    }

    private static void RecordSkippedSnapshots(RescueRecorder rescue, List<(string FileName, string Reason)> skipped)
    {
        for (int i = 0; i < skipped.Count; i++)
        {
            rescue.RecordSnapshotDamage(skipped[i].FileName, 0L, null, skipped[i].Reason);
        }
    }

    private bool TryRescueDamagedSnapshot(
        string newestFileName,
        List<(string FileName, string Reason)> skipped,
        Dictionary<TableId, ITableStorage> tables,
        LogSequenceNumber minFallbackWalBaseLsn,
        bool allowAutomaticSchemaUpgrade,
        int currentSchemaVersion,
        RescueRecorder rescue,
        out LogSequenceNumber snapshotLsn)
    {
        snapshotLsn = LogSequenceNumber.Zero;
        if (minFallbackWalBaseLsn.Value == 1UL)
        {
            // The log still covers the whole history, so it rebuilds everything the damaged snapshot held.
            foreach (ITableStorage table in tables.Values)
            {
                table.ClearAll();
            }

            RecordSkippedSnapshots(rescue, skipped);
            return false;
        }

        try
        {
            snapshotLsn = this.LoadSingleSnapshot(
                newestFileName,
                tables,
                allowAutomaticSchemaUpgrade,
                currentSchemaVersion,
                verifyTieredPagesOnOpen: true,
                rescue);
            if (!rescue.HasSnapshotDamages && skipped.Count > 0)
            {
                RecordSkippedSnapshots(rescue, skipped);
            }

            rescue.UseSnapshot(newestFileName, snapshotLsn);
            return true;
        }
        catch (DatabaseException ex) when (RescueRecorder.IsPassedOver(ex))
        {
            // Neither the header nor its copy is readable: nothing can be taken from this snapshot.
            rescue.RecordSnapshotDamage(newestFileName, 0L, null, ex.Message);
            snapshotLsn = LogSequenceNumber.Zero;
            return false;
        }
    }

    private LogSequenceNumber LoadSingleSnapshot(
        string fileName,
        Dictionary<TableId, ITableStorage> tables,
        bool allowAutomaticSchemaUpgrade,
        int currentSchemaVersion,
        bool verifyTieredPagesOnOpen = true,
        RescueRecorder? partialRescue = null)
    {
        foreach (ITableStorage table in tables.Values)
        {
            table.ClearAll();
        }

        partialRescue?.ResetSnapshotProgress();

        try
        {
            using IStorageFile file = _device.OpenFile(fileName, writable: false);
            SnapshotDirectory? directory = partialRescue is null ? null : TryReadDirectory(file);
            using SnapshotChunkReader reader = new(file, fileName, () => this.OpenPageSource(fileName, fileName), directory);

            if (!string.Equals(fileName, FormatFinalName(reader.Lsn), StringComparison.Ordinal))
            {
                throw new DatabaseCorruptionException($"Snapshot '{fileName}' header LSN does not match its file name.");
            }

            if (reader.SchemaVersion > currentSchemaVersion)
            {
                // The header is only covered by the checksum chain of the whole file: a damaged field is not a newer schema.
                // The copy of it in the directory has a checksum of its own.
                if (!reader.CanSkipDamage)
                {
                    reader.VerifyChain();
                }

                throw new DatabaseSchemaMismatchException(
                    $"Snapshot '{fileName}' was written by schema version {reader.SchemaVersion}, which is newer than the current application schema version {currentSchemaVersion}.");
            }

            ITableStorage? current = null;
            try
            {
                for (int t = 0; t < reader.PersistentTableCount; t++)
                {
                    if (reader.CanSkipDamage)
                    {
                        reader.BeginTable(t);
                    }

                    TableId tableId = new(reader.ReadUInt32());
                    uint schemaHash = reader.ReadUInt32();
                    ulong nextAutoInc = reader.ReadUInt64();
                    int rowCount = reader.ReadInt32();
                    int columnCount = reader.ReadInt32();

                    if (rowCount < 0 || columnCount < 0)
                    {
                        throw new DatabaseCorruptionException($"Snapshot '{fileName}' contains negative table metadata counts.");
                    }

                    ColumnSchema[] savedColumns = new ColumnSchema[columnCount];
                    for (int c = 0; c < columnCount; c++)
                    {
                        ushort colOrdinal = reader.ReadUInt16();
                        ColumnDataType colType = (ColumnDataType)reader.ReadByte();
                        bool isKey = reader.ReadByte() != 0;
                        byte flags = reader.ReadByte();
                        bool isAutoInc = (flags & 1) != 0;
                        bool isNullable = (flags & 2) != 0;
                        string colName = reader.ReadString();
                        savedColumns[c] = new ColumnSchema(colOrdinal, colName, colType, isKey, isAutoInc, isNullable);
                    }

                    if (tables.TryGetValue(tableId, out ITableStorage? container))
                    {
                        current = container;
                        partialRescue?.NoteSnapshotTableExpected(tableId, rowCount);
                        if (container.Schema.SchemaHash == schemaHash)
                        {
                            container.ReadSnapshotStream(reader, rowCount, nextAutoInc, verifyTieredPagesOnOpen, partialRescue);
                        }
                        else if (allowAutomaticSchemaUpgrade)
                        {
                            container.ReadSnapshotStreamCompatible(reader, rowCount, nextAutoInc, savedColumns, verifyTieredPagesOnOpen, partialRescue);
                        }
                        else
                        {
                            throw new DatabaseSchemaMismatchException(
                                $"Snapshot '{fileName}' schema mismatch for table '{container.Schema.Name}' " +
                                $"(expected 0x{container.Schema.SchemaHash:X8}, found 0x{schemaHash:X8}).");
                        }

                        partialRescue?.NoteSnapshotTableLoaded(tableId, container.Count);
                    }
                    else
                    {
                        throw new DatabaseSchemaMismatchException(
                            $"Snapshot '{fileName}' contains unregistered table 0x{tableId.Value:X8}.");
                    }
                }

                if (!reader.CanSkipDamage)
                {
                    reader.VerifyEof();
                }
            }
            catch (Exception ex) when (partialRescue is not null && RescueRecorder.IsDamage(ex))
            {
                // Rows read from the intact chunks before the damage stay. Without a directory nothing behind it can be framed again.
                if (current is not null)
                {
                    partialRescue.NoteSnapshotTableLoaded(current.Schema.Id, current.Count);
                }

                partialRescue.RecordSnapshotDamage(
                    fileName,
                    reader.CurrentChunkOffset,
                    Math.Max(0L, file.Length - reader.CurrentChunkOffset),
                    ex.Message);
            }

            return reader.Lsn;
        }
        catch
        {
            foreach (ITableStorage table in tables.Values)
            {
                table.ClearAll();
            }

            throw;
        }
    }

    private static SnapshotDirectory? TryReadDirectory(IStorageFile file)
    {
        try
        {
            return SnapshotDirectory.TryRead(file);
        }
        catch (Exception ex) when (RescueRecorder.IsDamage(ex))
        {
            return null;
        }
    }

    private List<(ulong Lsn, string FileName)> DiscoverSnapshots(bool deleteTemps)
    {
        IReadOnlyList<string> files = _device.ListFiles();
        List<(ulong Lsn, string FileName)> candidates = [];

        for (int i = 0; i < files.Count; i++)
        {
            string name = files[i];
            if (deleteTemps && IsUnfinished(name))
            {
                _ = StorageFileIO.TryDeleteFile(_device, name);
                continue;
            }

            if (name.StartsWith("snap_", StringComparison.Ordinal) &&
                name.EndsWith(".dat", StringComparison.Ordinal) &&
                name.Length == 29 &&
                ulong.TryParse(name.AsSpan(5, 20), NumberStyles.None, CultureInfo.InvariantCulture, out ulong lsnVal))
            {
                candidates.Add((lsnVal, name));
            }
        }

        candidates.Sort(static (a, b) => b.Lsn.CompareTo(a.Lsn));
        return candidates;
    }
}