// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Diagnostics;
using Nalix.Environment.Time;
using Nalix.Framework.Injection;
using Nalix.Framework.Options;
using Nalix.Framework.Tasks;
using Nalix.Network.Internal.Transport;

namespace Nalix.Network.RateLimiting;

public sealed partial class ConnectionGuard
{
    #region Initialization

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void INITIALIZE_METRICS()
    {
        _totalRejections = 0;
        _totalCleanedEntries = 0;
        _totalConnectionAttempts = 0;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void SCHEDULE_CLEANUP_JOB()
    {
        TaskManager taskManager = InstanceManager.Instance.GetOrCreateInstance<TaskManager>();

        _cleanupJob = InstanceManager.Instance.GetOrCreateInstance<TaskManager>().ScheduleRecurring(
            name: TaskNaming.Recurring.CleanupJobId(RecurringName, this.GetHashCode()),
            interval: _cleanupInterval,
            work: _ =>
            {
                this.RUN_CLEANUP_ONCE();
                return ValueTask.CompletedTask;
            },
            options: new RecurringOptions
            {
                NonReentrant = true,
                Tag = TaskNaming.Tags.Service,
                BackoffCap = TimeSpan.FromSeconds(15),
                Jitter = TimeSpan.FromMilliseconds(250),
                ExecutionTimeout = TimeSpan.FromSeconds(2)
            }
        );

        if (_banRepository.IsEnabled)
        {
            _saveJob = InstanceManager.Instance.GetOrCreateInstance<TaskManager>().ScheduleRecurring(
                name: TaskNaming.Recurring.CleanupJobId(RecurringName + ".save", this.GetHashCode()),
                interval: _banRepository.AutoSaveInterval,
                work: _ =>
                {
                    _banRepository.Save(_map);
                    return ValueTask.CompletedTask;
                },
                options: new RecurringOptions
                {
                    NonReentrant = true,
                    Tag = TaskNaming.Tags.Service,
                    ExecutionTimeout = TimeSpan.FromSeconds(10)
                }
            );
        }

        _ewmaJob = InstanceManager.Instance.GetOrCreateInstance<TaskManager>().ScheduleRecurring(
            name: TaskNaming.Recurring.CleanupJobId(RecurringName + ".ewma", this.GetHashCode()),
            interval: TimeSpan.FromSeconds(1),
            work: _ =>
            {
                _rateMeter.Update(ref _totalConnectionAttempts);
                return ValueTask.CompletedTask;
            },
            options: new RecurringOptions
            {
                NonReentrant = true,
                Tag = TaskNaming.Tags.Service,
                ExecutionTimeout = TimeSpan.FromSeconds(1)
            }
        );
    }

    #endregion Initialization

    #region Cleanup

    [StackTraceHidden]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void RUN_CLEANUP_ONCE()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            DateTime cutoff = Clock.NowUtc() - _inactivityThreshold;
            int scanned = 0;
            int removed = 0;

            int maxCleanupKeys = _config.MaxCleanupKeysPerRun > 0
                ? _config.MaxCleanupKeysPerRun
                : Math.Max(1000, _map.Count / 4);

            List<SocketEndpoint> keysToRemove = new(Math.Min(maxCleanupKeys, _map.Count));

            // The limit is on entries removed per run (see ConnectionQuotaOptions.MaxCleanupKeysPerRun), not on entries
            // looked at: every run starts from the beginning of the map, so stopping after N entries looked at would
            // keep re-checking the same live or banned entries and never reach the stale ones behind them.
            foreach (KeyValuePair<SocketEndpoint, ConnectionLimitEntry> kvp in _map)
            {
                if (keysToRemove.Count >= maxCleanupKeys)
                {
                    break;
                }

                scanned++;

                bool lockTaken = false;
                bool shouldRemove = false;

                try
                {
                    kvp.Value.SpinLock.Enter(ref lockTaken);
                    shouldRemove = SHOULD_REMOVE_ENTRY(kvp.Value, cutoff, _banCountDecayWindowTicks);
                }
                finally
                {
                    if (lockTaken)
                    {
                        kvp.Value.SpinLock.Exit();
                    }
                }

                if (shouldRemove)
                {
                    keysToRemove.Add(kvp.Key);
                }
            }

            // Remove in separate pass to avoid holding locks
            foreach (SocketEndpoint key in keysToRemove)
            {
                if (_map.TryGetValue(key, out ConnectionLimitEntry? entry) && entry is not null)
                {
                    bool lockTaken = false;
                    bool canRemove = false;
                    try
                    {
                        entry.SpinLock.Enter(ref lockTaken);
                        // Double check under lock to prevent TOCTOU. An entry already evicted may have been
                        // replaced under the same key by one with live connections, which must stay.
                        if (!entry.IsRemoved && SHOULD_REMOVE_ENTRY(entry, cutoff, _banCountDecayWindowTicks))
                        {
                            entry.IsRemoved = true;
                            canRemove = true;
                        }
                    }
                    finally
                    {
                        if (lockTaken)
                        {
                            entry.SpinLock.Exit();
                        }
                    }

                    if (canRemove)
                    {
                        if (_map.TryRemove(new KeyValuePair<SocketEndpoint, ConnectionLimitEntry>(key, entry)))
                        {
                            // Clear queue without lock since no one else can acquire it
                            entry.RecentConnectionTimestamps.Clear();
                            removed++;
                        }
                    }
                }
            }

            int subnetRemoved = _subnetQuota.RemoveIdle(Clock.NowUtc().Ticks);

            _ = Interlocked.Add(ref _totalCleanedEntries, removed);

            if (removed > 0 || subnetRemoved > 0)
            {
                if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Debug))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Debug, new DiagnosticLog("NW.ConnectionGuard:Internal", $"cleanup-scanned scanned={scanned} removed={removed} subnet-removed={subnetRemoved} map-count={_map.Count}"));
                }
            }

            this.CORRECT_GLOBAL_COUNTER_DRIFT();
        }
