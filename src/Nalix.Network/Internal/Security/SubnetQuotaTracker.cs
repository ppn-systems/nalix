// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using Nalix.Network.Internal.Transport;
using Nalix.Network.Options;

namespace Nalix.Network.Internal.Security;

/// <summary>
/// Counts open connections and recent attempts per client subnet (IPv4 /24, IPv6 /48) and enforces
/// <see cref="ConnectionQuotaOptions.MaxConnectionsPerSubnet"/> and
/// <see cref="ConnectionQuotaOptions.MaxSubnetConnectionsPerWindow"/>.
/// </summary>
/// <remarks>
/// Works on <see cref="SocketEndpoint"/>, which has already unmapped IPv4-mapped clients of dual-stack sockets
/// (::ffff:a.b.c.d), so acquire and release always reach the same map.
/// </remarks>
internal sealed class SubnetQuotaTracker
{
    /// <summary>Entries looked at per eviction; see <c>ConnectionGuard</c>'s random sampling eviction.</summary>
    private const int EvictionSampleSize = 5;

    private readonly ConnectionQuotaOptions _config;
    private readonly long _windowTicks;
    private readonly int _maxTrackedEndpoints;
    private readonly ConcurrentDictionary<uint, SubnetLimitEntry> _mapV4 = new();
    private readonly ConcurrentDictionary<long, SubnetLimitEntry> _mapV6 = new();

    private long _evictedEntries;

    public SubnetQuotaTracker(ConnectionQuotaOptions config)
    {
        _config = config;
        _windowTicks = config.ConnectionRateWindow.Ticks;
        _maxTrackedEndpoints = config.MaxTrackedEndpoints;
    }

    /// <summary>Gets the number of IPv4 /24 subnets tracked.</summary>
    public int TrackedV4 => _mapV4.Count;

    /// <summary>Gets the number of IPv6 /48 subnets tracked.</summary>
    public int TrackedV6 => _mapV6.Count;

    /// <summary>Gets how many idle subnets were evicted to make room for new ones.</summary>
    public long EvictedEntries => Interlocked.Read(ref _evictedEntries);

    /// <summary>
    /// Attempts to take a slot in the subnet of <paramref name="endpoint"/>. Allocates nothing for a subnet that is
    /// already tracked.
    /// </summary>
    public bool TryAcquire(SocketEndpoint endpoint, long nowTicks)
    {
        if (!endpoint.TryGetSubnetKey(out uint ipv4Key, out long ipv6Key, out bool isV6))
        {
            return true; // Empty endpoint — skip
        }

        int maxConnections = _config.MaxConnectionsPerSubnet;
        int maxAttempts = _config.MaxSubnetConnectionsPerWindow;

        while (true)
        {
            SubnetLimitEntry? entry;
            if (!isV6)
            {
                if (!_mapV4.TryGetValue(ipv4Key, out entry) || entry is null)
                {
                    if (_maxTrackedEndpoints > 0 && _mapV4.Count >= _maxTrackedEndpoints)
                    {
                        _ = this.TRY_RANDOM_SAMPLE_EVICT(_mapV4);
                    }

                    entry = _mapV4.GetOrAdd(ipv4Key, static _ => new SubnetLimitEntry());
                }
            }
            else
            {
                if (!_mapV6.TryGetValue(ipv6Key, out entry) || entry is null)
                {
                    if (_maxTrackedEndpoints > 0 && _mapV6.Count >= _maxTrackedEndpoints)
                    {
                        _ = this.TRY_RANDOM_SAMPLE_EVICT(_mapV6);
                    }

                    entry = _mapV6.GetOrAdd(ipv6Key, static _ => new SubnetLimitEntry());
                }
            }

            _ = Interlocked.Exchange(ref entry.LastSeenAtTicks, nowTicks);

            bool allowed;
            bool spinLockTaken = false;
            try
            {
                entry.SpinLock.Enter(ref spinLockTaken);

                if (entry.IsRemoved)
                {
                    continue;
                }

                AttemptWindow.Trim(entry.RecentConnectionTimestamps, nowTicks, _windowTicks, maxAttempts);

                if (entry.RecentConnectionTimestamps.Count >= maxAttempts)
                {
                    allowed = false;
                }
                else if (entry.CurrentConnections >= maxConnections)
                {
                    allowed = false;
                }
                else
                {
                    entry.CurrentConnections++;
                    entry.RecentConnectionTimestamps.Enqueue(nowTicks);
                    allowed = true;
                }
            }
            finally
            {
                if (spinLockTaken)
                {
                    entry.SpinLock.Exit();
                }
            }

            return allowed;
        }
    }

    /// <summary>Gives back a slot taken by <see cref="TryAcquire"/>.</summary>
    public void Release(SocketEndpoint endpoint, DateTime now)
    {
        // Zero-alloc subnet release: extract subnet key from raw bytes instead of
        // materializing key.Address -> string -> IPAddress.TryParse -> IPAddress.
        if (!endpoint.TryGetSubnetKey(out uint ipv4Key, out long ipv6Key, out bool isV6))
        {
            return;
        }

        if (isV6)
        {
            if (_mapV6.TryGetValue(ipv6Key, out SubnetLimitEntry? entry6) && entry6 is not null)
            {
                this.RELEASE_ENTRY(entry6, now);
            }
        }
        else
        {
            if (_mapV4.TryGetValue(ipv4Key, out SubnetLimitEntry? entry4) && entry4 is not null)
            {
                this.RELEASE_ENTRY(entry4, now);
            }
        }
    }

