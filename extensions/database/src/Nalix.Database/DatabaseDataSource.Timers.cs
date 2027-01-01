// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Internal.Maintenance;
using Nalix.Database.Options;

namespace Nalix.Database;

public sealed partial class DatabaseDataSource
{
    private MaintenanceTimer? _walFlushTimer;
    private MaintenanceTimer? _checkpointTimer;
    private ulong _checkpointedLsnValue;

    /// <summary>
    /// Starts the timers that <see cref="DatabaseOptions.WalFlushIntervalMs"/> and
    /// <see cref="DatabaseOptions.AutoCheckpointIntervalSeconds"/> ask for, once the store is open.
    /// </summary>
    private void StartMaintenanceTimers()
    {
        if (_rescue is not null || this.Options.SyncMode == WalSyncMode.Disabled)
        {
            return;
        }

        if (this.Options.SyncMode == WalSyncMode.Buffered && this.Options.WalFlushIntervalMs > 0)
        {
            _walFlushTimer = new MaintenanceTimer(
                _timeProvider,
                TimeSpan.FromMilliseconds(this.Options.WalFlushIntervalMs),
                this.FlushWal);
        }

        if (this.Options.AutoCheckpointIntervalSeconds > 0)
        {
            _checkpointTimer = new MaintenanceTimer(
                _timeProvider,
                TimeSpan.FromSeconds(this.Options.AutoCheckpointIntervalSeconds),
                this.CheckpointIfChanged);
        }
    }

    private void StopMaintenanceTimers()
    {
        _walFlushTimer?.Dispose();
        _checkpointTimer?.Dispose();
    }

    private void CheckpointIfChanged()
    {
        // An idle store would otherwise write the same snapshot again at every interval.
        if (!this.IsDisposed && this.CurrentLsn.Value != Volatile.Read(ref _checkpointedLsnValue))
        {
            _ = this.CreateSnapshot(pruneWalSegments: true);
        }
    }
}
