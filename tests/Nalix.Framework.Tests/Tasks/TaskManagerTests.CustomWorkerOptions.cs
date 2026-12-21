// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Concurrency;
using Nalix.Abstractions.Identity;
using Nalix.Framework.Tasks;
using Nalix.Framework.Tests.TestSupport;
using Xunit;

namespace Nalix.Framework.Tests.Tasks;

public sealed partial class TaskManagerTests
{
    [Fact]
    public async Task ScheduleWorker_WithOwnIWorkerOptions_RunsItsCompletedAndFailedCallbacks()
    {
        using TaskManager manager = this.CreateManager();
        TaskCompletionSource<bool> completed = TaskManagerTestHost.CreateCompletionSource<bool>();
        TaskCompletionSource<Exception> failed = TaskManagerTestHost.CreateCompletionSource<Exception>();
        InvalidOperationException boom = new("worker failed");

        _ = manager.ScheduleWorker("ok", "custom-options", static (_, _) => ValueTask.CompletedTask,
            new CustomWorkerOptions { OnCompleted = _ => completed.TrySetResult(true) });
        _ = manager.ScheduleWorker("bad", "custom-options", (_, _) => throw boom,
            new CustomWorkerOptions { OnFailed = (_, ex) => failed.TrySetResult(ex) });

        // IWorkerOptions declares both callbacks, so an implementation other than WorkerOptions must get them too.
        Assert.True(await completed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Same(boom, await failed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    private sealed class CustomWorkerOptions : IWorkerOptions
    {
        public string? Tag { get; set; }
        public ushort MachineId { get; set; } = 1;
        public SnowflakeType IdType { get; set; } = SnowflakeType.System;
        public WorkerPriority Priority { get; set; } = WorkerPriority.NORMAL;
        public Action<IWorkerHandle>? OnCompleted { get; init; }
        public Action<IWorkerHandle, Exception>? OnFailed { get; init; }
        public TimeSpan? ExecutionTimeout { get; init; }
        public TimeSpan? RetainFor { get; set; } = TimeSpan.FromMinutes(1);
        public int? GroupConcurrencyLimit { get; set; }
        public bool TryAcquireSlotImmediately { get; set; }
        public CancellationToken CancellationToken { get; set; }
        public ThreadPriority? OSPriority { get; set; }
        public int? ProcessorAffinity { get; set; }
    }
}
