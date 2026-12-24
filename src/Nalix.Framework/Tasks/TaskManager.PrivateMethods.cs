// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Concurrency;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Identity;
using Nalix.Framework.Options;

namespace Nalix.Framework.Tasks;

public partial class TaskManager
{
    #region Internal Cleanup

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private void CLEANUP_WORKERS()
    {
        if (_disposed)
        {
            return;
        }

        // Cleanup only removes workers that already completed and stayed alive long
        // enough for their RetainFor window to expire.
        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (KeyValuePair<ISnowflake, WorkerState> kv in _workers)
        {
            WorkerState st = kv.Value;
            TimeSpan? keep = st.Options.RetainFor;

            if (!st.HasCompleted)
            {
                continue;
            }

            if (keep is null || keep <= TimeSpan.Zero)
            {
                continue;
            }

            if (st.IsRunning)
            {
                continue;
            }

            if (now - st.CompletedUtc < keep.Value)
            {
                continue;
            }

            if (_workers.TryRemove(st.Id, out _))
            {
                if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Dispatcher))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Dispatcher, new DiagnosticLog("FW.TaskManager:Cleanup", $"cleanup-remove-ok id={st.Id}"));
                }
                try
                {
                    st.Cts.Dispose();
                }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                {
                    if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                    {
                        DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Cleanup", $"cleanup-cts-dispose-error id={st.Id}", ex));
                    }
                }

                this.TRY_DISPOSE_GROUP_GATE_IF_UNUSED(st.Group);
            }
        }
    }

    #endregion Internal Cleanup

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void EXECUTE_WORKER_SAFE<TState>(Action<TState>? w, TState? s, string? n)
    {
        try
        {
            _metrics.WorkerStarted();

            w!(s!);
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            _metrics.WorkerFailed();
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", $"worker-failed name={n ?? "-"}", ex));
            }
        }
        finally
        {
            _metrics.WorkerStopped();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private void ENQUEUE_WORKER(WorkerState worker)
    {
        worker.MarkScheduled();
        long sequence = Interlocked.Increment(ref _workerScheduleSequence);
        (int priorityKey, long sequence) priority = (-(int)worker.Options.Priority, sequence);

        // Read the token before the dispatcher can see the worker: it may run it to its end and dispose the source
        // before this method returns, and CancellationTokenSource.Token then throws.
        CancellationToken token = worker.Cts.Token;

        lock (_pendingWorkersLock)
        {
            _pendingWorkers.Enqueue(worker, priority);
        }

        _ = _pendingWorkersSignal.Release();

        // A worker cancelled while queued never runs, but the dispatcher only reaches it once a global slot frees up,
        // which may be never: take it out of the queue as soon as it is cancelled. Registered after the enqueue, so a
        // token that is already cancelled (the callback then runs here) finds the worker to remove.
        CancellationTokenRegistration registration = token.UnsafeRegister(
            static state =>
            {
                (TaskManager manager, WorkerState queued) = ((TaskManager, WorkerState))state!;
                manager.REMOVE_CANCELLED_QUEUED_WORKER(queued);
            },
            (this, worker));

        lock (_pendingWorkersLock)
        {
            worker.QueuedCancellation = registration;
        }
    }

    /// <summary>
    /// Finishes a worker cancelled while it waited in the queue, unless the dispatcher already took it (it then sees
    /// the cancellation itself and never runs the work).
    /// </summary>
    private void REMOVE_CANCELLED_QUEUED_WORKER(WorkerState worker)
    {
        lock (_pendingWorkersLock)
        {
            if (!_pendingWorkers.Remove(worker, out _, out _))
            {
                return;
            }
        }

        // It held no global or group slot. Its queue signal stays released: the dispatcher wakes once more, finds
        // nothing to start for it and returns the slot it took for the attempt.
        worker.MarkCancelledBeforeStart();
        this.RETAIN_OR_REMOVE(worker);
        worker.MarkNeverStarted();
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private bool TRY_START_WORKER_FAST(WorkerState worker)
    {
        lock (_pendingWorkersLock)
        {
            if (_pendingWorkers.Count != 0)
            {
                return false;
            }

            if (!_globalConcurrencyGate.Wait(0))
            {
                return false;
            }

            worker.MarkScheduled(); // Mark even for fast-start so wait time is 0
        }

        try
        {
            this.START_WORKER_EXECUTION(worker);
        }
        catch
        {
            // Start failed before the worker body owned the global permit: return it and drop the worker.
            this.RELEASE_GLOBAL_GATE();
            _ = _workers.TryRemove(worker.Id, out _);
            worker.MarkNeverStarted();
            worker.Cts.Dispose();
            this.TRY_DISPOSE_GROUP_GATE_IF_UNUSED(worker.Group);
            throw;
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private async Task WORKER_DISPATCH_LOOP_ASYNC(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _pendingWorkersSignal.WaitAsync(ct).ConfigureAwait(false);
                await _globalConcurrencyGate.WaitAsync(ct).ConfigureAwait(false);

                WorkerState? worker = null;

                try
                {
                    CancellationTokenRegistration queuedCancellation = default;
                    lock (_pendingWorkersLock)
                    {
                        if (_pendingWorkers.Count > 0)
                        {
                            worker = _pendingWorkers.Dequeue();
                            queuedCancellation = worker.QueuedCancellation;
                        }
                    }

                    if (worker is null)
                    {
                        this.RELEASE_GLOBAL_GATE();
                        continue;
                    }

                    // Out of the queue now: a later cancellation is the running worker's to observe.
                    _ = queuedCancellation.Unregister();

                    this.START_WORKER_EXECUTION(worker);
                }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                {
                    this.RELEASE_GLOBAL_GATE();

                    if (worker is not null)
                    {
                        worker.MarkError(ex);
                        _metrics.WorkerFailed();
                        this.RETAIN_OR_REMOVE(worker);
                        worker.MarkNeverStarted();
                    }

                    if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                    {
                        DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", "worker-dispatch-error", ex));
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", "dispatch-loop-error", ex));
                }
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private void ADJUST_GROUP_CONCURRENCY(string group, int newLimit)
    {
        if (string.IsNullOrWhiteSpace(group))
        {
            return;
        }

        lock (_groupGatesLock)
        {
            if (_groupGates.TryGetValue(group, out WorkerGroupGate? gate))
            {
                gate.Adjust(newLimit);
                gate.SetAtRuntime = true;
            }
            else
            {
                _ = _groupGates.TryAdd(group, new WorkerGroupGate(newLimit) { SetAtRuntime = true });
            }
        }

        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Dispatcher))
        {
            DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Dispatcher, new DiagnosticLog("FW.TaskManager:Internal", $"group-concurrency-adjusted group={group} new-limit={newLimit}"));
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private void START_WORKER_EXECUTION(WorkerState st)
    {
        string name = st.Name;
        string group = st.Group;
        ISnowflake id = st.Id;
        IWorkerOptions options = st.Options;
        CancellationTokenSource cts = st.Cts;

        WorkerGroupGate? gate = null;
        if (options.GroupConcurrencyLimit is int cap && cap > 0)
        {
            lock (_groupGatesLock)
            {
                gate = _groupGates.GetOrAdd(group, static (_, capacity) => new WorkerGroupGate(capacity), cap);
                if (gate.Capacity != cap && !gate.SetAtRuntime)
                {
                    throw new InvalidOperationException(
                        $"Worker group '{group}' already uses concurrency limit {gate.Capacity}, which conflicts with requested limit {cap}.");
                }
            }
        }
        else if (_groupGates.TryGetValue(group, out WorkerGroupGate? runtimeGate) && runtimeGate.SetAtRuntime)
        {
            // A limit set with SetGroupConcurrencyLimit applies to every worker of the group, including workers
            // whose options declare no limit of their own.
            gate = runtimeGate;
        }

        if (options.OSPriority is ThreadPriority osPriority)
        {
            // Reported before the launch, here and below: a subscriber that throws then fails the start while the caller
            // still owns the global permit, and the work never runs.
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Started))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Started, new DiagnosticLog("FW.TaskManager", $"worker-start-dedicated id={id} name={name} group={group} os-priority={osPriority} tag={options.Tag ?? "-"}"));
            }
            else if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Dispatcher))
            {
                _startLog.Record(group, options.Priority, options.Tag ?? "-");
            }

            TaskCompletionSource tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            st.Task = tcs.Task;

            Thread thread = new(() =>
            {
                try
                {
                    Thread.CurrentThread.Priority = osPriority;

                    if (options.ProcessorAffinity is int coreIndex)
                    {
                        ThreadAffinity.PinCurrentThread(coreIndex, name);
                    }

                    Task execution = this.EXECUTE_WORKER_ASYNC(st, gate, cts, leaveStartingThread: false);
                    if (execution.IsCompletedSuccessfully)
                    {
                        _ = tcs.TrySetResult();
                        return;
                    }

                    _ = execution.ContinueWith(static (task, state) =>
                    {
                        if (state is not TaskCompletionSource source)
                        {
                            return;
                        }

                        if (task.IsCanceled)
                        {
                            _ = source.TrySetCanceled();
                            return;
                        }

                        if (task.Exception?.GetBaseException() is Exception ex)
                        {
                            _ = source.TrySetException(ex);
                            return;
                        }

                        _ = source.TrySetResult();
                    }, tcs, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                {
                    _ = tcs.TrySetException(ex);
                }
            })
            {
                IsBackground = true,
                Name = name
            };
            thread.Start();
        }
        else
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Started))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Started, new DiagnosticLog("FW.TaskManager", $"worker-start id={id} name={name} group={group} priority={options.Priority} tag={options.Tag ?? "-"}"));
            }
            else if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Dispatcher))
            {
                _startLog.Record(group, options.Priority, options.Tag ?? "-");
            }

            st.Task = this.EXECUTE_WORKER_ASYNC(st, gate, cts, leaveStartingThread: true);
        }
    }

    private async Task EXECUTE_WORKER_ASYNC(WorkerState st, WorkerGroupGate? gate, CancellationTokenSource cts, bool leaveStartingThread)
    {
        if (leaveStartingThread)
        {
            // Leave the thread that started the worker first: that is the ScheduleWorker caller on the fast path and
            // the dispatch loop for a queued worker, and a work delegate with a synchronous prefix would otherwise
            // block the caller or stop the dispatcher from starting other queued workers into free slots.
            // A dedicated-thread worker stays on the thread created for it.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        }

        string name = st.Name;
        string group = st.Group;
        ISnowflake id = st.Id;
        IWorkerOptions options = st.Options;

        bool acquired = false;
        bool globalPermitReturned = false;
        bool startedExecution = false;
        CancellationToken ct = cts.Token;
        bool completedSuccessfully = false;
        bool wasCancelled = false;
        bool rejected = false;
        Exception? failure = null;
        long executionStartTicks = 0;

        try
        {
            if (gate is not null)
            {
                if (options.TryAcquireSlotImmediately)
                {
                    acquired = await gate.SemaphoreSlim.WaitAsync(0, ct)
                                                       .ConfigureAwait(false);
                    if (!acquired)
                    {
                        // The work never runs, so the finally block must not report it as completed.
                        rejected = true;

                        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                        {
                            DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager", $"worker-reject name={name} group={group} error=group-cap"));
                        }

                        _ = _workers.TryRemove(id, out _);
                        try
                        {
                            cts.Dispose();
                        }
                        catch (ObjectDisposedException) { }
                        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                        {
                            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                            {
                                DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager", $"cts-dispose-error-reject id={id}", ex));
                            }
                        }

                        return;
                    }
                }
                else if (gate.SemaphoreSlim.Wait(0))
                {
                    acquired = true;
                }
                else
                {
                    // Waiting for the group's slot must not hold a global slot too: a queued group worker would
                    // otherwise keep a MaxWorkers permit while it runs nothing and starve the workers of other groups.
                    // Hand the permit back while waiting and take one again before running.
                    if (!st.BypassesGlobalGate)
                    {
                        globalPermitReturned = true;
                        this.RELEASE_GLOBAL_GATE();
                    }

                    await gate.SemaphoreSlim.WaitAsync(ct)
                                            .ConfigureAwait(false);
                    acquired = true;

                    if (globalPermitReturned)
                    {
                        await _globalConcurrencyGate.WaitAsync(ct)
                                                    .ConfigureAwait(false);
                        globalPermitReturned = false;
                    }
                }
            }

            // A worker cancelled while it waited in the queue or on its group gate never runs.
            ct.ThrowIfCancellationRequested();

            st.MarkStart();
            startedExecution = true;

            _metrics.WorkerStarted();

            if (_options.IsEnableLatency)
            {
                long waitTicks = DateTimeOffset.UtcNow.UtcDateTime.Ticks - st.ScheduledUtc.UtcTicks;
                _metrics.RecordWorkerWait(waitTicks);
            }

            executionStartTicks = _options.IsEnableLatency ? Stopwatch.GetTimestamp() : 0;

            // A timeout past the timer range (about 49.7 days) cannot be armed by CancelAfter; it is treated as none.
            // The context reports cancellation from the same token the work gets, so a worker that polls
            // IWorkerContext.IsCancellationRequested also stops when its execution timeout elapses.
            if (options.ExecutionTimeout is { } to && to > TimeSpan.Zero && to <= TimerLimits.MaxDuration)
            {
                using CancellationTokenSource wcts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wcts.CancelAfter(to);
                await st.Work(new WorkerContext(st, wcts.Token), wcts.Token).ConfigureAwait(false);
            }
            else
            {
                await st.Work(new WorkerContext(st, ct), ct).ConfigureAwait(false);
            }

            completedSuccessfully = true;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            wasCancelled = true;
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            failure = ex;
            this.RECORD_WORKER_FAILURE(id, name, ex);
        }
        catch (Exception ex) when (!ExceptionClassifier.IsNonFatal(ex))
        {
            // Recorded as a failure like any other, but never swallowed: it faults the worker's task.
            failure = ex;
            this.RECORD_WORKER_FAILURE(id, name, ex);
            throw;
        }
        finally
        {
            if (failure is not null)
            {
                st.MarkError(failure);
            }
            else if (completedSuccessfully || (wasCancelled && startedExecution))
            {
                st.MarkStop();
            }
            else if (wasCancelled)
            {
                // Cancelled while still queued or waiting on its group gate: it never ran, but it is
                // finished, so stamp completion (without counting a run) or cleanup never removes it.
                st.MarkCancelledBeforeStart();
            }

            // The slots and counters below are owed whatever the callback, or a subscriber to the events written here,
            // throws: each step sits in the finally block of the one before it.
            try
            {
                try
                {
                    if (failure is null)
                    {
                        // A worker that never started (rejected, or cancelled before it ran) did not complete.
                        if (!rejected && startedExecution)
                        {
                            options.OnCompleted?.Invoke(st);
                        }
                    }
                    else
                    {
                        options.OnFailed?.Invoke(st, failure);
                    }
                }
                catch (Exception cbex) when (ExceptionClassifier.IsNonFatal(cbex))
                {
                    _metrics.WorkerFailed();

                    if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                    {
                        DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", $"worker-callback-error id={id}", cbex));
                    }
                }
            }
            finally
            {
                try
                {
                    if (gate is not null && acquired)
                    {
                        try
                        {
                            gate.Release();
                        }
                        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                        {
                            _metrics.WorkerFailed();

                            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                            {
                                DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", $"gate-release-error id={id}", ex));
                            }
                        }
                    }
                }
                finally
                {
                    if (startedExecution)
                    {
                        _metrics.WorkerStopped();

                        if (_options.IsEnableLatency && executionStartTicks != 0)
                        {
                            long elapsedTicks = Stopwatch.GetTimestamp() - executionStartTicks;
                            _metrics.RecordWorkerRun(elapsedTicks);
                        }
                    }

                    try
                    {
                        this.RETAIN_OR_REMOVE(st);
                    }
                    finally
                    {
                        if (!st.BypassesGlobalGate && !globalPermitReturned)
                        {
                            this.RELEASE_GLOBAL_GATE();
                        }
                    }
                }
            }
        }
    }

    /// <summary>Counts a worker whose work threw and reports it.</summary>
    private void RECORD_WORKER_FAILURE(ISnowflake id, string name, Exception ex)
    {
        _metrics.WorkerFailed();

        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
        {
            DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", $"worker-error id={id} name={name}", ex));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RELEASE_GLOBAL_GATE()
    {
        // Check if we need to 'steal' this permit to satisfy a pending limit reduction
        int def = Volatile.Read(ref _concurrencyDeficiency);
        while (def > 0)
        {
            if (Interlocked.CompareExchange(ref _concurrencyDeficiency, def - 1, def) == def)
            {
                // Permit consumed by the deficiency, don't release to semaphore
                return;
            }
            def = Volatile.Read(ref _concurrencyDeficiency);
        }

        // No deficiency, return the permit to the global pool. The gate is disposed by Dispose()
        // while workers may still be finishing, so a late release must be a no-op.
        try
        {
            _ = _globalConcurrencyGate.Release();
        }
        catch (ObjectDisposedException) when (_disposed) { }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private void RETAIN_OR_REMOVE(WorkerState st)
    {
        TimeSpan? keep = st.Options.RetainFor;
        // If retention is disabled, remove the worker as soon as it finishes.
        if (keep is null || keep <= TimeSpan.Zero)
        {
            _ = _workers.TryRemove(st.Id, out _);

            try
            {
                st.Cts.Dispose();
            }
            catch (ObjectDisposedException) { }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Cleanup", $"retain-cts-dispose-error id={st.Id}", ex));
                }
            }

            this.TRY_DISPOSE_GROUP_GATE_IF_UNUSED(st.Group);

            return;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private void TRY_DISPOSE_GROUP_GATE_IF_UNUSED(string group)
    {
        WorkerGroupGate? removedGate;
        lock (_groupGatesLock)
        {
            foreach (WorkerState other in _workers.Values)
            {
                if (string.Equals(other.Group, group, StringComparison.Ordinal))
                {
                    return;
                }
            }

            // A limit set through SetGroupConcurrencyLimit outlives the group's workers: dropping the gate here
            // would let the next worker recreate it with the limit its own options declare.
            if (_groupGates.TryGetValue(group, out WorkerGroupGate? idleGate) && idleGate.SetAtRuntime)
            {
                return;
            }

            _ = _groupGates.TryRemove(group, out removedGate);
        }

        if (removedGate is not null)
        {
            try
            {
                removedGate.SemaphoreSlim.Dispose();
                if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Dispatcher))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Dispatcher, new DiagnosticLog("FW.TaskManager:Internal", $"group-gate-dispose-ok group={group}"));
                }
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", $"gate-dispose-error-retain group={group}", ex));
                }
            }
        }
    }

    /// <summary>
    /// Optional replacement for the process CPU measurement. Read on every monitor tick; <see langword="null"/> in production.
    /// Exists so tests can drive the scale-up/scale-down decisions deterministically instead of burning real CPU.
    /// </summary>
    internal Func<double>? CpuUsageSampler { get; set; }

    private async Task MONITOR_CONCURRENCY_ASYNC(IWorkerContext ctx, CancellationToken ct)
    {
        TaskManagerOptions options = _options;

        // ThresholdHighCpu and ThresholdLowCpu are already expressed on the normalized [0, 100]% host scale.
        ConcurrencyAdjustmentPolicy policy = new(options.ThresholdHighCpu, options.ThresholdLowCpu, options.AdjustmentStreakRequired);
        double threshHigh = options.ThresholdHighCpu;

        // Khởi tạo baseline CPU trước khi vòng lặp bắt đầu
        _cpuUsage.Initialize();

        while (!ct.IsCancellationRequested && options.DynamicAdjustmentEnabled)
        {
            try
            {
                Func<double>? sampler = this.CpuUsageSampler;
                double cpuUsage = sampler is null ? _cpuUsage.MeasurePercent(options.CpuWarmupDuration) : sampler();

                if (cpuUsage > threshHigh)
                {
                    if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Dispatcher))
                    {
                        string usageStr = cpuUsage.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        string thresholdStr = threshHigh.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Dispatcher, new DiagnosticLog("FW.TaskManager:Internal", $"cpu-high usage={usageStr} threshold={thresholdStr}"));
                    }
                }

                int currentLimit = _currentConcurrencyLimit;
                int newLimit = policy.NextLimit(cpuUsage, currentLimit, options.MaxWorkers);
                if (newLimit != currentLimit)
                {
                    this.ADJUST_CONCURRENCY(newLimit);
                }

                ctx.Beat();
                ctx.Advance(1);

                // Task.Delay rejects delays past its timer range: a longer interval samples at the longest delay it accepts.
                TimeSpan observingDelay = options.ObservingInterval > TimerLimits.MaxDuration ? TimerLimits.MaxDuration : options.ObservingInterval;
                await Task.Delay(observingDelay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", "dynamic-adjustment-error", ex));
                }
            }
        }
    }

    [StackTraceHidden]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ADJUST_CONCURRENCY(int newLimit)
    {
        // Safety: clamp to valid range
        newLimit = Math.Clamp(newLimit, 1, _options.MaxWorkers);

        int previousLimit = _currentConcurrencyLimit;

        // No change = skip
        if (previousLimit == newLimit)
        {
            return;
        }

        _currentConcurrencyLimit = newLimit;
        Volatile.Write(ref _concurrencyLimitRatio, _options.MaxWorkers > 0 ? (double)newLimit / _options.MaxWorkers : 1.0);
        int delta = newLimit - previousLimit;

        try
        {
            if (delta > 0)
            {
                // Tăng capacity: ưu tiên bù đắp deficiency trước, sau đó mới release vào semaphore
                int toRelease = delta;
                int def = Volatile.Read(ref _concurrencyDeficiency);
                while (def > 0 && toRelease > 0)
                {
                    int consumed = Math.Min(def, toRelease);
                    if (Interlocked.CompareExchange(ref _concurrencyDeficiency, def - consumed, def) == def)
                    {
                        toRelease -= consumed;
                    }
                    def = Volatile.Read(ref _concurrencyDeficiency);
                }

                if (toRelease > 0)
                {
                    _ = _globalConcurrencyGate.Release(toRelease);
                }
            }
            else if (delta < 0)
            {
                // Giảm capacity: thu hồi slot bằng Wait(0) non-blocking
                // Nếu slot đang bị giữ (worker đang chạy), tăng deficiency để 'trộm' slot ngay khi nó được release
                int toSteal = -delta;
                for (int i = 0; i < toSteal; i++)
                {
                    if (!_globalConcurrencyGate.Wait(0))
                    {
                        // Không thể trộm ngay -> đánh dấu nợ (deficiency)
                        _ = Interlocked.Increment(ref _concurrencyDeficiency);
                    }
                }
            }

            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Dispatcher))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Dispatcher,
                    new DiagnosticLog("FW.TaskManager:Internal", $"concurrency-limit-adjusted previous-limit={previousLimit} new-limit={_currentConcurrencyLimit} deficiency={_concurrencyDeficiency}"));
            }
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            // Revert on error
            _currentConcurrencyLimit = previousLimit;
            Volatile.Write(ref _concurrencyLimitRatio, _options.MaxWorkers > 0 ? (double)previousLimit / _options.MaxWorkers : 1.0);

            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", $"failed-adjust-concurrency from={previousLimit} to={newLimit}", ex));
            }
        }
    }
}
