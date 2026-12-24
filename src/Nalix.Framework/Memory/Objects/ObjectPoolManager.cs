// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Concurrency;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Injection;
using Nalix.Environment.Configuration;
using Nalix.Framework.Injection;
using Nalix.Framework.Memory.Internal.PoolTypes;
using Nalix.Framework.Memory.Pools;
using Nalix.Framework.Options;
using Nalix.Framework.Tasks;

namespace Nalix.Framework.Memory.Objects;

/// <summary>
/// Provides thread-safe access to a collection of object pools.
/// </summary>
[Injectable(typeof(IObjectPoolManager))]
public sealed partial class ObjectPoolManager : IObjectPoolManager, IDisposable
{
    #region Static

    private static ObjectPoolManager? s_shared;

    /// <summary>
    /// Gets the globally shared object pool manager.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Thrown when the shared object pool manager has not been configured.
    /// </exception>
    public static ObjectPoolManager Shared => Volatile.Read(ref s_shared) ?? ThrowSharedNotConfigured();

    /// <summary>
    /// Configures the globally shared object pool manager.
    /// </summary>
    /// <param name="manager">The object pool manager to share globally.</param>
    public static void Configure(ObjectPoolManager manager)
    {
        ArgumentNullException.ThrowIfNull(manager);

        ObjectPoolManager? existing = Interlocked.CompareExchange(ref s_shared, manager, null);

        if (existing is not null && !ReferenceEquals(existing, manager))
        {
            throw new InvalidOperationException(
                "The shared object pool manager has already been configured with a different instance.");
        }
    }

    [DoesNotReturn]
    [StackTraceHidden]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ObjectPoolManager ThrowSharedNotConfigured() => throw new InvalidOperationException("ObjectPoolManager.Shared was used before the host configured it.");

    #endregion Static

    #region Fields

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Style", "IDE1006:Naming Styles", Justification = "<Pending>")]
    private static readonly string RecurringName = "obj.trim";

    /// <summary>
    /// Thread-safe storage for pools
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Type, ObjectPool> _poolDict = new();
    private ObjectPool?[] _pools = new ObjectPool?[64];

    /// <summary>
    /// Per-pool metrics tracking
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Type, PoolMetrics> _metricsDict = new();

    private PoolMetrics?[] _metrics = new PoolMetrics?[64];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Type, byte> _defaultPreallocatedTypes = new();

    /// <summary>
    /// Configuration for object pool diagnostics.
    /// </summary>
    private readonly ObjectPoolOptions _config;

    /// <summary>
    /// Tracks active sentinels for lifetime and leak detection.
    /// </summary>
    private readonly ConditionalWeakTable<object, PoolSentinel> _activeSentinels = new();

    /// <summary>
    /// Tracks weak references to sentinels for scanning.
    /// </summary>
    private System.Collections.Concurrent.ConcurrentBag<WeakReference<PoolSentinel>> _sentinelTracker = new();

    // Entries added since the tracker was last pruned, and the count that triggers the next prune: the tracker
    // gets an entry on every Get, and without pruning it grew for as long as no report was generated.
    private readonly Lock _sentinelTrackerLock = new();
    private int _trackedSentinels;
    private int _sentinelPruneAt = SentinelPruneMin;

    // Configuration

    /// <summary>
    /// The manager-wide counts at the last <see cref="ResetStatistics"/>. The manager does not count these itself:
    /// the totals are the sums of the per-type counts (<see cref="PoolMetrics"/>) minus these baselines.
    /// </summary>
    private long _returnsBaseline;
    private long _hitsBaseline;
    private long _missesBaseline;
    private long _createdBaseline;
    private long _disposedBaseline;

    internal DateTime _startTime = DateTime.UtcNow;

    /// <summary>
    /// <see cref="Stopwatch.GetTimestamp"/> when the statistics last started. The uptime is measured from it, so
    /// setting the system clock does not move it; <see cref="_startTime"/> is only for display.
    /// </summary>
    internal long _uptimeStart = Stopwatch.GetTimestamp();

    internal int _peakPoolCount;

    /// <summary>UTC ticks of the last health check, 0 before the first.</summary>
    private long _lastHealthCheckUtc;

    /// <summary>Set once a leak sentinel was created: from then on the leak count means something.</summary>
    private bool _sentinelCreated;

    private int _disposed;
    private int _trimCycleCount;
    private long _totalTrimmedObjects;

    private readonly int _defaultMaxPoolSize;
    private readonly int _threadCacheDepth;
    private readonly IRecurringHandle? _trimJob;

    private const int MinimumHealthSample = 32;

    private const int SentinelPruneMin = 512;

    /// <summary>A pool that failed this many health checks in a row is unhealthy.</summary>
    private const int UnhealthyFailures = 2;

    /// <summary>A pool's peak outstanding count is sampled at every miss up to this many, then at one miss in this many.</summary>
    private const int PeakSampleInterval = 16;
    private const double FailureThreshold = 0.1;
    private const double ElevatedFailureThreshold = 0.5;
    private static readonly TimeSpan s_poolFailureLogCooldown = TimeSpan.FromMinutes(15);

