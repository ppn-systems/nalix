// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Globalization;
using System.Text.Json;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Options;

namespace Nalix.Database;

public sealed partial class DatabaseDataSource
{
    /// <inheritdoc/>
    public string GenerateReport()
    {
        ObjectDisposedException.ThrowIf(this.IsDisposed, this);

        _stateLock.EnterReadLock();
        try
        {
            long totalRows = 0L;
            for (int i = 0; i < _orderedTables.Length; i++)
            {
                totalRows += _orderedTables[i].Count;
            }

            return string.Format(
                CultureInfo.InvariantCulture,
                "DatabaseDataSource: lsn={0}, tables={1}, rows={2}, commits={3}, rollbacks={4}, walBuffered={5}B, sync={6}, encrypted={7}, " +
                "open={8:F1}ms (snapshot={9:F1}ms, wal={10:F1}ms, evict={11:F1}ms), tieredResident={12}B, evictedPages={13}, " +
                "swapWrites={14} ({15:F1}ms), swapReads={16} ({17:F1}ms), indexResident={18}B",
                _currentLsn.Value,
                _orderedTables.Length,
                totalRows,
                Volatile.Read(ref _committedTransactionCount),
                Volatile.Read(ref _rolledBackTransactionCount),
                _wal.BufferedBytes,
                this.Options.SyncMode,
                this.IsEncrypted,
                _openTotalTime.TotalMilliseconds,
                _openSnapshotLoadTime.TotalMilliseconds,
                _openWalReplayTime.TotalMilliseconds,
                _openTieredEvictTime.TotalMilliseconds,
                _tieredManager.ResidentBytes,
                _tieredManager.EvictedPageCount,
                _tieredManager.SwapWriteCount,
                _tieredManager.SwapWriteTime.TotalMilliseconds,
                _tieredManager.SwapReadCount,
                _tieredManager.SwapReadTime.TotalMilliseconds,
                this.EstimateIndexResidentBytesCore());
        }
        finally
        {
            _stateLock.ExitReadLock();
        }
    }

    /// <inheritdoc/>
    public void WriteReportData(Utf8JsonWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ObjectDisposedException.ThrowIf(this.IsDisposed, this);

        _stateLock.EnterReadLock();
        try
        {
            long totalRows = 0L;
            for (int i = 0; i < _orderedTables.Length; i++)
            {
                totalRows += _orderedTables[i].Count;
            }

            writer.WriteStartObject();
            writer.WriteNumber("currentLsn", _currentLsn.Value);
            writer.WriteNumber("tableCount", _orderedTables.Length);
            writer.WriteNumber("totalRows", totalRows);
            writer.WriteNumber("committedTransactions", Volatile.Read(ref _committedTransactionCount));
            writer.WriteNumber("rolledBackTransactions", Volatile.Read(ref _rolledBackTransactionCount));
            writer.WriteNumber("walBufferedBytes", _wal.BufferedBytes);
            writer.WriteString("syncMode", this.Options.SyncMode.ToString());
            writer.WriteBoolean("isEncrypted", this.IsEncrypted);
            writer.WriteStartObject("open");
            writer.WriteNumber("totalMs", _openTotalTime.TotalMilliseconds);
            writer.WriteNumber("snapshotLoadMs", _openSnapshotLoadTime.TotalMilliseconds);
            writer.WriteNumber("walReplayMs", _openWalReplayTime.TotalMilliseconds);
            writer.WriteNumber("tieredEvictMs", _openTieredEvictTime.TotalMilliseconds);
            writer.WriteEndObject();
            writer.WriteStartObject("tiered");
            writer.WriteNumber("residentBytes", _tieredManager.ResidentBytes);
            writer.WriteNumber("evictedPages", _tieredManager.EvictedPageCount);
            writer.WriteNumber("swapWrites", _tieredManager.SwapWriteCount);
            writer.WriteNumber("swapWriteMs", _tieredManager.SwapWriteTime.TotalMilliseconds);
            writer.WriteNumber("swapReads", _tieredManager.SwapReadCount);
            writer.WriteNumber("swapReadMs", _tieredManager.SwapReadTime.TotalMilliseconds);
            writer.WriteEndObject();
            writer.WriteNumber("indexResidentBytes", this.EstimateIndexResidentBytesCore());
            writer.WriteEndObject();
        }
        finally
        {
            _stateLock.ExitReadLock();
        }
    }

