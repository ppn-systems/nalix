// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using System.Runtime.ExceptionServices;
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
    ReaderWriterLockSlim stateLock,
    TimeProvider timeProvider,
    bool isReadOnly = false)
{
    private readonly DatabaseOptions _options = options;
    private readonly IReadOnlyList<ITableStorage> _orderedTables = orderedTables;
    private readonly ReaderWriterLockSlim _stateLock = stateLock;
    private readonly bool _isReadOnly = isReadOnly;
    private readonly Lock _readTrimGate = new();
    private readonly TieredSwapFile _swapFile = new(device);
    private long _residentBytes;
    private long _indexCacheBytes;
    private int _evictedPageCount;
    private long _swapWriteCount;
    private long _swapWriteTicks;
    private long _swapReadCount;
    private long _swapReadTicks;

    public TieredSwapFile SwapFile => _swapFile;

    public DamagedPageRegistry DamagedPages { get; } = new(device, timeProvider, isReadOnly);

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

    /// <summary>Counts a change of the cached on-disk index blocks, which are part of the resident memory.</summary>
    public void ReportIndexCacheBytes(long delta)
    {
        _ = Interlocked.Add(ref _indexCacheBytes, delta);
        this.AddResidentBytes(delta);
        if (delta > 0L)
        {
            this.TrimWhileReading();
        }
    }

    public void IncrementEvictedPageCount(int delta)
        => _ = Interlocked.Add(ref _evictedPageCount, delta);

    public void PurgeSwapFiles() => _swapFile.Clear();

    public bool TryPurgeUnusedSwapFile() => _swapFile.TryClearUnused();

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
        catch (Exception ex) when (IsIgnorableEvictionFailure(ex))
        {
            // Only memory use depends on it, and it also runs after a commit, which must not be reported as failed.
        }
    }

    /// <summary>
    /// Brings the resident memory back under the budget after a reader loaded a page or an index block.
    /// </summary>
    /// <remarks>
    /// Runs only on the load path, never when a row is read from a resident page, and only while the calling thread holds the
    /// shared state lock: inside a transaction a page may still be referenced for writing, so that case is trimmed when the
    /// transaction ends. One reader trims at a time and the others continue. It frees an eighth of the budget per pass, so a
    /// scan does not search for a victim on every page, and it keeps one more page per active reader, so the pages that
    /// concurrent scans stand on are not loaded again and again.
    /// </remarks>
    public void TrimWhileReading()
    {
        long budget = _options.TieredMemoryBudgetBytes;
        if (budget <= 0L || this.ResidentBytes <= budget || !_stateLock.IsReadLockHeld || !_readTrimGate.TryEnter())
        {
            return;
        }

        try
        {
            int minResidentPages = _options.MinResidentPagesPerTieredTable + _stateLock.CurrentReadCount;
            _ = this.EvictToTarget(budget - (budget / 8L), minResidentPages, hasActiveReaders: true);
        }
        catch (Exception ex) when (IsIgnorableEvictionFailure(ex))
        {
        }
        finally
        {
            _readTrimGate.Exit();
        }
    }

    /// <summary>
    /// Evicts pages in LRU order, then cached index blocks, until the resident memory is at or below the target.
    /// </summary>
    /// <remarks>
    /// A page that cannot be written to the swap file stays in memory. The pass then tries no further write, which on a full disk
    /// would only encode page after page for nothing, but it still drops what needs none, and throws the failure at its end.
    /// </remarks>
    public int EvictToTarget(long targetResidentBytes, int minResidentPagesPerTable, bool hasActiveReaders = false)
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
            ExceptionDispatchInfo? writeFailure = null;
            if (candidates.Count > 0)
            {
                Span<TieredPageCandidate> sorted = candidates.MutableSpan;
                sorted.Sort(static (a, b) => a.LastAccessSequence.CompareTo(b.LastAccessSequence));

                for (int i = 0; i < sorted.Length && this.ResidentBytes > targetResidentBytes; i++)
                {
                    TieredPageCandidate c = sorted[i];
                    try
                    {
                        if (c.Table.TryEvictPage(c.PageId, hasActiveReaders, canWriteSwap: writeFailure is null))
                        {
                            evicted++;
                        }
                    }
                    catch (Exception ex) when (writeFailure is null && IsIgnorableEvictionFailure(ex))
                    {
                        writeFailure = ExceptionDispatchInfo.Capture(ex);
                    }
                }
            }

            // While reading, index blocks are dropped only once they hold an eighth of the budget. When the pages that must stay
            // already exceed the budget, each lookup would otherwise drop the block it has just read.
            bool evictIndexBlocks = !hasActiveReaders || Volatile.Read(ref _indexCacheBytes) >= this.BudgetBytes / 8L;
            if (evictIndexBlocks && (this.ResidentBytes > targetResidentBytes || targetResidentBytes == 0L))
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

            writeFailure?.Throw();
            return evicted;
        }
        finally
        {
            candidates.Dispose();
        }
    }

    private static bool IsIgnorableEvictionFailure(Exception ex)
        => ex is IOException or UnauthorizedAccessException or DatabaseException or InvalidOperationException or ArgumentOutOfRangeException;
}