    #endregion Fields

    #region Properties

    /// <summary>
    /// Gets the total number of pools currently managed.
    /// </summary>
    public int PoolCount => _poolDict.Count;

    /// <summary>
    /// Gets the peak number of pools at any time.
    /// </summary>
    public int PeakPoolCount => _peakPoolCount;

    /// <summary>
    /// Gets the total number of get operations performed.
    /// </summary>
    /// <remarks>Every get is a hit or a miss, so it is not counted on its own.</remarks>
    public long TotalGetOperations => this.ReadTotals().Gets;

    /// <summary>
    /// Gets the total number of return operations performed.
    /// </summary>
    public long TotalReturnOperations => this.ReadTotals().Returns;

    /// <summary>
    /// Gets the total number of cache hits (objects retrieved from pool).
    /// </summary>
    public long TotalCacheHits => this.ReadTotals().Hits;

    /// <summary>
    /// Gets the total number of cache misses (new objects created).
    /// </summary>
    public long TotalCacheMisses => this.ReadTotals().Misses;

    /// <summary>
    /// Gets the overall cache hit rate as a percentage (0-100).
    /// </summary>
    public double CacheHitRate
    {
        get
        {
            TypeCounts totals = this.ReadTotals();
            return Percentage(totals.Hits, totals.Gets);
        }
    }

    /// <summary>
    /// Gets the uptime of the pool manager.
    /// </summary>
    public TimeSpan Uptime => Stopwatch.GetElapsedTime(Interlocked.Read(ref _uptimeStart));

    /// <summary>
    /// Gets the number of unhealthy pools: those that failed at least two health checks in a row. A pool keeps
    /// that state while it is idle, until a check with enough traffic clears it.
    /// </summary>
    public int UnhealthyPoolCount
    {
        get
        {
            int count = 0;
            foreach (KeyValuePair<Type, PoolMetrics> kvp in _metricsDict)
            {
                if (Volatile.Read(ref kvp.Value.ConsecutiveFailures) >= UnhealthyFailures)
                {
                    count++;
                }
            }

            return count;
        }
    }

    #endregion Properties

    #region Constructor

    /// <summary>
    /// Initializes a new instance of the <see cref="ObjectPoolManager"/> class using the global configuration.
    /// </summary>
    public ObjectPoolManager() : this(ConfigurationManager.Instance.Get<ObjectPoolOptions>())
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ObjectPoolManager"/> class with specific options.
    /// </summary>
    /// <param name="config">The configuration options to use.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="config"/> is null.</exception>
    public ObjectPoolManager(ObjectPoolOptions config)
    {
        ArgumentNullException.ThrowIfNull(config, nameof(config));
        _config = config;
        _config.Validate();
        _defaultMaxPoolSize = config.DefaultMaxPoolSize;
        _threadCacheDepth = config.ThreadCacheDepth;

        if (_config.EnableObjectTrimming)
        {
            _trimJob = InstanceManager.Instance.GetOrCreateInstance<TaskManager>().ScheduleRecurring(
                name: TaskNaming.Recurring.CleanupJobId(RecurringName, this.GetHashCode()),
                interval: TimeSpan.FromMinutes(Math.Max(1, _config.TrimIntervalMinutes)),
                work: _ =>
                {
                    this.TRIM_EXCESS_OBJECTS();
                    return ValueTask.CompletedTask;
                },
                options: new RecurringOptions
                {
                    NonReentrant = true,
                    Tag = TaskNaming.Tags.Service,
                    Jitter = TimeSpan.FromSeconds(5),
                    ExecutionTimeout = TimeSpan.FromSeconds(10),
                    BackoffCap = TimeSpan.FromMinutes(1)
                }
            );
        }
    }

    #endregion Constructor

    #region APIs

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void InitializePoolAndMetricsFast<T>(int id, out ObjectPool pool, out PoolMetrics metrics) where T : IPoolable
    {
        pool = this.GetOrCreatePool<T>();
        metrics = _metricsDict.GetOrAdd(typeof(T), _ => new PoolMetrics());

        lock (_poolDict)
        {
            if (id >= _pools.Length)
            {
                int newSize = Math.Max(id + 1, _pools.Length * 2);
                Array.Resize(ref _pools, newSize);
                Array.Resize(ref _metrics, newSize);
            }

            _pools[id] = pool;
            _metrics[id] = metrics;
        }
    }

