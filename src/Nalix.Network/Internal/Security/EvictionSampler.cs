// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace Nalix.Network.Internal.Security;

/// <summary>
/// Picks the entry to evict from a full map by comparing a few entries, at a cost that does not depend on the map size.
/// </summary>
/// <remarks>
/// The position in the map is kept between calls, so successive calls sweep the whole map: entries that cannot be
/// evicted delay finding an idle one but never hide it.
/// </remarks>
/// <param name="map">The map to sample.</param>
/// <param name="canEvict">Whether an entry may be evicted at the given time.</param>
/// <param name="lastSeen">The last activity of an entry, in ticks.</param>
internal sealed class EvictionSampler<TKey, TEntry>(
    ConcurrentDictionary<TKey, TEntry> map, Func<TEntry, long, bool> canEvict, Func<TEntry, long> lastSeen)
    where TKey : notnull
{
    /// <summary>Evictable entries compared per call.</summary>
    internal const int SampleSize = 5;

    /// <summary>Entries looked at per call, evictable or not.</summary>
    internal const int MaxVisits = 64;

    private readonly ConcurrentDictionary<TKey, TEntry> _map = map;
    private readonly Func<TEntry, long, bool> _canEvict = canEvict;
    private readonly Func<TEntry, long> _lastSeen = lastSeen;
    private readonly Lock _lock = new();
    private IEnumerator<KeyValuePair<TKey, TEntry>>? _cursor;

    /// <summary>
    /// Finds the longest idle entry of the next sample. The caller must check it again under the entry's lock.
    /// </summary>
    /// <returns><see langword="false"/> when none of the entries looked at can be evicted.</returns>
    public bool TryPick(long nowTicks, out TKey key)
    {
        key = default!;
        bool found = false;
        long oldest = long.MaxValue;
        int sampled = 0;
        bool wrapped = false;

        lock (_lock)
        {
            for (int visited = 0; visited < MaxVisits && sampled < SampleSize; visited++)
            {
                _cursor ??= _map.GetEnumerator();
                if (!_cursor.MoveNext())
                {
                    _cursor.Dispose();
                    _cursor = null;
                    if (wrapped)
                    {
                        break;
                    }

                    wrapped = true;
                    continue;
                }

                (TKey candidate, TEntry entry) = _cursor.Current;
                if (!_canEvict(entry, nowTicks))
                {
                    continue;
                }

                sampled++;
                long seen = _lastSeen(entry);
                if (!found || seen < oldest)
                {
                    key = candidate;
                    oldest = seen;
                    found = true;
                }
            }
        }

        return found;
    }
}
