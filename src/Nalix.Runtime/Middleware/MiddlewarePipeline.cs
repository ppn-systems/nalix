// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Middleware;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Framework.Memory.Objects;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Internal.Compilation;
using Nalix.Runtime.Internal.Pooling;
using Nalix.Runtime.Internal.Statistics;
using Nalix.Runtime.Routing;

namespace Nalix.Runtime.Middleware;

/// <summary>
/// Represents a thread-safe middleware pipeline responsible for processing packets
/// through inbound and outbound stages with configurable error handling.
/// </summary>
/// <typeparam name="TPacket">The packet type being processed by the pipeline.</typeparam>
internal sealed class MiddlewarePipeline<TPacket> where TPacket : IPacket
{
    #region Fields

    private readonly Lock _lock = new();
    private readonly List<MiddlewareEntry> _inbound = [];
    private readonly List<MiddlewareEntry> _outbound = [];
    private readonly List<MiddlewareEntry> _outboundAlways = [];
    private readonly HashSet<IPacketMiddleware<TPacket>> _registeredMiddlewares = [];
    private readonly List<MiddlewareStatistics> _middlewareStatistics = [];

    private bool _isSorted;
    private bool _continueOnError;

    private Action<Exception, Type>? _errorHandler;
    private PipelineSnapshot _snapshot = PipelineSnapshot.Empty;

    private static readonly ConcurrentDictionary<Type, MiddlewareMetadata> s_metadataCache = new();
    private static readonly ObjectPoolManager s_pool = ObjectPoolManager.Shared;

    // A free runner is with a thread, in the set of free runners or in the object pool. A thread keeps the one it used
    // last, so that a packet it dispatches and ends costs no shared write.
    [ThreadStatic]
    [SuppressMessage("Style", "IDE1006:Naming Styles", Justification = "Thread-static fields are prefixed t_.")]
    private static PooledPipelineContext? t_runner;

    // For the runners that do not go back to the thread they came from: a handler completed elsewhere, or a pipeline
    // that runs inside another on the same thread. No slot belongs to a thread, so a thread that ends takes none.
    private static readonly FreeSlots<PooledPipelineContext> s_freeRunners = new();

    private long _totalErrors;

    #endregion Fields

    #region APIs

    /// <summary>
    /// Gets a value indicating whether the pipeline has no middleware in any stage.
    /// </summary>
    public bool IsEmpty => Volatile.Read(ref _snapshot).IsEmpty;

    /// <summary>
    /// Gets the metrics for each individual middleware instance.
    /// </summary>
    public ReadOnlySpan<PerMiddlewareMetrics> MiddlewareMetrics
        => Array.ConvertAll(Volatile.Read(ref _snapshot).Statistics, static statistics => statistics.Read());

    /// <summary>
    /// Gets the aggregated metrics for the pipeline.
    /// </summary>
    public PipelineMetrics Metrics
    {
        get
        {
            this.Statistics.ReadTotals(out long active, out long executions, out long totalTicks, out long maxTicks);
            return new PipelineMetrics(active, executions, totalTicks, maxTicks, Interlocked.Read(ref _totalErrors));
        }
    }

    /// <summary>
    /// Gets the per-handler execution statistics, from which <see cref="Metrics"/> is derived.
    /// </summary>
    public DispatchStatistics Statistics { get; } = new();

    /// <summary>
    /// Clears all registered middleware.
    /// </summary>
    public void Clear()
    {
        lock (_lock)
        {
            _inbound.Clear();
            _outbound.Clear();
            _outboundAlways.Clear();
            _registeredMiddlewares.Clear();
            _middlewareStatistics.Clear();
            _isSorted = true;
            Volatile.Write(ref _snapshot, PipelineSnapshot.Empty);
        }
    }