    /// <summary>Gets or creates and returns an instance of <typeparamref name="T"/>.</summary>
    /// <typeparam name="T">The poolable type to retrieve.</typeparam>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public T Get<T>() where T : IPoolable, new()
    {
        int id = PoolType<T>.Id;
        ObjectPool? pool = id < _pools.Length ? _pools[id] : null;
        PoolMetrics? metrics = id < _metrics.Length ? _metrics[id] : null;

        bool initialized = false;
        if (pool == null || metrics == null)
        {
            this.InitializePoolAndMetricsFast<T>(id, out pool, out metrics);
            initialized = true;
        }

        if (initialized)
        {
            this.PREALLOC_DEFAULT_FOR_NEW_POOL<T>(pool);
        }

        (T? result, bool isCacheHit) = pool.GetWithInfoFast<T>(id);

        // 1. Per-type counts, always: trimming, the outstanding count and the reports read them, and the manager-wide
        //    totals are their sums. They are per processor, so they stay cheap; nothing here writes a counter every
        //    thread renting the type shares.
        ref StatSlot typeStats = ref metrics.Current;
        if (isCacheHit)
        {
            _ = Interlocked.Increment(ref typeStats.Hits);
        }
        else
        {
            // A miss also creates an object: the created count is the misses plus the preallocated objects.
            long misses = Interlocked.Increment(ref typeStats.Misses);

            // 2. A miss is the only moment the working set can outgrow what the pool holds, so the peak outstanding
            //    count is sampled here: at each of the first PeakSampleInterval misses of this processor's slot,
            //    then at one in PeakSampleInterval.
            if (misses <= PeakSampleInterval || (misses & (PeakSampleInterval - 1)) == 0)
            {
                _ = metrics.SamplePeak();
            }
        }

        // 3. Heavyweight diagnostics (Development / QA leaks tracking)
        if (_config.EnableDiagnostics)
        {
            PoolSentinel sentinel = new(result, _config.CaptureStackTraces);

            // CWT keeps sentinel alive as long as 'result' is alive
            _activeSentinels.AddOrUpdate(result, sentinel);

            // Bag allows us to iterate (using weak ref to not anchor the sentinel/object)
            this.TRACK_SENTINEL(sentinel);
        }

        if (result is IPoolRentable rentable)
        {
            rentable.OnRent();
        }

        return result;
    }

    /// <summary>Returns an instance of <typeparamref name="T"/> to the pool for future reuse.</summary>
    /// <typeparam name="T">The poolable type to return.</typeparam>
    /// <param name="obj">The object to return.</param>
    /// <exception cref="ArgumentNullException"><paramref name="obj"/> is <c>null</c>.</exception>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Return<T>(T obj) where T : IPoolable => _ = this.ReturnCore(obj);

    /// <summary>Returns <paramref name="obj"/> to its pool and reports what the pool did with it.</summary>
    internal ObjectPool.ReturnOutcome ReturnCore<T>(T obj) where T : IPoolable
    {
        if (EqualityComparer<T>.Default.Equals(obj, default))
        {
            THROW_NULL_OBJECT();
        }

        int id = PoolType<T>.Id;
        ObjectPool? pool = id < _pools.Length ? _pools[id] : null;
        PoolMetrics? metrics = id < _metrics.Length ? _metrics[id] : null;

        if (pool == null || metrics == null)
        {
            this.InitializePoolAndMetricsFast<T>(id, out pool, out metrics);
        }

        // Diagnostics Path
        // 1. Heavyweight diagnostics (Development / QA leaks tracking)
        if (_config.EnableDiagnostics)
        {
            if (_activeSentinels.TryGetValue(obj, out PoolSentinel? sentinel))
            {
                sentinel.MarkReturned();
                _ = _activeSentinels.Remove(obj);

                long elapsedTicks = Stopwatch.GetTimestamp() - sentinel.RentTimestamp;
                _ = Interlocked.Add(ref metrics.TotalLifetimeTicks, elapsedTicks);
                _ = Interlocked.Increment(ref metrics.MeasuredReturns);

                long currentMax;
                while (elapsedTicks > (currentMax = Interlocked.Read(ref metrics.MaxLifetimeTicks)))
                {
                    if (Interlocked.CompareExchange(ref metrics.MaxLifetimeTicks, elapsedTicks, currentMax) == currentMax)
                    {
                        break;
                    }
                }

                // Update reservoir for p95
                if (metrics.LifetimeReservoir == null)
                {
                    _ = Interlocked.CompareExchange(ref metrics.LifetimeReservoir, new long[_config.LifetimeReservoirSize], null);
                }

                if (metrics.LifetimeReservoir != null)
                {
                    int index = (int)((uint)(Interlocked.Increment(ref metrics.ReservoirIndex) - 1) % (uint)metrics.LifetimeReservoir.Length);
                    metrics.LifetimeReservoir[index] = elapsedTicks;
                }
            }
        }

        ObjectPool.ReturnOutcome outcome = pool.ReturnFast(obj, id);

        if (outcome == ObjectPool.ReturnOutcome.Rejected)
        {
            // The pool refused the object (it was not rented, e.g. a double return). Nothing was given back, so it
            // must not count as a return or a drop.
            return outcome;
        }

        // 2. Per-type count, always (see Get).
        _ = Interlocked.Increment(ref metrics.Current.Returns);

        if (outcome == ObjectPool.ReturnOutcome.Dropped)
        {
            // Rare: the pool is full.
            _ = Interlocked.Increment(ref metrics.TotalDropped);
        }

        return outcome;
    }

