// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Threading;

namespace Nalix.Harness.Host.Domain;

/// <summary>
/// Thread-safe in-memory key-value counter store for stateful session workload benchmarks.
/// </summary>
internal sealed class HarnessStateStore
{
    public const int MaxKeys = 65_536;

    private readonly ConcurrentDictionary<string, long> _counters = new(StringComparer.Ordinal);
    private long _totalMutations;

    public int KeyCount => _counters.Count;

    public long TotalMutations => Volatile.Read(ref _totalMutations);

    public bool TryMutate(string key, long delta, out long currentValue, out long totalMutations)
    {
        if (!_counters.ContainsKey(key) && _counters.Count >= MaxKeys)
        {
            currentValue = 0;
            totalMutations = Volatile.Read(ref _totalMutations);
            return false;
        }

        currentValue = _counters.AddOrUpdate(
            key,
            static (_, d) => d,
            static (_, existing, d) => existing + d,
            delta);

        totalMutations = Interlocked.Increment(ref _totalMutations);
        return true;
    }

    public bool TryQuery(string key, out long currentValue)
        => _counters.TryGetValue(key, out currentValue);

    public void Clear()
    {
        _counters.Clear();
        _ = Interlocked.Exchange(ref _totalMutations, 0);
    }
}
