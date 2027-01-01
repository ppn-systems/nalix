// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using Nalix.Database.Abstractions.Exceptions;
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
                "swapWrites={14} ({15:F1}ms), swapReads={16} ({17:F1}ms), indexResident={18}B, walFlushFailure={19}, checkpointFailure={20}, damagedPages={21}",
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
                this.EstimateIndexResidentBytesCore(),
                _walFlushTimer?.LastFailure?.Message ?? "none",
                _checkpointTimer?.LastFailure?.Message ?? "none",
                FormatDamagedPages(this.DamagedPages));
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
            writer.WriteStartArray("damagedPages");
            foreach (DatabaseDamagedPage page in this.DamagedPages)
            {
                writer.WriteStartObject();
                writer.WriteString("table", page.Table);
                if (page.PageId is { } pageId)
                {
                    writer.WriteNumber("page", pageId);
                }
                else
                {
                    writer.WriteNull("page");
                }

                writer.WriteNumber("rows", page.RowCount);
                writer.WriteString("detectedAt", page.DetectedAt);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteNumber("indexResidentBytes", this.EstimateIndexResidentBytesCore());
            writer.WriteStartObject("timers");
            writer.WriteString("walFlushFailure", _walFlushTimer?.LastFailure?.Message);
            writer.WriteString("checkpointFailure", _checkpointTimer?.LastFailure?.Message);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }
        finally
        {
            _stateLock.ExitReadLock();
        }
    }

    private static string FormatDamagedPages(IReadOnlyList<DatabaseDamagedPage> pages)
        => pages.Count == 0
            ? "none"
            : string.Join(
                "; ",
                pages.Select(static page => string.Create(
                    CultureInfo.InvariantCulture,
                    $"{page.Table}/{page.PageId?.ToString(CultureInfo.InvariantCulture) ?? "index"} ({page.RowCount} rows, since {page.DetectedAt:O})")));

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

        this.StopMaintenanceTimers();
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

    /// <summary>
    /// Closes everything after an open that failed, without a checkpoint. The caller must see why the open failed, so a
    /// failure in here is dropped.
    /// </summary>
    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "It would replace the exception that made the open fail.")]
    private void ReleaseAfterFailedOpen()
    {
        Volatile.Write(ref _disposed, 1);
        this.StopMaintenanceTimers();
        try
        {
            lock (_ioGate)
            {
                this.ReleaseResourcesOnDispose();
            }
        }
        catch (Exception)
        {
        }

        _stateLock.Dispose();
    }

    private void WriteCheckpointOnDispose()
    {
        if (!_initialized ||
            _rescue is not null ||
            _undoLog.Failure is not null ||
            !this.Options.CheckpointOnDispose ||
            this.Options.SyncMode == WalSyncMode.Disabled ||
            this.CurrentLsn.Value == 0UL)
        {
            return;
        }

        try
        {
            _ = this.CreateSnapshotCore(this.Options.RetainedSnapshotCount, pruneWalSegments: true);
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
                if (_initialized && _rescue is null)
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