    /// <summary>Gets or creates a type-specific pool adapter for <typeparamref name="T"/>.</summary>
    /// <typeparam name="T">The poolable type.</typeparam>
    public TypedObjectPool<T> GetTypedPool<T>() where T : IPoolable, new()
    {
        ObjectPool pool = this.GetOrCreatePool<T>();
        return new TypedObjectPool<T>(pool, this);
    }

    /// <summary>Creates and adds multiple new instances of <typeparamref name="T"/> to the pool.</summary>
    /// <typeparam name="T">The poolable type.</typeparam>
    /// <param name="count">The number of instances to preallocate.</param>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="count"/> is less than or equal to zero.</exception>
    public int Prealloc<T>(int count) where T : IPoolable, new()
    {
        if (count <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(count), "Count must be greater than zero.");
        }

        ObjectPool pool = this.GetOrCreatePool<T>();
        Type type = typeof(T);
        PoolMetrics metrics = _metricsDict.GetOrAdd(type, _ => new PoolMetrics());
        _ = _defaultPreallocatedTypes.TryAdd(type, 0);

        int allocated = pool.Prealloc<T>(count);
        _ = Interlocked.Add(ref metrics.Preallocated, allocated);

        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Memory.PoolExpanded))
        {
            DiagnosticsEvents.Write(DiagnosticsEvents.Memory.PoolExpanded, new DiagnosticLog("FW.ObjectPoolManager:Prealloc", $"prealloc type={FORMAT_TYPE_NAME(typeof(T))} requested={count} allocated={allocated}"));
        }

        return allocated;
    }

    /// <summary>Sets the maximum capacity for a specific type's pool.</summary>
    /// <typeparam name="T">The poolable type.</typeparam>
    /// <param name="maxCapacity">The maximum number of items to retain.</param>
    /// <returns><see langword="true"/> when the target pool was updated or created; otherwise, <see langword="false"/>.</returns>
    public bool SetMaxCapacity<T>(int maxCapacity) where T : IPoolable
    {
        if (maxCapacity < 0)
        {
            return false;
        }

        // GetOrCreatePool is race-safe (TryAdd) and records peak/metrics; the capacity is then applied
        // to the per-type pool so 0 is honoured and a concurrently created pool is not overwritten.
        ObjectPool pool = this.GetOrCreatePool<T>();
        if (!pool.SetMaxCapacity<T>(maxCapacity))
        {
            return false;
        }

        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Memory.PoolExpanded))
        {
            DiagnosticsEvents.Write(DiagnosticsEvents.Memory.PoolExpanded, new DiagnosticLog("FW.ObjectPoolManager:SetMaxCapacity", $"set-max-capacity type={typeof(T).Name} capacity={maxCapacity}"));
        }

        return true;
    }

    /// <summary>
    /// Resets all global and per-pool metrics to baseline (zero).
    /// Use this between benchmark runs to ensure a clean slate for diagnostic reports.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ResetMetrics()
    {
        foreach (KeyValuePair<Type, PoolMetrics> kvp in _metricsDict)
        {
            PoolMetrics metrics = kvp.Value;

            // Objects checked out now stay out across the reset: keep them in the outstanding count (and its peak).
            long outstanding = metrics.Outstanding;
            _ = Interlocked.Exchange(ref metrics.OutstandingAtReset, outstanding);
            metrics.ResetCounts();
            metrics.ResetObservation();
            _ = Interlocked.Exchange(ref metrics.ConsecutiveFailures, 0);
            _ = Interlocked.Exchange(ref metrics.Preallocated, 0);
            _ = Interlocked.Exchange(ref metrics.LastJudgement, PoolMetrics.NotJudged);
            _ = Interlocked.Exchange(ref metrics.MeasuredReturns, 0);
            _ = Interlocked.Exchange(ref metrics.TotalDisposed, 0);
            _ = Interlocked.Exchange(ref metrics.TotalDropped, 0);
            _ = Interlocked.Exchange(ref metrics.LastHealthGets, 0);
            _ = Interlocked.Exchange(ref metrics.LastHealthHits, 0);
            _ = Interlocked.Exchange(ref metrics.LastHealthMisses, 0);
            _ = Interlocked.Exchange(ref metrics.LastHealthPeakOutstanding, 0);
            _ = Interlocked.Exchange(ref metrics.LastPoolFailureLogUtcTicks, 0);
            _ = Interlocked.Exchange(ref metrics.LastPoolFailureSeverity, 0);
            _ = Interlocked.Exchange(ref metrics.PeakOutstanding, outstanding);
            _ = Interlocked.Exchange(ref metrics.TrimCount, 0);
            _ = Interlocked.Exchange(ref metrics.LastTrimGets, 0);
            _ = Interlocked.Exchange(ref metrics.LastTrimHits, 0);
            _ = Interlocked.Exchange(ref metrics.TotalLifetimeTicks, 0);
            _ = Interlocked.Exchange(ref metrics.MaxLifetimeTicks, 0);
            _ = Interlocked.Exchange(ref metrics.ReservoirIndex, 0);
            if (metrics.LifetimeReservoir is long[] reservoir)
            {
                Array.Clear(reservoir);
            }
        }

        // The per-type counts are zero now, so are the manager-wide totals.
        this.SetBaselines(default);

        // The throughput and creation rate divide those totals by the uptime: restart it with them, or the next run's
        // rates are spread over the time before the reset too.
        this.RestartUptime();
    }

    /// <summary>Gets information about a specific type's pool.</summary>
    /// <typeparam name="T">The poolable type.</typeparam>
    public Dictionary<string, object> GetTypeInfo<T>() where T : IPoolable
    {
        Type type = typeof(T);
        Dictionary<string, object> info = _poolDict.TryGetValue(type, out ObjectPool? pool)
            ? pool.GetTypeInfo<T>()
            : new Dictionary<string, object>(16, StringComparer.Ordinal)
            {
                ["TypeName"] = type.Name,
                ["AvailableCount"] = 0,
                ["MaxCapacity"] = _defaultMaxPoolSize,
                ["IsActive"] = false,
                ["TotalGets"] = 0L,
                ["TotalReturns"] = 0L,
                ["TotalCreated"] = 0L,
                ["TotalDropped"] = 0L,
                ["CacheHitRate"] = 0.0,
                ["CacheMisses"] = 0L,
                ["TrimCount"] = 0L,
                ["Outstanding"] = 0L,
                ["PeakOutstanding"] = 0L,
                ["LastAccessUtc"] = DateTime.MinValue,
                ["LastAccessType"] = "None",
                ["Status"] = "OK"
            };

        // Ensure all keys exist
        _ = info.TryAdd("TotalGets", 0L);
        _ = info.TryAdd("TotalReturns", 0L);
        _ = info.TryAdd("TotalCreated", 0L);
        _ = info.TryAdd("TotalDropped", 0L);
        _ = info.TryAdd("CacheHitRate", 0.0);
        _ = info.TryAdd("CacheMisses", 0L);
        _ = info.TryAdd("TrimCount", 0L);
        _ = info.TryAdd("Outstanding", 0L);
        _ = info.TryAdd("PeakOutstanding", 0L);
        _ = info.TryAdd("LastAccessUtc", DateTime.MinValue);
        _ = info.TryAdd("LastAccessType", "None");
        _ = info.TryAdd("Status", "OK");

        // Add metrics if available
        if (_metricsDict.TryGetValue(type, out PoolMetrics? metrics))
        {
            TypeCounts counts = metrics.ReadCounts();
            long outstanding = metrics.OutstandingOf(counts);
            metrics.ObserveActivity(counts);
            metrics.RaisePeak(outstanding);

            info["TotalGets"] = counts.Gets;
            info["TotalReturns"] = counts.Returns;
            info["TotalCreated"] = counts.Misses + Interlocked.Read(ref metrics.Preallocated);
            info["TotalDropped"] = metrics.TotalDropped;
            info["CacheHitRate"] = Percentage(counts.Hits, counts.Gets);
            info["CacheMisses"] = counts.Misses;
            info["TrimCount"] = metrics.TrimCount;
            info["LastAccessUtc"] = metrics.LastAccessUtc;
            info["LastAccessType"] = metrics.LastAccessType ?? "None";
            info["Outstanding"] = outstanding;
            info["PeakOutstanding"] = metrics.PeakOutstanding;
            info["Status"] = GET_POOL_STATUS(Volatile.Read(ref metrics.ConsecutiveFailures), metrics, counts);

            if (_config.EnableDiagnostics)
            {
                double avgMs = AverageLifetimeMs(metrics);
                double maxMs = metrics.MaxLifetimeTicks / (double)Stopwatch.Frequency * 1000.0;

                info["AvgLifetimeMs"] = avgMs;
                info["MaxLifetimeMs"] = maxMs;
                info["p95LifetimeMs"] = this.CALCULATE_P95(metrics);
            }
        }

        return info;
    }

    // Trims one type's pool for its TypedObjectPool and counts the objects removed as the trim job does, or
    // GetTypeInfo's TrimCount and the report's trimmed column missed a trim made through the typed pool.
    internal int TrimPool<T>(int percentage) where T : IPoolable
    {
        this.InitializePoolAndMetricsFast<T>(PoolType<T>.Id, out ObjectPool pool, out PoolMetrics metrics);
        int removed = pool.TrimType<T>(percentage);
        _ = Interlocked.Add(ref metrics.TrimCount, removed);
        return removed;
    }

    /// <summary>Clears all objects from a specific type's pool.</summary>
    /// <typeparam name="T">The poolable type.</typeparam>
    public int ClearPool<T>() where T : IPoolable
    {
        Type type = typeof(T);
        if (_poolDict.TryGetValue(type, out ObjectPool? pool))
        {
            int removed = pool.ClearType<T>();
            if (_metricsDict.TryGetValue(type, out PoolMetrics? metrics))
            {
                _ = Interlocked.Add(ref metrics.TotalDisposed, removed);
            }
            return removed;
        }
        return 0;
    }

    /// <summary>Clears all objects from all pools.</summary>
    public int ClearAllPools()
    {
        int totalRemoved = 0;

        foreach (KeyValuePair<Type, ObjectPool> kvp in _poolDict)
        {
            // Each of the manager's pools holds one type.
            int removed = kvp.Value.Clear();
            totalRemoved += removed;
            if (_metricsDict.TryGetValue(kvp.Key, out PoolMetrics? metrics))
            {
                _ = Interlocked.Add(ref metrics.TotalDisposed, removed);
            }
        }

        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Memory.PoolTrimmed))
        {
            DiagnosticsEvents.Write(DiagnosticsEvents.Memory.PoolTrimmed, new DiagnosticLog("FW.ObjectPoolManager:ClearAllPools", $"pool-trimmed removed={totalRemoved}"));
        }

        return totalRemoved;
    }

    /// <summary>
    /// Performs a health check on all pools and identifies unhealthy ones.
    /// </summary>
    /// <returns>
    /// The number of pools that failed this check, a first failing window included, plus the pools already
    /// unhealthy whose window had too few gets to be judged. Pools without a get since the previous check are not
    /// counted. This is not <see cref="UnhealthyPoolCount"/>, which counts two or more failures in a row.
    /// </returns>
    public int PerformHealthCheck()
    {
        int unhealthyCount = 0;

        foreach (KeyValuePair<Type, PoolMetrics> kvp in _metricsDict)
        {
            PoolMetrics metrics = kvp.Value;

            TypeCounts counts = metrics.ReadCounts();
            long lifetimeGets = counts.Gets;
            if (lifetimeGets == 0)
            {
                continue;
            }

            long lifetimeHits = counts.Hits;
            long lifetimeMisses = counts.Misses;
            long previousGets = Interlocked.Exchange(ref metrics.LastHealthGets, lifetimeGets);
            _ = Interlocked.Exchange(ref metrics.LastHealthHits, lifetimeHits);
            long previousMisses = Interlocked.Exchange(ref metrics.LastHealthMisses, lifetimeMisses);

            long windowGets = Math.Max(0, lifetimeGets - previousGets);
            long windowMisses = Math.Max(0, lifetimeMisses - previousMisses);

            if (windowGets == 0)
            {
                continue;
            }

            double windowMissRate = windowMisses / (double)windowGets;
            double lifetimeMissRate = lifetimeMisses / (double)lifetimeGets;

            if (windowGets < MinimumHealthSample)
            {
                if (metrics.ConsecutiveFailures >= UnhealthyFailures)
                {
                    unhealthyCount++;
                }

                continue;
            }

            long totalCreated = lifetimeMisses + Interlocked.Read(ref metrics.Preallocated);
            int maxCapacity = 0;
            if (_poolDict.TryGetValue(kvp.Key, out ObjectPool? pool))
            {
                maxCapacity = pool.GetMaxCapacity(kvp.Key);
            }

            bool isWarmingUp = maxCapacity > 0 && totalCreated <= maxCapacity;
            bool tooManyMisses = windowMissRate > FailureThreshold;
            _ = Interlocked.Exchange(ref metrics.LastJudgement, tooManyMisses && isWarmingUp ? PoolMetrics.Excused : PoolMetrics.Judged);

            if (tooManyMisses && !isWarmingUp)
            {
                int consecutiveFailures = Interlocked.Increment(ref metrics.ConsecutiveFailures);
                unhealthyCount++;

                this.EMIT_POOL_FAILURE_IF_NEEDED(
                    kvp.Key,
                    metrics,
                    windowGets,
                    windowMisses,
                    windowMissRate,
                    lifetimeGets,
                    lifetimeMissRate,
                    consecutiveFailures);
            }
            else
            {
                _ = Interlocked.Exchange(ref metrics.ConsecutiveFailures, 0);
                _ = Interlocked.Exchange(ref metrics.LastPoolFailureSeverity, 0);
            }
        }

        _ = Interlocked.Exchange(ref _lastHealthCheckUtc, DateTime.UtcNow.Ticks);

        return unhealthyCount;
    }

    /// <summary>
    /// Initialize all statistics for the pool manager.
    /// </summary>
    public void ResetStatistics()
    {
        // Capture snapshot before reset
        TypeCounts totals = this.ReadTotals();
        long gets = totals.Gets;
        long returns = totals.Returns;
        long hits = totals.Hits;
        long misses = totals.Misses;

        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Memory.PoolReturned))
        {
            string hitRateStr = (gets > 0 ? (hits / (double)gets * 100.0) : 0.0).ToString("0.00", CultureInfo.InvariantCulture);
            string uptimeStr = this.Uptime.TotalSeconds.ToString("0.000", CultureInfo.InvariantCulture);
            DiagnosticsEvents.Write(DiagnosticsEvents.Memory.PoolReturned, new DiagnosticLog("FW.ObjectPoolManager:ResetStatistics", $"reset-statistics phase=before-reset gets={gets} returns={returns} hits={hits} misses={misses} hit-rate={hitRateStr}% uptime-seconds={uptimeStr} pool-count={this.PoolCount}"));
        }

        // The created and disposed totals are manager-wide totals too, and the creation rate divides the created
        // total by the uptime restarted here: kept, they mixed the objects of the whole run into the new period.
        this.SetBaselines(this.SumOverTypes());
        this.RestartUptime();

        // Also reset statistics for all pools
        foreach (ObjectPool pool in _poolDict.Values)
        {
            pool.ResetStatistics();
        }

        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Memory.PoolReturned))
        {
            DiagnosticsEvents.Write(DiagnosticsEvents.Memory.PoolReturned, new DiagnosticLog("FW.ObjectPoolManager:ResetStatistics", "reset-statistics phase=reset-complete"));
        }
    }

    /// <summary>
    /// Gets or creates an <see cref="ObjectPool"/> for <typeparamref name="T"/>.
    /// </summary>
    /// <typeparam name="T"></typeparam>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ObjectPool GetOrCreatePool<T>() where T : IPoolable
    {
        Type type = typeof(T);

        // Fast path: pool already exists — return directly without touching _metricsDict.
        // Metrics are initialized on the slow path (pool creation) and via
        // InitializePoolAndMetricsFast which is called when _pools[id] is null.
        if (_poolDict.TryGetValue(type, out ObjectPool? existing))
        {
            return existing;
        }

        return this.CREATE_POOL_SLOW<T>(type);
    }

    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void THROW_NULL_OBJECT() => throw new ArgumentNullException("obj", "Object cannot be null.");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ObjectPool CREATE_POOL_SLOW<T>(Type type) where T : IPoolable
    {
        ObjectPool pool = new(_defaultMaxPoolSize, _threadCacheDepth, countTraffic: false);
        if (_poolDict.TryAdd(type, pool))
        {
            // Update peak pool count on new pool creation.
            int currentCount = _poolDict.Count;
            int observed;
            do
            {
                observed = _peakPoolCount;
                if (currentCount <= observed)
                {
                    break;
                }
            } while (Interlocked.CompareExchange(ref _peakPoolCount, currentCount, observed) != observed);

            _ = _metricsDict.GetOrAdd(type, _ => new PoolMetrics());
            return pool;
        }

        _ = _metricsDict.GetOrAdd(type, _ => new PoolMetrics());
        return _poolDict[type];
    }

    #endregion APIs

    #region Private Methods

    private void TRACK_SENTINEL(PoolSentinel sentinel)
    {
        lock (_sentinelTrackerLock)
        {
            Volatile.Write(ref _sentinelCreated, true);

            if (_trackedSentinels >= _sentinelPruneAt)
            {
                this.PRUNE_SENTINEL_TRACKER_LOCKED();
            }

            _sentinelTracker.Add(new WeakReference<PoolSentinel>(sentinel));
            _trackedSentinels++;
        }
    }

    private void PRUNE_SENTINEL_TRACKER_LOCKED()
    {
        // Keep only the sentinels of objects still rented: a returned or collected one is never reported again.
        System.Collections.Concurrent.ConcurrentBag<WeakReference<PoolSentinel>> kept = new();
        int survivors = 0;

        foreach (WeakReference<PoolSentinel> weakRef in _sentinelTracker)
        {
            if (weakRef.TryGetTarget(out PoolSentinel? sentinel) && !sentinel.IsReturned)
            {
                kept.Add(weakRef);
                survivors++;
            }
        }

        _sentinelTracker = kept;
        _trackedSentinels = survivors;
        _sentinelPruneAt = Math.Max(SentinelPruneMin, survivors * 2);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string GET_POOL_STATUS(int consecutiveFailures, PoolMetrics metrics, in TypeCounts counts)
    {
        if (consecutiveFailures >= UnhealthyFailures)
        {
            return "Unhealthy";
        }
        else if (consecutiveFailures == 1)
        {
            return "Fail (1)";
        }

        int judgement = Volatile.Read(ref metrics.LastJudgement);
        if (judgement != PoolMetrics.NotJudged)
        {
            return judgement == PoolMetrics.Excused ? "Warming" : "OK";
        }

        // No check has judged this pool yet.
        bool warming = counts.Misses > 0 &&
            (counts.Gets < MinimumHealthSample || counts.Misses / (double)counts.Gets > FailureThreshold);
        return warming ? "Warming" : "OK";
    }

    private void EMIT_POOL_FAILURE_IF_NEEDED(
        Type type,
        PoolMetrics metrics,
        long windowGets,
        long windowMisses,
        double windowMissRate,
        long lifetimeGets,
        double lifetimeMissRate,
        int consecutiveFailures)
    {
        int available = 0;
        if (_poolDict.TryGetValue(type, out ObjectPool? pool))
        {
            Dictionary<string, object> info = pool.GetTypeInfoByType(type);
            if (info.TryGetValue("AvailableCount", out object? value))
            {
                available = Convert.ToInt32(value, CultureInfo.InvariantCulture);
            }
        }

        long outstanding = metrics.SamplePeak();
        long peakOutstanding = Interlocked.Read(ref metrics.PeakOutstanding);
        long previousPeak = Interlocked.Exchange(ref metrics.LastHealthPeakOutstanding, peakOutstanding);
        bool capacityPressure = outstanding > 0 && available == 0 && peakOutstanding > previousPeak;

        int severity = capacityPressure ? 3 : windowMissRate >= ElevatedFailureThreshold ? 2 : 1;
        long nowTicks = DateTime.UtcNow.Ticks;
        long lastLogTicks = Interlocked.Read(ref metrics.LastPoolFailureLogUtcTicks);
        int lastSeverity = Volatile.Read(ref metrics.LastPoolFailureSeverity);
        bool cooldownElapsed = lastLogTicks == 0 ||
            new TimeSpan(nowTicks - lastLogTicks) >= s_poolFailureLogCooldown;

        if (!cooldownElapsed && severity <= lastSeverity)
        {
            return;
        }

        _ = Interlocked.Exchange(ref metrics.LastPoolFailureLogUtcTicks, nowTicks);
        _ = Interlocked.Exchange(ref metrics.LastPoolFailureSeverity, severity);

        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Memory.PoolFailure))
        {
            string wMissRateStr = windowMissRate.ToString("0.000", CultureInfo.InvariantCulture);
            string lMissRateStr = lifetimeMissRate.ToString("0.000", CultureInfo.InvariantCulture);
            DiagnosticsEvents.Write(DiagnosticsEvents.Memory.PoolFailure, new DiagnosticLog("FW.ObjectPoolManager:Internal",
                $"pool-failure type={FORMAT_TYPE_NAME(type)} window-gets={windowGets} window-misses={windowMisses} window-miss-rate={wMissRateStr} lifetime-gets={lifetimeGets} lifetime-miss-rate={lMissRateStr} available={available} outstanding={outstanding} peak-outstanding={peakOutstanding} consecutive-failures={consecutiveFailures} reason={(capacityPressure ? "capacity-pressure" : "high-window-miss-rate")}"));
        }
    }

    private static string FORMAT_TYPE_NAME(Type type)
    {
        if (!type.IsGenericType)
        {
            return type.Name;
        }

        string name = type.Name;
        int tick = name.IndexOf('`', StringComparison.Ordinal);
        if (tick >= 0)
        {
            name = name[..tick];
        }

        Type[] args = type.GetGenericArguments();
        string[] argNames = new string[args.Length];
        for (int i = 0; i < args.Length; i++)
        {
            argNames[i] = FORMAT_TYPE_NAME(args[i]);
        }

        return string.Concat(name, "<", string.Join(", ", argNames), ">");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PREALLOC_DEFAULT_FOR_NEW_POOL<T>(ObjectPool pool) where T : IPoolable, new()
    {
        int count = _config.DefaultPreallocate;
        if (count <= 0 || !_defaultPreallocatedTypes.TryAdd(typeof(T), 0))
        {
            return;
        }

        int allocated = pool.Prealloc<T>(count);
        if (allocated <= 0)
        {
            return;
        }

        PoolMetrics metrics = _metricsDict.GetOrAdd(typeof(T), _ => new PoolMetrics());
        _ = Interlocked.Add(ref metrics.Preallocated, allocated);

        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Memory.PoolExpanded))
        {
            DiagnosticsEvents.Write(DiagnosticsEvents.Memory.PoolExpanded, new DiagnosticLog("FW.ObjectPoolManager:Prealloc",
                $"prealloc type={FORMAT_TYPE_NAME(typeof(T))} requested={count} allocated={allocated}"));
        }
    }

    private double CALCULATE_P95(PoolMetrics metrics)
    {
        long[]? reservoir = metrics.LifetimeReservoir;
        if (reservoir == null)
        {
            return 0;
        }

        // Only the slots written so far hold samples: until the reservoir wraps, the rest are still zero and
        // would drag the percentile down. Each sample increments ReservoirIndex once, starting from 0.
        uint written = (uint)Volatile.Read(ref metrics.ReservoirIndex);
        int count = written >= (uint)reservoir.Length ? reservoir.Length : (int)written;
        if (count == 0)
        {
            return 0;
        }

        // Copy and sort for percentile calculation (diagnostic only, so allocation is OK)
        long[] samples = new long[count];
        Array.Copy(reservoir, samples, count);
        Array.Sort(samples);

        // Find the 95th percentile
        int index = (int)(samples.Length * 0.95);
        return samples[index] / (double)Stopwatch.Frequency * 1000.0;
    }

    #endregion Private Methods

    #region IDisposable

    /// <inheritdoc/>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _trimJob?.Dispose();
    }

    #endregion IDisposable
}
