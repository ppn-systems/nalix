// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
using System.Threading.Tasks;
using Nalix.Abstractions.Concurrency;
using Nalix.Abstractions.Diagnostics;

namespace Nalix.Framework.Tasks;

/// <summary>
/// Batches worker-start diagnostics: starts of the same group, priority and tag within a short window are reported as
/// one event with a count.
/// </summary>
internal sealed class WorkerStartLog
{
    private readonly ConcurrentDictionary<(string Group, WorkerPriority Priority, string Tag), WorkerStartBatch> _startBatches = new();

    /// <summary>
    /// Counts one started worker and schedules the event for its batch when none is pending.
    /// </summary>
    /// <param name="group">The worker's group.</param>
    /// <param name="priority">The worker's priority.</param>
    /// <param name="tag">The worker's tag.</param>
    internal void Record(string group, WorkerPriority priority, string tag)
    {
        (string Group, WorkerPriority Priority, string Tag) key = (group, priority, tag);
        WorkerStartBatch batch = _startBatches.GetOrAdd(key, static k => new WorkerStartBatch(k.Group, k.Priority, k.Tag));

        lock (batch.Lock)
        {
            batch.Count++;
            batch.FlushTask ??= Task.Run(async () =>
            {
                await Task.Delay(100).ConfigureAwait(false);
                int count;
                lock (batch.Lock)
                {
                    count = batch.Count;
                    batch.Count = 0;
                    batch.FlushTask = null;
                }
                if (count > 0 && DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Tasks.Dispatcher))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Tasks.Dispatcher, new DiagnosticLog("FW.TaskManager", $"workers-started group={batch.Group} count={count} priority={batch.Priority.ToString().ToLowerInvariant()} tag={batch.Tag}"));
                }
            });
        }
    }

    private sealed class WorkerStartBatch
    {
        public readonly string Group;
        public readonly WorkerPriority Priority;
        public readonly string Tag;
        public int Count;
        public readonly object Lock = new();
        public Task? FlushTask;

        public WorkerStartBatch(string group, WorkerPriority priority, string tag)
        {
            Group = group;
            Priority = priority;
            Tag = tag;
        }
    }
}
