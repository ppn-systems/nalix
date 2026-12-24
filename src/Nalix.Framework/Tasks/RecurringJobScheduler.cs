// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Concurrency;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Environment.Random;
using Nalix.Environment.Time;
using Nalix.Framework.Options;

namespace Nalix.Framework.Tasks;

/// <summary>
/// Owns the recurring jobs of a <see cref="TaskManager"/>: their registry, timing loops and failure backoff.
/// Recurring jobs do not take worker slots, so nothing here touches the worker gates.
/// </summary>
/// <param name="options">The options of the owning manager, read while jobs run.</param>
/// <param name="metrics">The counters of the owning manager.</param>
internal sealed class RecurringJobScheduler(TaskManagerOptions options, TaskMetrics metrics)
{
    #region Fields

    private readonly TaskManagerOptions _options = options;
    private readonly TaskMetrics _metrics = metrics;
    private readonly ConcurrentDictionary<string, RecurringState> _jobs = new();

    #endregion Fields

    #region Properties

    /// <summary>Gets the number of registered jobs.</summary>
    internal int Count => _jobs.Count;

    #endregion Properties

    #region APIs

    /// <summary>Registers a job and starts its loop. The arguments are already validated.</summary>
    /// <exception cref="InternalErrorException">Thrown if a job with the same name already exists.</exception>
    internal RecurringState Schedule(string name, TimeSpan interval, Func<CancellationToken, ValueTask> work, IRecurringOptions? options)
    {
        options ??= new RecurringOptions();
#pragma warning disable CA2000 // Ownership is transferred to RecurringState and disposed after its loop stops.
        CancellationTokenSource cts = new();
        RecurringState st = new(name, interval, options, cts) { Owner = this };
#pragma warning restore CA2000

        if (!_jobs.TryAdd(name, st))
        {
            _metrics.RecurringFailed();
            throw new InternalErrorException($"[{nameof(TaskManager)}] duplicate recurring name: {name}");
        }

        st.Task = this.RunLoopAsync(st, work);

        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Started))
        {
            string intervalMs = interval.TotalMilliseconds.ToString("0.000", CultureInfo.InvariantCulture);
            DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Started, new DiagnosticLog("FW.TaskManager",
                $"recurring name={name} interval-ms={intervalMs} non-reentrant={options.NonReentrant} tag={options.Tag ?? "-"}"));
        }
        return st;
    }

    /// <summary>Skips the job's runs until it is resumed. Does nothing for an unknown name.</summary>
    internal void Pause(string name)
    {
        if (_jobs.TryGetValue(name, out RecurringState? st))
        {
            st.Pause();

            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Dispatcher))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Dispatcher, new DiagnosticLog("FW.TaskManager:Internal", $"recurring-paused name={name}"));
            }
        }
    }

    /// <summary>Lets a paused job run again. Does nothing for an unknown name.</summary>
    internal void Resume(string name)
    {
        if (_jobs.TryGetValue(name, out RecurringState? st))
        {
            st.Resume();

            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Dispatcher))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Dispatcher, new DiagnosticLog("FW.TaskManager:Internal", $"recurring-resumed name={name}"));
            }
        }
    }

    /// <summary>Unregisters the job, cancels it and releases its resources once its loop has ended.</summary>
    internal void Cancel(string name)
    {
#pragma warning disable CA2000 // RecurringState is disposed asynchronously after its running task observes cancellation.
        if (!_jobs.TryRemove(name, out RecurringState? st))
#pragma warning restore CA2000
        {
            return;
        }

        st.Cancel();

        Task? t = st.Task;

        if (t is not null)
        {
            _ = t.ContinueWith(_ =>
            {
                try { st.CancellationTokenSource.Dispose(); }
                catch (ObjectDisposedException) { }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                {
                    if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                    {
                        DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", $"cts-dispose-error name={name}", ex));
                    }
                }
                try { st.Gate.Dispose(); }
                catch (ObjectDisposedException) { }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                {
                    if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                    {
                        DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", $"gate-dispose-error name={name}", ex));
                    }
                }
            },
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default
            );
        }
        else
        {
            try
            {
                st.CancellationTokenSource.Dispose();
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", $"cts-dispose-error-sync name={name}", ex));
                }
            }
            try
            {
                st.Gate.Dispose();
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", $"gate-dispose-error-sync name={name}", ex));
                }
            }
        }

        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Cancelled))
        {
            DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Cancelled, new DiagnosticLog("FW.TaskManager:Internal", $"recurring-cancelled name={name}"));
        }
    }

    /// <summary>
    /// Cancels every job for the manager's disposal. The jobs stay registered until <see cref="Clear"/>.
    /// </summary>
    internal void CancelAll()
    {
        foreach (KeyValuePair<string, RecurringState> kv in _jobs)
        {
            RecurringState st = kv.Value;
            st.Cancel();

            Task? t = st.Task;
            if (t is not null)
            {
                _ = t.ContinueWith(_ =>
                    {
                        try { st.CancellationTokenSource.Dispose(); }
                        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                        {
                            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                            {
                                DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", $"recurring-cts-dispose-error name={st.Name}", ex));
                            }
                        }
                        try { st.Gate.Dispose(); }
                        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                        {
                            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                            {
                                DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", $"recurring-gate-dispose-error name={st.Name}", ex));
                            }
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default
                );
            }
            else
            {
                try
                {
                    st.CancellationTokenSource.Dispose();
                }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                {
                    if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                    {
                        DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", $"recurring-cts-dispose-error-sync name={st.Name}", ex));
                    }
                }
                try
                {
                    st.Gate.Dispose();
                }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                {
                    if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                    {
                        DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", $"recurring-gate-dispose-error-sync name={st.Name}", ex));
                    }
                }
            }
        }
    }

    /// <summary>Forgets every job.</summary>
    internal void Clear() => _jobs.Clear();

    /// <summary>Returns whether the name of <paramref name="state"/> still refers to that same job.</summary>
    internal bool IsRegistered(RecurringState state)
        => _jobs.TryGetValue(state.Name, out RecurringState? current) && ReferenceEquals(current, state);

    /// <summary>Finds a job by name.</summary>
    internal bool TryGet(string name, [NotNullWhen(true)] out RecurringState? state) => _jobs.TryGetValue(name, out state);

    /// <summary>Copies the registered jobs, in registry order.</summary>
    internal List<RecurringState> Snapshot()
    {
        List<RecurringState> list = new(_jobs.Count);
        foreach (KeyValuePair<string, RecurringState> kv in _jobs)
        {
            list.Add(kv.Value);
        }

        return list;
    }

    #endregion APIs

    #region Private Methods

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private async Task RunLoopAsync(
        RecurringState s, Func<CancellationToken, ValueTask> work)
    {
        // Leave the caller's thread first: the loop can otherwise run synchronously inside
        // ScheduleRecurring (busy-wait, sub-millisecond delay, or a job behind schedule).
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

        CancellationToken ct = s.CancellationTokenSource.Token;

        // Initial jitter spreads recurring jobs out so they do not all wake up together.
        if (s.Options.Jitter is { } j && j > TimeSpan.Zero)
        {
            try
            {
                int maxMs = (int)j.TotalMilliseconds;
                if (maxMs > 0)
                {
                    TimeSpan jitter = TimeSpan.FromMilliseconds(Csprng.GetInt32(0, maxMs));
                    await Task.Delay(jitter, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { return; }
        }

        // Work entirely in stopwatch ticks to avoid drift from repeated TimeSpan conversions.
        long step = s.IntervalTicks;
        long freq = Stopwatch.Frequency;
        long next = Stopwatch.GetTimestamp() + step;

        // Busy-wait is only used for tiny gaps where a full Task.Delay would overshoot too much.
        static void BusyWait(long untilTicks, CancellationToken ct)
        {
            SpinWait sw = new();
            while (Stopwatch.GetTimestamp() < untilTicks)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                sw.SpinOnce(sleep1Threshold: -1);
            }
        }

        // Above this threshold, a normal delay is cheaper and less CPU intensive than spinning.
        double busyWaitMaxSeconds = _options.BusyWaitThreshold.TotalSeconds;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                long now = Clock.MonoTicksNow();
                long delayTicks = next - now;

                if (delayTicks > 0)
                {
                    double delaySeconds = (double)delayTicks / freq;

                    if (delaySeconds <= busyWaitMaxSeconds)
                    {
                        BusyWait(next, ct);
                    }
                    else if (delaySeconds > TimerLimits.MaxDuration.TotalSeconds)
                    {
                        // Task.Delay rejects delays past its timer range: wait in slices and re-check the deadline.
                        await Task.Delay(TimerLimits.MaxDuration, ct).ConfigureAwait(false);
                        continue;
                    }
                    else
                    {
                        TimeSpan ts = TimeSpan.FromSeconds(delaySeconds);
                        await Task.Delay(ts, ct)
                                                         .ConfigureAwait(false);
                    }
                }
                else
                {
                    // If the job fell behind, advance past any skipped slots; finally adds the final step.
                    long missed = (-delayTicks) / step;
                    next += missed * step;

                    // Yield so a job that keeps overrunning its interval cannot hold a thread forever.
                    await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                }

                if (s.Options.NonReentrant)
                {
                    // A zero-timeout acquire keeps the scheduler from overlapping the same recurring job.
                    if (!await s.Gate.WaitAsync(0, ct).ConfigureAwait(false))
                    {
                        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Dispatcher))
                        {
                            DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Dispatcher, new DiagnosticLog("FW.TaskManager:Internal", $"gate-acquire-fail name={s.Name}"));
                        }
                        next += step;
                        continue;
                    }
                }

                long executionStartTicks = 0;
                try
                {
                    if (s.IsPaused)
                    {
                        continue;
                    }

                    s.MarkStart();
                    executionStartTicks = _options.IsEnableLatency ? Stopwatch.GetTimestamp() : 0;

                    // A timeout past the timer range cannot be armed by CancelAfter; it is treated as none.
                    if (s.Options.ExecutionTimeout is { } to && to > TimeSpan.Zero && to <= TimerLimits.MaxDuration)
                    {
                        using CancellationTokenSource rcts =
                            CancellationTokenSource.CreateLinkedTokenSource(ct);

                        rcts.CancelAfter(to);
                        await work(rcts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        await work(ct).ConfigureAwait(false);
                    }

                    s.MarkSuccess();
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // The run was cut short by cancellation; clear the running flag so a retained handle
                    // does not report the job as still running forever.
                    s.MarkCancelled();
                    break;
                }
                catch (OperationCanceledException oce)
                {
                    _metrics.RecurringFailed();
                    s.MarkFailure();
                    if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                    {
                        DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", $"recurring-timeout name={s.Name}", oce));
                    }

                    await this.BackoffAsync(s, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                {
                    _metrics.RecurringFailed();
                    s.MarkFailure();
                    if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                    {
                        DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", $"recurring-error name={s.Name}", ex));
                    }

                    await this.BackoffAsync(s, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (!ExceptionClassifier.IsNonFatal(ex))
                {
                    // Recorded like any other failure, but never swallowed: it faults the loop's task and ends the job.
                    _metrics.RecurringFailed();
                    s.MarkFailure();
                    try
                    {
                        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                        {
                            DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", $"recurring-error name={s.Name}", ex));
                        }
                    }
                    catch (Exception reportError) when (ExceptionClassifier.IsNonFatal(reportError))
                    {
                        // A throwing subscriber must not replace the fatal exception: the loop would catch it and go on.
                    }

                    throw;
                }
                finally
                {
                    if (_options.IsEnableLatency && executionStartTicks != 0)
                    {
                        long elapsedTicks = Stopwatch.GetTimestamp() - executionStartTicks;
                        _metrics.RecordRecurringRun(elapsedTicks);
                    }

                    if (s.Options.NonReentrant)
                    {
                        try
                        {
                            _ = s.Gate.Release();
                        }
                        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                        {
                            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                            {
                                DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", $"recurring-gate-release-error name={s.Name}", ex));
                            }
                        }
                    }
                    next += step;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                _metrics.RecurringFailed();
                s.MarkFailure();
                if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", $"recurring-loop-error name={s.Name}", ex));
                }

                await this.BackoffAsync(s, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Waits a random delay inside the job's exponential backoff window once it failed often enough in a row.
    /// </summary>
    [StackTraceHidden]
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    internal async ValueTask BackoffAsync(
        RecurringState s,
        CancellationToken ct)
    {
        // Backoff only starts after a configurable number of consecutive failures.
        int n = Math.Max(1, s.Options.FailuresBeforeBackoff);
        if (s.ConsecutiveFailures < n)
        {
            return;
        }

        // Cap the exponential growth so a broken recurring job does not disappear forever.
        int pow = Math.Min(_options.BackoffMaxPower, s.ConsecutiveFailures - n);
        long baseMs = (long)_options.BackoffBaseInterval.TotalMilliseconds << pow;
        int cap = (int)Math.Clamp(s.Options.BackoffCap.TotalMilliseconds, 1, int.MaxValue - 1);
        int maxDelay = (int)Math.Min(baseMs, cap);

        // Full jitter avoids synchronized retries when many jobs fail at the same time.
        // Each retry gets a random delay inside the capped exponential window instead
        // of all workers retrying at the exact same moment.
        int delayMs = Csprng.GetInt32(0, maxDelay + 1);

        try
        {
            await Task.Delay(delayMs, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (OperationCanceledException ex)
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", "backoff-cancelled", ex));
            }
        }
    }

    #endregion Private Methods
}
