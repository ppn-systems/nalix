// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Identity;

namespace Nalix.Framework.Tasks;

public sealed partial class TaskManager
{
    #region IDisposable

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.NoInlining)]
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        // The order matters: nothing may start new workers or prune the registry any more before the jobs and workers
        // are cancelled, and the gates go last because workers may still be finishing.
        this.STOP_DISPATCHER();
        this.STOP_CLEANUP_LOOP();
        _recurring.CancelAll();
        this.CANCEL_ALL_FOR_DISPOSAL();

        _recurring.Clear();
        _workers.Clear();

        this.DISPOSE_GROUP_GATES();
        this.DISPOSE_SCHEDULING_PRIMITIVES();

        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Disposed))
        {
            DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Disposed, new DiagnosticLog("FW.TaskManager:Internal", "disposed"));
        }

        GC.SuppressFinalize(this);
    }

    #endregion IDisposable

    #region Private Methods

    /// <summary>Stops the dispatch loop, waiting up to one second for it.</summary>
    private void STOP_DISPATCHER()
    {
        try
        {
            _workerDispatcherCts.Cancel();
            _ = _pendingWorkersSignal.Release();

            if (!_workerDispatcherTask.IsCompleted)
            {
                _ = _workerDispatcherTask.Wait(TimeSpan.FromSeconds(1));
            }

            if (_workerDispatcherTask.IsCompleted)
            {
                if (_workerDispatcherTask.Exception?.GetBaseException() is Exception ex)
                {
                    if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                    {
                        DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", "dispatcher-faulted", ex));
                    }
                }
            }
            else
            {
                _ = _workerDispatcherTask.ContinueWith(static (task) =>
                {
                    if (task.Exception?.GetBaseException() is Exception bgEx)
                    {
                        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                        {
                            DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", "dispatcher-faulted-after-dispose", bgEx));
                        }
                    }
                }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", "dispatcher-stop-error", ex));
            }
        }
    }

    /// <summary>Stops the periodic cleanup, waiting up to three seconds for it.</summary>
    private void STOP_CLEANUP_LOOP()
    {
        try
        {
            _cleanupCts.Cancel();
            _cleanupPeriodicTimer.Dispose();

            // Đợi tối đa 3 giây cho cleanup loop kết thúc
            if (!_cleanupTask.IsCompleted)
            {
                _ = _cleanupTask.Wait(TimeSpan.FromSeconds(3));
            }

            _cleanupCts.Dispose();
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", "cleanup-shutdown-error", ex));
            }
        }
    }

    /// <summary>Cancels every worker and releases its token source once it has ended.</summary>
    private void CANCEL_ALL_FOR_DISPOSAL()
    {
        foreach (KeyValuePair<ISnowflake, WorkerState> kv in _workers)
        {
            WorkerState st = kv.Value;
            st.Cancel();

            Task? t = st.Task;
            if (t is null)
            {
                // Still queued: the dispatcher is stopping, so release any WaitGroupAsync callers.
                st.MarkNeverStarted();
            }

            if (t?.IsCompleted == true)
            {
                try
                {
                    st.Cts.Dispose();
                }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                {
                    if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                    {
                        DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", $"worker-cts-dispose-error id={st.Id}", ex));
                    }
                }
            }
            else if (t is not null)
            {
                _ = t.ContinueWith(_ =>
                {
                    try
                    {
                        st.Cts.Dispose();
                    }
                    catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                    {
                        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                        {
                            DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", $"worker-cts-dispose-error-async id={st.Id}", ex));
                        }
                    }
                }, CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            }
            else if (_workerDispatcherTask.IsCompleted)
            {
                try
                {
                    st.Cts.Dispose();
                }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                {
                    if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                    {
                        DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", $"worker-cts-dispose-error-no-task id={st.Id}", ex));
                    }
                }
            }
        }
    }

    /// <summary>Disposes and forgets the gate of every group.</summary>
    private void DISPOSE_GROUP_GATES()
    {
        lock (_groupGatesLock)
        {
            foreach (KeyValuePair<string, WorkerGroupGate> g in _groupGates)
            {
                try
                {
                    g.Value.SemaphoreSlim.Dispose();
                }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                {
                    if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
                    {
                        DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", $"gate-dispose-error group={g.Key}", ex));
                    }
                }
            }

            _groupGates.Clear();
        }
    }

    /// <summary>Disposes the queue signal, the global gate and the dispatcher's token source.</summary>
    private void DISPOSE_SCHEDULING_PRIMITIVES()
    {
        try
        {
            _pendingWorkersSignal.Dispose();
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", "pending-signal-dispose-error", ex));
            }
        }

        try
        {
            _globalConcurrencyGate.Dispose();
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", "global-gate-dispose-error", ex));
            }
        }

        try
        {
            _workerDispatcherCts.Dispose();
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Failed))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Failed, new DiagnosticLog("FW.TaskManager:Internal", "dispatcher-cts-dispose-error", ex));
            }
        }
    }

    #endregion Private Methods
}

