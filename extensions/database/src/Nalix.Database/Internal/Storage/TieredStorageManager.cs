// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Collections;
using Nalix.Database.Internal.Tables;
using Nalix.Database.Options;

namespace Nalix.Database.Internal.Storage;

/// <summary>
/// Tracks resident memory usage across <see cref="TableEvictionPolicy.Tiered"/> tables and evicts cold pages
/// in LRU order to <see cref="IStorageDevice"/> when exceeding <see cref="DatabaseOptions.TieredMemoryBudgetBytes"/>.
/// </summary>
internal sealed class TieredStorageManager(
    IStorageDevice device,
    DatabaseOptions options,
    IReadOnlyList<ITableStorage> orderedTables,
    bool isReadOnly = false)
{
    private readonly IStorageDevice _device = device;
    private readonly DatabaseOptions _options = options;
    private readonly IReadOnlyList<ITableStorage> _orderedTables = orderedTables;
    private readonly bool _isReadOnly = isReadOnly;
    private readonly TieredSwapFile _swapFile = new(device);
    private long _residentBytes;
    private int _evictedPageCount;
    private long _swapWriteCount;
    private long _swapWriteTicks;
    private long _swapReadCount;
    private long _swapReadTicks;

    public TieredSwapFile SwapFile => _swapFile;

    public bool IsReadOnly => _isReadOnly;

    public long BudgetBytes => _options.TieredMemoryBudgetBytes;

    public void SuspendSwapFile() => _swapFile.SuspendFile();

    public long ResidentBytes => Math.Max(0L, Volatile.Read(ref _residentBytes));

    public int EvictedPageCount => Math.Max(0, Volatile.Read(ref _evictedPageCount));

    public long SwapWriteCount => Volatile.Read(ref _swapWriteCount);

    public TimeSpan SwapWriteTime => TimeSpan.FromTicks(Volatile.Read(ref _swapWriteTicks));

    public long SwapReadCount => Volatile.Read(ref _swapReadCount);

    public TimeSpan SwapReadTime => TimeSpan.FromTicks(Volatile.Read(ref _swapReadTicks));

    public void RecordSwapWrite(long startTimestamp)
    {
        _ = Interlocked.Increment(ref _swapWriteCount);
        _ = Interlocked.Add(ref _swapWriteTicks, Stopwatch.GetElapsedTime(startTimestamp).Ticks);
    }

    public void RecordSwapRead(long startTimestamp)
    {
        _ = Interlocked.Increment(ref _swapReadCount);
        _ = Interlocked.Add(ref _swapReadTicks, Stopwatch.GetElapsedTime(startTimestamp).Ticks);
    }

    public void AddResidentBytes(long delta)
        => _ = Interlocked.Add(ref _residentBytes, delta);

    public void IncrementEvictedPageCount(int delta)
        => _ = Interlocked.Add(ref _evictedPageCount, delta);

    public void PurgeSwapFiles()
    {
        _swapFile.Clear();
        IReadOnlyList<string> files = _device.ListFiles();
        for (int i = 0; i < files.Count; i++)
        {
            string name = files[i];
            if (name.StartsWith("tier_", StringComparison.Ordinal))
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

        try
        {
            _ = this.EvictToTarget(budget, _options.MinResidentPagesPerTieredTable);
        }
        catch (Exception ex) when (ex is IOException or DatabaseException or InvalidOperationException or ArgumentOutOfRangeException)
        {
        }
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

            int evicted = 0;
            if (candidates.Count > 0)
            {
                Span<TieredPageCandidate> sorted = candidates.MutableSpan;
                sorted.Sort(static (a, b) => a.LastAccessSequence.CompareTo(b.LastAccessSequence));

                for (int i = 0; i < sorted.Length && this.ResidentBytes > targetResidentBytes; i++)
                {
                    TieredPageCandidate c = sorted[i];
                    if (c.Table.TryEvictPage(c.PageId))
                    {
                        evicted++;
                    }
                }
            }

            if (this.ResidentBytes > targetResidentBytes || targetResidentBytes == 0L)
            {
                for (int i = 0; i < _orderedTables.Count; i++)
                {
                    ITableStorage table = _orderedTables[i];
                    if (table.Schema.EvictionPolicy == TableEvictionPolicy.Tiered && !table.Schema.IsEphemeral)
                    {
                        _ = table.EvictCachedDiskIndexBlocks();
                    }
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