#pragma warning disable NALIX073 // Keep the cleanup job alive: without it the guard's maps grow without bound.
        catch (Exception ex) when (ex is not ObjectDisposedException)
#pragma warning restore NALIX073
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.LoopFaulted))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Internal.LoopFaulted, new DiagnosticLog("NW.ConnectionGuard:Internal", "cleanup-error", ex));
            }
        }
    }

    private void CORRECT_GLOBAL_COUNTER_DRIFT()
    {
        if (_maxGlobalConnections <= -1)
        {
            return;
        }

        int actualTotal = 0;
        foreach (KeyValuePair<SocketEndpoint, ConnectionLimitEntry> kvp in _map)
        {
            bool lockTaken = false;
            try
            {
                kvp.Value.SpinLock.Enter(ref lockTaken);
                actualTotal += kvp.Value.Info.CurrentConnections;
            }
            finally
            {
                if (lockTaken)
                {
                    kvp.Value.SpinLock.Exit();
                }
            }
        }

        int reported = Volatile.Read(ref _globalConnections);
        int drift = reported - actualTotal;
        if (Math.Abs(drift) > 5)
        {
            _ = Interlocked.Exchange(ref _globalConnections, actualTotal);
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Security.LimitDriftCorrected))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Security.LimitDriftCorrected, new DiagnosticLog("NW.ConnectionGuard:Internal", $"limit-drift-corrected reported={reported} actual={actualTotal}"));
            }
        }
    }

    /// <remarks>
    /// Info is read without lock — this is an intentional approximate check.
    /// On 64-bit CLR, struct reads up to 8 bytes are atomic. ConnectionLimitInfo
    /// is 24 bytes (int + DateTime + int), so a torn read is theoretically possible.
    /// For cleanup decisions, a false-negative (not removing) is safe; the entry
    /// will be reconsidered in the next cleanup cycle.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SHOULD_REMOVE_ENTRY(ConnectionLimitEntry entry, DateTime cutoff, long decayWindowTicks)
    {
        long bannedUntil = Interlocked.Read(ref entry.BannedUntilTicks);
        if (bannedUntil > cutoff.Ticks)
        {
            return false;
        }

        // Keep escalation state only until the remaining ban tiers have decayed away (bounded retention).
        int banCount = entry.BanCount;
        if (banCount > 0)
        {
            long lastBanTicks = entry.LastBanTimeTicks;
            if (lastBanTicks == 0 || cutoff.Ticks - lastBanTicks < banCount * decayWindowTicks)
            {
                return false;
            }
        }

        // Read Info without lock — approximate check is fine for cleanup decisions.
        ConnectionLimitInfo info = entry.Info;
        return info.CurrentConnections <= 0 && info.LastConnectionTime < cutoff;
    }

    #endregion Cleanup
}