    /// <summary>
    /// Registers middleware into the pipeline.
    /// </summary>
    /// <param name="middleware">Middleware instance.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="middleware"/> is null.</exception>
    /// <exception cref="InternalErrorException">Thrown when middleware is already registered.</exception>
    /// <exception cref="ArgumentOutOfRangeException">Thrown for unsupported stage metadata.</exception>
    public void Use(IPacketMiddleware<TPacket> middleware)
    {
        ArgumentNullException.ThrowIfNull(middleware);

        lock (_lock)
        {
            if (!_registeredMiddlewares.Add(middleware))
            {
                throw new InternalErrorException(
                    $"Middleware '{middleware.GetType().FullName}' already registered");
            }

            MiddlewareStatistics statistics = new(middleware.GetType());
            _middlewareStatistics.Add(statistics);

            MiddlewareMetadata metadata = GetMiddlewareMetadata(middleware.GetType());
            MiddlewareEntry entry = new(middleware, metadata.Order, statistics);

            switch (metadata.Stage)
            {
                case MiddlewareStage.Inbound:
                    _inbound.Add(entry);
                    break;
                case MiddlewareStage.Outbound:
                    (metadata.AlwaysExecute ? _outboundAlways : _outbound).Add(entry);
                    break;
                case MiddlewareStage.Both:
                    _inbound.Add(entry);
                    (metadata.AlwaysExecute ? _outboundAlways : _outbound).Add(entry);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(middleware));
            }

            _isSorted = false;
            this.REBUILD_SNAPSHOT_UNSAFE();
        }
    }

    /// <summary>
    /// Configures error handling behavior for middleware execution.
    /// </summary>
    /// <param name="continueOnError">Whether to continue the chain after middleware exceptions.</param>
    /// <param name="errorHandler">Optional callback invoked for middleware exceptions.</param>
    public void ConfigureErrorHandling(bool continueOnError, Action<Exception, Type>? errorHandler = null)
    {
        lock (_lock)
        {
            _continueOnError = continueOnError;
            _errorHandler = errorHandler;
            this.REBUILD_SNAPSHOT_UNSAFE();
        }
    }

    /// <summary>
    /// Executes the middleware pipeline for a packet context with a typed terminal handler.
    /// No per-packet delegate or closure is allocated; the terminal handler is invoked directly.
    /// </summary>
    /// <param name="context">Packet execution context.</param>
    /// <param name="dispatch">Dispatch options that own the terminal handler.</param>
    /// <param name="descriptor">Resolved packet handler descriptor.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A value task representing pipeline completion.</returns>
    public ValueTask ExecuteAsync(PacketContext<TPacket> context, PacketDispatchOptions<TPacket> dispatch, PacketHandler<TPacket> descriptor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(dispatch);

        HandlerStatistics statistics = descriptor.Statistics ?? this.Statistics.Untracked;
        context.Statistics = statistics;
        this.Statistics.Start();
        long startTicks = Stopwatch.GetTimestamp();

        PipelineSnapshot snapshot = Volatile.Read(ref _snapshot);
        if (snapshot.IsEmpty)
        {
            ValueTask handlerPending;
            try
            {
                handlerPending = dispatch.ExecuteTerminalHandler(descriptor, context, ct);
            }
            catch
            {
                RECORD_EXECUTION(statistics, startTicks);
                throw;
            }

            if (handlerPending.IsCompletedSuccessfully)
            {
#pragma warning disable CA1849 // Completed-success fast path; GetResult observes synchronous exceptions without blocking or allocating an async state machine.
                handlerPending.GetAwaiter().GetResult();
#pragma warning restore CA1849
                RECORD_EXECUTION(statistics, startTicks);
                return ValueTask.CompletedTask;
            }
            return AwaitPendingEmptyAsync(handlerPending, statistics, startTicks);
        }

        PooledPipelineContext runner = RENT_RUNNER();

        // Initialize for full pipeline execution.
        // Terminal handler info is stored as typed fields — no delegate allocation.
        ValueTask pending;
        try
        {
            runner.Initialize(this, snapshot, context, dispatch, descriptor, startTicks, ct);
            pending = runner.RunAsync();
        }
        catch
        {
            RECORD_EXECUTION(statistics, startTicks, RETURN_RUNNER(runner));
            throw;
        }

        if (pending.IsCompletedSuccessfully)
        {
            try
            {
#pragma warning disable CA1849 // Completed-success fast path; GetResult observes synchronous exceptions without blocking or allocating an async state machine.
                pending.GetAwaiter().GetResult();
#pragma warning restore CA1849
            }
            finally
            {
                RECORD_EXECUTION(statistics, startTicks, RETURN_RUNNER(runner));
            }

            return ValueTask.CompletedTask;
        }

        return AwaitPendingAsync(pending, runner, statistics, startTicks);

        static async ValueTask AwaitPendingAsync(ValueTask operation, PooledPipelineContext pooledRunner, HandlerStatistics statistics, long startTicks)
        {
            try
            {
                await operation.ConfigureAwait(false);
            }
            finally
            {
                RECORD_EXECUTION(statistics, startTicks, RETURN_RUNNER(pooledRunner));
            }
        }

        static async ValueTask AwaitPendingEmptyAsync(ValueTask operation, HandlerStatistics statistics, long startTicks)
        {
            try
            {
                await operation.ConfigureAwait(false);
            }
            finally
            {
                RECORD_EXECUTION(statistics, startTicks);
            }
        }
    }

    /// <inheritdoc/>
    public void RecordError() => Interlocked.Increment(ref _totalErrors);

    #endregion APIs

    #region Private Methods

    private static MiddlewareMetadata GetMiddlewareMetadata(Type middlewareType)
    {
        ArgumentNullException.ThrowIfNull(middlewareType);

        return s_metadataCache.GetOrAdd(middlewareType, static type =>
        {
            int order = 0;
            MiddlewareStage stage = MiddlewareStage.Inbound;
            bool alwaysExecute = false;

            if (Attribute.GetCustomAttribute(type, typeof(MiddlewareOrderAttribute))
                is MiddlewareOrderAttribute orderAttr)
            {
                order = orderAttr.Order;
            }

            if (Attribute.GetCustomAttribute(type, typeof(MiddlewareStageAttribute))
                is MiddlewareStageAttribute stageAttr)
            {
                stage = stageAttr.Stage;
                alwaysExecute = stageAttr.AlwaysExecute;
            }

            return new MiddlewareMetadata(order, stage, alwaysExecute);
        });
    }

    // endTicks is zero when no reading taken for a middleware marks the end of the execution.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RECORD_EXECUTION(HandlerStatistics statistics, long startTicks, long endTicks = 0)
        => statistics.Record(Stopwatch.GetElapsedTime(startTicks, endTicks != 0 ? endTicks : Stopwatch.GetTimestamp()).Ticks);

    private static CancellationTokenSource? CREATE_EXECUTION_TOKEN(CancellationToken inboundToken, CancellationToken rootToken, out CancellationToken effectiveToken)
    {
        if (inboundToken.CanBeCanceled)
        {
            if (!rootToken.CanBeCanceled || inboundToken.Equals(rootToken))
            {
                effectiveToken = inboundToken;
                return null;
            }

            CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(inboundToken, rootToken);
            effectiveToken = linked.Token;
            return linked;
        }

        effectiveToken = rootToken;
        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static PooledPipelineContext RENT_RUNNER()
    {
        PooledPipelineContext? runner = t_runner;
        if (runner is null)
        {
            return s_freeRunners.Take() ?? s_pool.Get<PooledPipelineContext>();
        }

        t_runner = null;
        return runner;
    }

    // Returns the end of the execution as the runner read it, or zero.
    private static long RETURN_RUNNER(PooledPipelineContext runner)
    {
        long endTicks = runner.EndTicks;
        runner.ResetForPool(); // Before another thread can see it.

        if (t_runner is null)
        {
            t_runner = runner;
        }
        else if (!s_freeRunners.TryPut(runner))
        {
            s_pool.Return<PooledPipelineContext>(runner);
        }

        return endTicks;
    }

    private void ENSURE_SORTED_UNSAFE()
    {
        if (_isSorted)
        {
            return;
        }

        _inbound.Sort(static (a, b) => a.Order.CompareTo(b.Order));
        _outbound.Sort(static (a, b) => b.Order.CompareTo(a.Order));
        _outboundAlways.Sort(static (a, b) => b.Order.CompareTo(a.Order));
        _isSorted = true;
    }

    private void REBUILD_SNAPSHOT_UNSAFE()
    {
        this.ENSURE_SORTED_UNSAFE();

        PipelineSnapshot snapshot = new(
            [.. _inbound], [.. _outbound], [.. _outboundAlways], _continueOnError, _errorHandler, [.. _middlewareStatistics]);

        Volatile.Write(ref _snapshot, snapshot);
    }

    #endregion Private Methods

    #region Nested Types

    private readonly record struct MiddlewareEntry(IPacketMiddleware<TPacket> Middleware, int Order, MiddlewareStatistics Statistics);

    private readonly record struct MiddlewareMetadata(int Order, MiddlewareStage Stage, bool AlwaysExecute);

    private sealed class PipelineSnapshot
    {
        #region Static Fields

        public static readonly PipelineSnapshot Empty = new([], [], [], continueOnError: false, errorHandler: null, []);

        #endregion Static Fields

        #region Constructors

        public PipelineSnapshot(MiddlewareEntry[] inbound, MiddlewareEntry[] outbound, MiddlewareEntry[] outboundAlways, bool continueOnError, Action<Exception, Type>? errorHandler, MiddlewareStatistics[] statistics)
        {
            this.Inbound = inbound;
            this.Outbound = outbound;
            this.OutboundAlways = outboundAlways;
            this.ContinueOnError = continueOnError;
            this.ErrorHandler = errorHandler;
            this.Statistics = statistics;
        }

        #endregion Constructors

        #region Properties

        public bool ContinueOnError { get; }

        public MiddlewareEntry[] Inbound { get; }

        public MiddlewareEntry[] Outbound { get; }

        public MiddlewareEntry[] OutboundAlways { get; }

        public Action<Exception, Type>? ErrorHandler { get; }

        public MiddlewareStatistics[] Statistics { get; }

        public bool IsEmpty => this.Inbound.Length == 0 && this.Outbound.Length == 0 && this.OutboundAlways.Length == 0;

        #endregion Properties
    }

    private sealed class PooledPipelineContext : IPoolable
    {
        #region Fields

        private bool _continueOnError;
        private CancellationToken _startToken;
        private CancellationToken _rootCt;

        // The token handed down the current stage so far. A middleware has no incoming token and usually
        // continues with next(context.CancellationToken), which would drop a narrower token that an earlier
        // middleware passed on (TimeoutMiddleware's timeout token, for one). Such a step keeps this token.
        private CancellationToken _flowToken;
        private PacketContext<TPacket>? _context;
        private MiddlewareEntry[] _middlewares = [];
        private Action<Exception, Type>? _errorHandler;

        private Func<CancellationToken, ValueTask>? _final;

        // Counts step entries in this execution. continueOnError compares it to tell whether a
        // failing middleware already called next, so the rest of the chain is not run a second time.
        private long _stepEntries;

        // The start of the execution, which is also the start of a middleware that is the first step. That middleware
        // ends last, so its end is the end of the execution: kept here, zero while there is none.
        private long _startTicks;
        private long _endTicks;

        // The failure that came out of the end of the current stage (the handler, or the stage after it).
        // continueOnError only covers a middleware's own failure: a middleware that just passes this one
        // along must neither swallow it nor be blamed for it.
        private Exception? _downstreamFailure;

        // The step delegates are bound to this instance and index only, so they are kept across rents.
        [SkipClean]
        private Func<CancellationToken, ValueTask>[] _steps = [];

        // Full pipeline state — typed terminal handler (no delegate allocation).
        private MiddlewarePipeline<TPacket>? _owner;
        private PipelineSnapshot? _snapshot;
        private PipelineStage _currentStage;
        private PacketDispatchOptions<TPacket>? _dispatch;
        private PacketHandler<TPacket> _handler;

        #endregion Fields

        #region APIs

        public long EndTicks => _endTicks;

        public void Initialize(
            MiddlewarePipeline<TPacket> owner,
            PipelineSnapshot snapshot,
            PacketContext<TPacket> context,
            PacketDispatchOptions<TPacket> dispatch,
            PacketHandler<TPacket> handler,
            long startTicks,
            CancellationToken ct)
        {
            _owner = owner;
            _snapshot = snapshot;
#pragma warning disable NALIX076 // MiddlewarePipeline intentionally holds context during execution; cleared in ResetForPool.
            _context = context;
#pragma warning restore NALIX076
            _dispatch = dispatch;
            _handler = handler;
            _startTicks = startTicks;
            _rootCt = ct;
            _startToken = ct;
            _continueOnError = snapshot.ContinueOnError;
            _errorHandler = snapshot.ErrorHandler;

            this.SET_STAGE(PipelineStage.Inbound);
        }

        public void ResetForPool()
        {
            _middlewares = [];
            _context = null;
            _final = null;
            _stepEntries = 0;
            _startTicks = 0;
            _endTicks = 0;
            _downstreamFailure = null;
            _startToken = default;
            _rootCt = default;
            _flowToken = default;
            _continueOnError = false;
            _errorHandler = null;
            _owner = null;
            _snapshot = null;
            _dispatch = null;
            _handler = default;
            _currentStage = PipelineStage.None;
        }

        public ValueTask RunAsync() => _steps[0](_startToken);

        #endregion APIs

        #region Private Methods

        private void SET_STAGE(PipelineStage stage)
        {
            _currentStage = stage;
            _flowToken = _startToken;
            _middlewares = stage switch
            {
                PipelineStage.Inbound => _snapshot!.Inbound,
                PipelineStage.OutboundAlways => _snapshot!.OutboundAlways,
                PipelineStage.Outbound => _snapshot!.Outbound,
                PipelineStage.None or
                PipelineStage.Mid or
                PipelineStage.Finished => throw new UnreachableException($"Unsupported pipeline stage: {stage}."),
                _ => []
            };

            this.ENSURE_STEPS(_middlewares.Length + 1);
        }

        private void ENSURE_STEPS(int requiredLength)
        {
            if (_steps.Length >= requiredLength)
            {
                return;
            }

            int currentLength = _steps.Length;
            Array.Resize(ref _steps, requiredLength);

            for (int i = currentLength; i < requiredLength; i++)
            {
                int index = i;
                _steps[i] = token => this.INVOKE_ASYNC(index, token);
            }
        }

        private ValueTask INVOKE_ASYNC(int index, CancellationToken token)
        {
            long stepEntry = ++_stepEntries;
            token = this.RESOLVE_STEP_TOKEN(token);

            if ((uint)index >= (uint)_middlewares.Length)
            {
                // Last step in current stage
                ValueTask tail;
                try
                {
                    if (_currentStage == PipelineStage.Mid)
                    {
                        Func<CancellationToken, ValueTask>? final = _final;
                        tail = final is null ? ValueTask.CompletedTask : final(token);
                    }
                    else
                    {
                        tail = this.TRANSITION_ASYNC(token);
                    }
                }
                catch (Exception ex) when (_continueOnError && ExceptionClassifier.IsNonFatal(ex))
                {
                    _downstreamFailure = ex;
                    throw;
                }

                return tail.IsCompletedSuccessfully || !_continueOnError ? tail : MARK_DOWNSTREAM_FAILURE_ASYNC(this, tail);
            }

            PacketContext<TPacket>? context = _context;
            if (context is null)
            {
                return ValueTask.FromException(
                    new InternalErrorException("Middleware pipeline runner is not initialized."));
            }

            MiddlewareEntry entry = _middlewares[index];
            Func<CancellationToken, ValueTask> next = _steps[index + 1];

            long startTicks = stepEntry == 1 ? _startTicks : Stopwatch.GetTimestamp();

            try
            {
                ValueTask pending = entry.Middleware.InvokeAsync(context, next);
                if (pending.IsCompletedSuccessfully)
                {
                    this.RECORD(entry.Statistics, startTicks, stepEntry);
                    return pending;
                }

                if (!_continueOnError)
                {
                    return AWAIT_AND_RECORD_ASYNC(this, pending, entry, startTicks, stepEntry);
                }

                return AWAIT_WITH_CONTINUE_AND_RECORD_ASYNC(this, pending, entry, next, token, startTicks, stepEntry);
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                if (_continueOnError && ReferenceEquals(ex, _downstreamFailure))
                {
                    // Not this middleware's failure: it only passed on what the handler or a later stage threw.
                    return ValueTask.FromException(ex);
                }

                this.RECORD_FAILURE(entry.Statistics);

                if (!_continueOnError)
                {
                    return ValueTask.FromException(ex);
                }

                _errorHandler?.Invoke(ex, entry.Middleware.GetType());

                // Skip only the failing middleware: if it already entered next, the rest of the chain has run.
                return _stepEntries == stepEntry ? next(token) : ValueTask.CompletedTask;
            }
        }

        private CancellationToken RESOLVE_STEP_TOKEN(CancellationToken token)
        {
            if (!token.CanBeCanceled || token.Equals(_rootCt) || (_context is not null && token.Equals(_context.CancellationToken)))
            {
                return _flowToken;
            }

            _flowToken = token;
            return token;
        }

        private ValueTask TRANSITION_ASYNC(CancellationToken token)
        {
            switch (_currentStage)
            {
                case PipelineStage.Inbound:
                    return this.EXECUTE_HANDLER_FULL_ASYNC(token);
                case PipelineStage.OutboundAlways:
                    if (!_context!.SkipOutbound && !token.IsCancellationRequested)
                    {
                        this.SET_STAGE(PipelineStage.Outbound);
                        return this.RunAsync();
                    }
                    else
                    {
                        _currentStage = PipelineStage.Finished;
                        return default;
                    }

                case PipelineStage.Outbound:
                    _currentStage = PipelineStage.Finished;
                    return default;
                case PipelineStage.None:
                case PipelineStage.Mid:
                case PipelineStage.Finished:
                default:
                    return default;
            }
        }

        private ValueTask EXECUTE_HANDLER_FULL_ASYNC(CancellationToken inboundCt)
        {
            CancellationTokenSource? linkedCts = CREATE_EXECUTION_TOKEN(inboundCt, _rootCt, out CancellationToken handlerCt);

            // Direct terminal handler invocation — no delegate allocation.
            // A synchronous throw is converted to a faulted task so OutboundAlways still runs.
            ValueTask handlerPending;
            try
            {
                handlerPending = _dispatch!.ExecuteTerminalHandler(_handler, _context!, handlerCt);
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                handlerPending = ValueTask.FromException(ex);
            }

            if (handlerPending.IsCompletedSuccessfully)
            {
#pragma warning disable CA1849 // Completed-success fast path.
                handlerPending.GetAwaiter().GetResult();
#pragma warning restore CA1849
                linkedCts?.Dispose();

                this.SET_STAGE(PipelineStage.OutboundAlways);
                return this.RunAsync();
            }

            return AWAIT_HANDLER_AND_OUTBOUND_ASYNC(this, handlerPending, handlerCt, linkedCts);

            static async ValueTask AWAIT_HANDLER_AND_OUTBOUND_ASYNC(
                PooledPipelineContext runner, ValueTask handler, CancellationToken handlerCt, CancellationTokenSource? linkedCts)
            {
                OperationCanceledException? cancelled = null;
                ExceptionDispatchInfo? failure = null;
                try
                {
                    try
                    {
                        await handler.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException ex) when (handlerCt.IsCancellationRequested)
                    {
                        // Still run OutboundAlways below, but propagate the cancellation once it
                        // completes so callers (e.g. TimeoutMiddleware) can observe and react to it.
                        cancelled = ex;
                    }
                    catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                    {
                        // OutboundAlways must run for handler failures too; rethrow after it completes.
                        failure = ExceptionDispatchInfo.Capture(ex);
                    }

                    runner.SET_STAGE(PipelineStage.OutboundAlways);
                    await runner.RunAsync().ConfigureAwait(false);

                    failure?.Throw();

                    if (cancelled is not null)
                    {
                        throw cancelled;
                    }
                }
                finally
                {
                    linkedCts?.Dispose();
                }
            }
        }

        private static async ValueTask AWAIT_WITH_CONTINUE_AND_RECORD_ASYNC(
            PooledPipelineContext runner,
            ValueTask pending,
            MiddlewareEntry entry,
            Func<CancellationToken, ValueTask> next,
            CancellationToken token,
            long startTicks,
            long stepEntry)
        {
            try
            {
                await pending.ConfigureAwait(false);
                runner.RECORD(entry.Statistics, startTicks, stepEntry);
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex) && !ReferenceEquals(ex, runner._downstreamFailure))
            {
                // A failure that only passed through this middleware from the handler or a later stage is
                // not filtered here and keeps propagating, so callers (e.g. TimeoutMiddleware) can see it.
                runner.RECORD_FAILURE(entry.Statistics);
                runner._errorHandler?.Invoke(ex, entry.Middleware.GetType());

                // Skip only the failing middleware: if it already entered next, the rest of the chain has run.
                if (runner._stepEntries == stepEntry)
                {
                    await next(token).ConfigureAwait(false);
                }
            }
        }

        private static async ValueTask MARK_DOWNSTREAM_FAILURE_ASYNC(PooledPipelineContext runner, ValueTask pending)
        {
            try
            {
                await pending.ConfigureAwait(false);
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                runner._downstreamFailure = ex;
                throw;
            }
        }

        private static async ValueTask AWAIT_AND_RECORD_ASYNC(PooledPipelineContext runner, ValueTask pending, MiddlewareEntry entry, long startTicks, long stepEntry)
        {
            try
            {
                await pending.ConfigureAwait(false);
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                // Count it like a synchronous throw, but only when this middleware failed before entering
                // next: a failure further down the chain was already counted where it happened.
                if (runner._stepEntries == stepEntry)
                {
                    runner.RECORD_FAILURE(entry.Statistics);
                }

                throw;
            }

            runner.RECORD(entry.Statistics, startTicks, stepEntry);
        }

        // A middleware that finished without failing: its execution, and for the first step also the end of the whole.
        private void RECORD(MiddlewareStatistics statistics, long startTicks, long stepEntry)
        {
            long endTicks = Stopwatch.GetTimestamp();
            statistics.Record(Stopwatch.GetElapsedTime(startTicks, endTicks).Ticks);

            if (stepEntry == 1)
            {
                _endTicks = endTicks;
            }
        }

        // A failure of a middleware's own counts for it and for the whole pipeline.
        private void RECORD_FAILURE(MiddlewareStatistics statistics)
        {
            statistics.RecordError();
            _owner?.RecordError();
        }

        #endregion Private Methods

        private enum PipelineStage
        {
            None,
            Inbound,
            Mid,
            OutboundAlways,
            Outbound,
            Finished
        }
    }

    #endregion Nested Types
}
