// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Collections;
using Nalix.Database.Internal.Tables;
using Nalix.Database.Options;

namespace Nalix.Database.Internal.Storage;

internal readonly struct TieredPageCandidate(
    ITableStorage table,
    uint pageId,
    long lastAccessSequence,
    long residentBytes)
{
    public readonly ITableStorage Table = table;
    public readonly uint PageId = pageId;
    public readonly long LastAccessSequence = lastAccessSequence;
    public readonly long ResidentBytes = residentBytes;
}

/// <summary>
/// Tracks resident memory usage across <see cref="TableEvictionPolicy.Tiered"/> tables and evicts cold pages
/// in LRU order to <see cref="IStorageDevice"/> when exceeding <see cref="DatabaseOptions.TieredMemoryBudgetBytes"/>.
/// </summary>
internal sealed class TieredStorageManager(
    IStorageDevice device,
    DatabaseOptions options,
    IReadOnlyList<ITableStorage> orderedTables)
{
    private readonly IStorageDevice _device = device;
    private readonly DatabaseOptions _options = options;
    private readonly IReadOnlyList<ITableStorage> _orderedTables = orderedTables;
    private long _residentBytes;
    private int _evictedPageCount;

    public long ResidentBytes => Math.Max(0L, Volatile.Read(ref _residentBytes));

    public int EvictedPageCount => Math.Max(0, Volatile.Read(ref _evictedPageCount));

    public void AddResidentBytes(long delta)
        => _ = Interlocked.Add(ref _residentBytes, delta);

    public void IncrementEvictedPageCount(int delta)
        => _ = Interlocked.Add(ref _evictedPageCount, delta);

    public void PurgeSwapFiles()
    {
        IReadOnlyList<string> files = _device.ListFiles();
        for (int i = 0; i < files.Count; i++)
        {
            string name = files[i];
            if (name.StartsWith("tier_", StringComparison.Ordinal) &&
                (name.EndsWith(".pag", StringComparison.Ordinal) || name.EndsWith(".tmp", StringComparison.Ordinal)))
            {
                _device.DeleteFile(name);
            }
        }
    }

    public void EvictIfOverBudget()
    {
        long budget = _options.TieredMemoryBudgetBytes;
        if (budget <= 0L || this.ResidentBytes <= budget)
        {
            return;
        }

        _ = this.EvictToTarget(budget, _options.MinResidentPagesPerTieredTable);
    }

    public int EvictToTarget(long targetResidentBytes, int minResidentPagesPerTable)
    {
        if (targetResidentBytes < 0L)
        {
            targetResidentBytes = 0L;
        }

        if (this.ResidentBytes <= targetResidentBytes)
        {
            return 0;
        }

        PooledValueBuffer<TieredPageCandidate> candidates = new(16);
        try
        {
            for (int i = 0; i < _orderedTables.Count; i++)
            {
                ITableStorage table = _orderedTables[i];
                if (table.Schema.EvictionPolicy == TableEvictionPolicy.Tiered && !table.Schema.IsEphemeral)
                {
                    table.CollectTieredEvictionCandidates(ref candidates, minResidentPagesPerTable);
                }
            }

            if (candidates.Count == 0)
            {
                return 0;
            }

            Span<TieredPageCandidate> sorted = candidates.MutableSpan;
            sorted.Sort(static (a, b) => a.LastAccessSequence.CompareTo(b.LastAccessSequence));

            int evicted = 0;
            for (int i = 0; i < sorted.Length && this.ResidentBytes > targetResidentBytes; i++)
            {
                TieredPageCandidate c = sorted[i];
                if (c.Table.TryEvictPage(c.PageId))
                {
                    evicted++;
                }
            }

            return evicted;
        }
        finally
        {
            candidates.Dispose();
        }
    }
}
