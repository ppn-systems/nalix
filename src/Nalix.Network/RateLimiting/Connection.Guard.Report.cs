// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using Nalix.Abstractions.Networking;
using Nalix.Framework.Memory.Pools;
using Nalix.Network.Internal.Security;
using Nalix.Network.Internal.Transport;

namespace Nalix.Network.RateLimiting;

public sealed partial class ConnectionGuard
{
    #region APIs

    /// <summary>
    /// Generates a human-readable diagnostic report of connection limiter state.
    /// </summary>
    /// <returns>Formatted report string.</returns>
    [StackTraceHidden]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public string GenerateReport()
    {
        List<KeyValuePair<INetworkEndpoint, ConnectionLimitInfo>> snapshot = this.COLLECT_SNAPSHOT();

        try
        {
            int totalConcurrent = 0;
            foreach (KeyValuePair<INetworkEndpoint, ConnectionLimitInfo> kvp in snapshot)
            {
                totalConcurrent += kvp.Value.CurrentConnections;
            }

            return ConnectionGuardReportFormatter.Format(this.CAPTURE_STATE(snapshot.Count, totalConcurrent), snapshot);
        }
        finally
        {
            RETURN_SNAPSHOT_TO_POOL(snapshot);
        }
    }

    /// <inheritdoc/>
    public void WriteReportData(System.Text.Json.Utf8JsonWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);

        this.COUNT_ENDPOINTS(out int currentEndpoints, out int totalConcurrent);

        if (currentEndpoints > Volatile.Read(ref _peakTrackedEndpoints))
        {
            int currentPeak;
            while (currentEndpoints > (currentPeak = Volatile.Read(ref _peakTrackedEndpoints)))
            {
                if (Interlocked.CompareExchange(ref _peakTrackedEndpoints, currentEndpoints, currentPeak) == currentPeak)
                {
                    break;
                }
            }
        }

        ConnectionGuardReportFormatter.WriteJson(writer, this.CAPTURE_STATE(currentEndpoints, totalConcurrent));
    }

    #endregion APIs

    #region Report Generation

    /// <summary>
    /// Collects a point-in-time snapshot of all tracked endpoints.
    /// Reads Info under lock for consistency.
    /// </summary>
    private List<KeyValuePair<INetworkEndpoint, ConnectionLimitInfo>> COLLECT_SNAPSHOT()
    {
        int estimatedCapacity = Math.Clamp(_map.Count, MinReportCapacity, MaxReportCapacity);

        ListPool<KeyValuePair<INetworkEndpoint, ConnectionLimitInfo>> pool = ListPool<KeyValuePair<INetworkEndpoint, ConnectionLimitInfo>>.Instance;
        List<KeyValuePair<INetworkEndpoint, ConnectionLimitInfo>> snapshot = pool.Rent(minimumCapacity: estimatedCapacity);

        foreach (KeyValuePair<SocketEndpoint, ConnectionLimitEntry> kvp in _map)
        {
            ConnectionLimitInfo info;
            bool lockTaken = false;
            try
            {
                kvp.Value.SpinLock.Enter(ref lockTaken);
                info = kvp.Value.Info;
            }
            finally
            {
                if (lockTaken)
                {
                    kvp.Value.SpinLock.Exit();
                }
            }
            snapshot.Add(new KeyValuePair<INetworkEndpoint, ConnectionLimitInfo>(kvp.Key, info));
        }

        return snapshot;
    }

    private void COUNT_ENDPOINTS(out int totalEndpoints, out int totalConcurrent)
    {
        totalEndpoints = 0;
        totalConcurrent = 0;

        foreach (KeyValuePair<SocketEndpoint, ConnectionLimitEntry> kvp in _map)
        {
            totalEndpoints++;

            bool lockTaken = false;
            try
            {
                kvp.Value.SpinLock.Enter(ref lockTaken);
                totalConcurrent += kvp.Value.Info.CurrentConnections;
            }
            finally
            {
                if (lockTaken)
                {
                    kvp.Value.SpinLock.Exit();
                }
            }
        }
    }

    private ConnectionGuardState CAPTURE_STATE(int trackedEndpoints, int totalConcurrent)
    {
        int globalConnections = Volatile.Read(ref _globalConnections);
        return new ConnectionGuardState
        {
            MaxPerEndpoint = _maxPerEndpoint,
            CleanupInterval = _cleanupInterval,
            InactivityThreshold = _inactivityThreshold,
            TrackedEndpoints = trackedEndpoints,
            PeakTrackedEndpoints = Volatile.Read(ref _peakTrackedEndpoints),
            TrackedSubnetsV4 = _subnetQuota.TrackedV4,
            TrackedSubnetsV6 = _subnetQuota.TrackedV6,
            TotalConcurrent = totalConcurrent,
            TotalAttempts = Interlocked.Read(ref _totalConnectionAttempts),
            TotalRejections = Interlocked.Read(ref _totalRejections),
            TotalCleaned = Interlocked.Read(ref _totalCleanedEntries) + _subnetQuota.EvictedEntries,
            GlobalConnections = globalConnections,
            PeakGlobalConnections = Volatile.Read(ref _peakGlobalConnections),
            MaxGlobalConnections = _maxGlobalConnections,
            AttemptRate = _rateMeter.Rate,
            CurrentDifficulty = this.CurrentDifficulty,
            AdaptiveActive = _config.EnableAdaptiveMode && globalConnections > _maxGlobalConnections * _config.AdaptiveLoadThreshold
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RETURN_SNAPSHOT_TO_POOL(List<KeyValuePair<INetworkEndpoint, ConnectionLimitInfo>> snapshot)
    {
        ListPool<KeyValuePair<INetworkEndpoint, ConnectionLimitInfo>>.Instance
            .Return(snapshot, clearItems: true);
    }

    #endregion Report Generation
}