    /// <summary>Removes subnets that hold no connection and were not seen for a whole rate-window.</summary>
    /// <returns>The number of subnets removed.</returns>
    public int RemoveIdle(long nowTicks)
    {
        long cutoffTicks = nowTicks - _windowTicks;
        return REMOVE_IDLE(_mapV4, cutoffTicks) + REMOVE_IDLE(_mapV6, cutoffTicks);
    }

    /// <summary>Forgets every tracked subnet.</summary>
    public void Clear()
    {
        _mapV4.Clear();
        _mapV6.Clear();
    }

    private void RELEASE_ENTRY(SubnetLimitEntry entry, DateTime now)
    {
        bool lockTaken = false;
        try
        {
            entry.SpinLock.Enter(ref lockTaken);
            if (entry.IsRemoved)
            {
                return;
            }

            entry.CurrentConnections = Math.Max(0, entry.CurrentConnections - 1);

            if (entry.CurrentConnections == 0 && entry.RecentConnectionTimestamps.Count > _config.MaxSubnetConnectionsPerWindow * 2)
            {
                entry.RecentConnectionTimestamps.Clear();
            }

            AttemptWindow.Trim(entry.RecentConnectionTimestamps, now.Ticks, _windowTicks, _config.MaxSubnetConnectionsPerWindow);
        }
        finally
        {
            if (lockTaken)
            {
                entry.SpinLock.Exit();
            }
        }
    }

    private static int REMOVE_IDLE<TKey>(ConcurrentDictionary<TKey, SubnetLimitEntry> subnetMap, long cutoffTicks)
        where TKey : notnull
    {
        int removed = 0;
        foreach (KeyValuePair<TKey, SubnetLimitEntry> kvp in subnetMap)
        {
            if (SHOULD_REMOVE_ENTRY(kvp.Value, cutoffTicks))
            {
                bool lockTaken = false;
                try
                {
                    kvp.Value.SpinLock.Enter(ref lockTaken);
                    if (SHOULD_REMOVE_ENTRY(kvp.Value, cutoffTicks))
                    {
                        kvp.Value.IsRemoved = true;
                        _ = subnetMap.TryRemove(kvp.Key, out _);
                        removed++;
                    }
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

        return removed;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SHOULD_REMOVE_ENTRY(SubnetLimitEntry entry, long cutoffTicks)
        => entry.CurrentConnections <= 0 && Volatile.Read(ref entry.LastSeenAtTicks) < cutoffTicks;

    private bool TRY_RANDOM_SAMPLE_EVICT<TKey>(ConcurrentDictionary<TKey, SubnetLimitEntry> subnetMap)
        where TKey : notnull
    {
        int mapCount = subnetMap.Count;
        if (mapCount == 0)
        {
            return false;
        }

        TKey bestKey = default!;
        long bestLastSeen = long.MaxValue;
        bool foundCandidate = false;

        TKey fallbackKey = default!;
        bool hasFallback = false;

        int sampled = 0;
        int maxSkip = Math.Max(1, mapCount / EvictionSampleSize);
        int skip = mapCount > EvictionSampleSize ? Random.Shared.Next(0, maxSkip) : 0;

        foreach (KeyValuePair<TKey, SubnetLimitEntry> kvp in subnetMap)
        {
            if (sampled >= EvictionSampleSize)
            {
                break;
            }

            SubnetLimitEntry entry = kvp.Value;
            if (Volatile.Read(ref entry.CurrentConnections) > 0)
            {
                continue;
            }

            long lastSeen = Interlocked.Read(ref entry.LastSeenAtTicks);
            if (!hasFallback)
            {
                fallbackKey = kvp.Key;
                hasFallback = true;
            }

            if (skip > 0)
            {
                skip--;
                continue;
            }

            sampled++;
            skip = mapCount > EvictionSampleSize ? Random.Shared.Next(0, maxSkip) : 0;

            if (lastSeen < bestLastSeen)
            {
                bestKey = kvp.Key;
                bestLastSeen = lastSeen;
                foundCandidate = true;
            }
        }

        if (!foundCandidate)
        {
            if (!hasFallback)
            {
                return false;
            }

            bestKey = fallbackKey;
        }

        if (subnetMap.TryGetValue(bestKey, out SubnetLimitEntry? victim) && victim is not null)
        {
            bool lockTaken = false;
            try
            {
                victim.SpinLock.Enter(ref lockTaken);
                if (victim.CurrentConnections <= 0 && !victim.IsRemoved)
                {
                    victim.IsRemoved = true;
                    if (subnetMap.TryRemove(bestKey, out SubnetLimitEntry? removed) && removed is not null)
                    {
                        removed.RecentConnectionTimestamps.Clear();
                        _ = Interlocked.Increment(ref _evictedEntries);
                        return true;
                    }
                }
            }
            finally
            {
                if (lockTaken)
                {
                    victim.SpinLock.Exit();
                }
            }
        }

        return false;
    }

    private sealed class SubnetLimitEntry
    {
        public bool IsRemoved;
        public long LastSeenAtTicks;
        public int CurrentConnections;
        public SpinLock SpinLock = new(false);
        public readonly Queue<long> RecentConnectionTimestamps = new();
    }
}