    private long EstimateIndexResidentBytesCore()
    {
        long bytes = 0L;
        for (int i = 0; i < _orderedTables.Length; i++)
        {
            bytes += _orderedTables[i].EstimateIndexResidentBytes();
        }

        return bytes;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            lock (_ioGate)
            {
                try
                {
                    this.WriteCheckpointOnDispose();
                }
                finally
                {
                    // Any checkpoint failure still surfaces to the caller, but the tables, WAL, device and
                    // directory lock are always released so the directory can be opened again.
                    this.ReleaseResourcesOnDispose();
                }
            }
        }
        finally
        {
            _stateLock.Dispose();
        }
    }

    private void WriteCheckpointOnDispose()
    {
        if (!_initialized ||
            _rescue is not null ||
            !this.Options.CheckpointOnDispose ||
            this.Options.SyncMode == WalSyncMode.Disabled ||
            _currentLsn.Value == 0UL)
        {
            return;
        }

        try
        {
            _wal.Flush(flushToDisk: true);
            string tempName = string.Empty;
            string finalName = string.Empty;
            bool skipWrite;
            bool replacePinnedFinal;
            _stateLock.EnterReadLock();
            try
            {
                bool alreadyPinned = _snapshots.HasPinnedSnapshotAt(_currentLsn);
                bool needsUpgrade = this.AnyTableNeedsDiskIndexUpgrade();
                skipWrite = alreadyPinned && !needsUpgrade;
                replacePinnedFinal = alreadyPinned && needsUpgrade;
                if (!skipWrite)
                {
                    _snapshots.WriteSnapshotToTempFile(
                        _currentLsn,
                        _orderedTables,
                        this.Options.CompressSnapshots,
                        out tempName,
                        out finalName,
                        this.Options.SchemaVersion);
                }
            }
            finally
            {
                _stateLock.ExitReadLock();
            }

            LogSequenceNumber oldestRetainedLsn = skipWrite
                ? _snapshots.PruneSnapshots(this.Options.RetainedSnapshotCount)
                : _snapshots.CommitTempSnapshot(
                    tempName,
                    finalName,
                    this.Options.RetainedSnapshotCount,
                    _orderedTables,
                    this.RunUnderWriteLock,
                    replacePinnedFinal);
            _wal.SealActiveSegmentIfAtOrBefore(_currentLsn);
            _ = _wal.PruneSegmentsBefore(oldestRetainedLsn);
        }
        catch (IOException)
        {
            // Best-effort checkpoint on Dispose.
        }
    }

    private void ReleaseResourcesOnDispose()
    {
        _stateLock.EnterWriteLock();
        try
        {
            try
            {
                for (int i = 0; i < _orderedTables.Length; i++)
                {
                    _orderedTables[i].Dispose();
                }

                _tables.Clear();
                _wal.Dispose();
                if (_rescue is null)
                {
                    _tieredManager.PurgeSwapFiles();
                    this.Files.CleanTempSpools();
                }
            }
            finally
            {
                try
                {
                    if (_ownsStorageDevice)
                    {
                        _storageDevice.Dispose();
                    }
                }
                finally
                {
                    _directoryLock?.Dispose();
                }
            }
        }
        finally
        {
            _stateLock.ExitWriteLock();
        }
    }

    /// <inheritdoc/>
    public ValueTask DisposeAsync()
    {
        this.Dispose();
        return ValueTask.CompletedTask;
    }
}
