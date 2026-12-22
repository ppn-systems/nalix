// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Nalix.Abstractions.Concurrency;
using Nalix.Framework.Options;
using Nalix.Framework.Tasks;
using Nalix.Framework.Tests.TestSupport;
using Xunit;

namespace Nalix.Framework.Tests.Tasks;

/// <summary>
/// Pins the full text and JSON output of the <see cref="TaskManager"/> report. Only values that depend on the
/// process, the clock or generated identifiers are masked.
/// </summary>
public sealed class TaskManagerReportLayoutTests : IDisposable
{
    private const string ExpectedText =
        """
        [<date>] TaskManager:
        Recurring: 2 | Workers: 4 (running=3)

        ---------------------------------------------------------------------
        CPU Monitoring:
        Dynamic Adjustment Enabled        : False
        Current Concurrency Limit         : 8/8
        High CPU Threshold                : 80.0%
        Low CPU Threshold                 : 40.0%
        Observing Interval                : 5.0s
        Warmup Duration                   : 60.0s
        Adjustment Streak Required        : 3
        ---------------------------------------------------------------------

        ---------------------------------------------------------------------
        Memory Usage:
        Working Set                       : # MB
        Private Bytes                     : # MB
        Virtual Memory                    : # MB
        ---------------------------------------------------------------------

        Process Health:
        ---------------------------------------------------------------------
        Threads                           : # (running: #)
        Completed Work Items              : #
        Handles                           : #
        GC Collections                    : Gen0=# | Gen1=# | Gen2=#
        Managed Heap                      : # MB
        Uptime                            : # days (<date> UTC)
        ---------------------------------------------------------------------

        ---------------------------------------------------------------------
        Monitoring Statistics:
        Worker Completion Count           : 0 (0.00 ops/s)
        Average Worker Uptime             : 0.00 ms
        P95 Worker Uptime                 : <0.00 ms
        P99 Worker Uptime                 : <0.00 ms
        Average Worker Wait Time          : 0.00 ms
        Peak Running Workers              : 3
        Worker Error Count                : 0

        Recurring Execution Count         : 0 (0.00 ops/s)
        Average Recurring Execution Time  : 0.00 ms
        Recurring Error Count             : 0
        ---------------------------------------------------------------------

        Recurring (Dashboard):
        -----------------------------------------------------------------------------------------------------
        NAMING                       | RUNS (T/F)    | RUN | SCHEDULE (L/N)          | INTERVAL  | TAG       
        -----------------------------+---------------+-----+-------------------------+-----------+-----------
        job.failing.with.a.name.l... | 2 / 2         |  no | --:--:-- / --:--:--     |        2h | maintenance
        job.healthy                  | 0 / 0         |  no | --:--:-- / --:--:--     |        2h | -
        -----------------------------------------------------------------------------------------------------


        Workers by Group:
        ------------------------------------------------------------
        Group                        | Running | Total | Concurrency
        -----------------------------+---------+-------+------------
        alpha/group.name.that.does.… |       2 |     2 | 2/3
        beta                         |       1 |     1 | -
        zeta                         |       0 |     1 | -
        ------------------------------------------------------------

        Top Running Workers (by age):
        --------------------------------------------------------------------------------------------------------------
        Id               | Naming                       | Group                        | Age     | Progress | LastBeat
        -----------------+------------------------------+------------------------------+---------+----------+---------
        <id> | worker.first                 | alpha/group.name.that.doe... | <age> |     1.5k | <time>
        <id> | worker.second                | alpha/group.name.that.doe... | <age> |     1.5k | <time>
        <id> | worker.third                 | beta                         | <age> |     1.5k | <time>
        -------------------------------------------------------------------------------------------------------------
        """ + "\n";

    private const string ExpectedJson =
        """
        {
          "UtcNow": "<date>",
          "RecurringCount": 1,
          "WorkersTotal": 4,
          "WorkersRunning": 3,
          "DynamicAdjustmentEnabled": false,
          "CurrentConcurrencyLimit": 8,
          "MaxWorkers": 8,
          "HighCpuThreshold": 80,
          "LowCpuThreshold": 40,
          "ObservingIntervalSeconds": 5,
          "WarmupDurationSeconds": 60,
          "AdjustmentStreakRequired": 3,
          "Memory": {
            "WorkingSetMB": #,
            "PrivateMB": #,
            "VirtualMB": #
          },
          "Process": {
            "Threads": #,
            "CompletedWorkItems": #,
            "ThreadsRunning": #,
            "Handles": #,
            "GCGen0": #,
            "GCGen1": #,
            "GCGen2": #,
            "ManagedHeapMB": #,
            "UptimeDays": #,
            "StartTimeUtc": "<date>"
          },
          "WorkerCompletionCount": 0,
          "AverageWorkerUptimeMs": 0,
          "P95WorkerUptimeMs": 0,
          "P99WorkerUptimeMs": 0,
          "AverageWorkerWaitTimeMs": 0,
          "PeakRunningWorkerCount": 3,
          "WorkerErrorCount": 0,
          "RecurringExecutionCount": 0,
          "AverageRecurringExecutionTimeMs": 0,
          "RecurringErrorCount": 0,
          "Recurring": [
            {
              "Name": "job.failing.with.a.name.longer.than.the.column",
              "TotalRuns": 2,
              "ConsecutiveFailures": 2,
              "IsRunning": false,
              "LastRunUtc": "0001-01-01T00:00:00+00:00",
              "NextRunUtc": "0001-01-01T00:00:00+00:00",
              "IntervalMs": 7200000,
              "Tag": "maintenance"
            }
          ],
          "TopRecurringByFailures": [
            {
              "Name": "job.failing.with.a.name.longer.than.the.column",
              "ConsecutiveFailures": 2,
              "LastRunUtc": "0001-01-01T00:00:00+00:00",
              "Tag": "maintenance"
            }
          ],
          "WorkersByGroup": {
            "alpha/group.name.that.does.not.fit": {
              "Running": 2,
              "Total": 2,
              "Concurrency": "2/3"
            },
            "beta": {
              "Running": 1,
              "Total": 1,
              "Concurrency": "-"
            },
            "zeta": {
              "Running": 0,
              "Total": 1,
              "Concurrency": "-"
            }
          },
          "TopRunningWorkers": [
            {
              "Id": "<id>",
              "Name": "worker.first",
              "Group": "alpha/group.name.that.does.not.fit",
              "StartedUtc": "<date>",
              "Progress": 1500,
              "LastHeartbeatUtc": "<date>"
            },
            {
              "Id": "<id>",
              "Name": "worker.second",
              "Group": "alpha/group.name.that.does.not.fit",
              "StartedUtc": "<date>",
              "Progress": 1500,
              "LastHeartbeatUtc": "<date>"
            },
            {
              "Id": "<id>",
              "Name": "worker.third",
              "Group": "beta",
              "StartedUtc": "<date>",
              "Progress": 1500,
              "LastHeartbeatUtc": "<date>"
            }
          ]
        }
        """;

    private readonly TaskManagerTestHost _host = new();
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <inheritdoc />
    public void Dispose()
    {
        _ = _release.TrySetResult();
        _host.Dispose();
    }

    [Fact]
    public async Task GenerateReport_WithWorkersAndRecurringJobs_KeepsExactLayout()
    {
        TaskManager manager = await this.CreatePopulatedManagerAsync();
        _ = ScheduleIdleJob(manager, "job.healthy", tag: null);

        string report = MaskText(manager.GenerateReport());

        Assert.Equal(ExpectedText.ReplaceLineEndings("\n"), report);
    }

    [Fact]
    public async Task WriteReportData_WithWorkersAndRecurringJob_KeepsExactLayout()
    {
        // One job only: the JSON lists the jobs in the registry's own order, which is not defined.
        TaskManager manager = await this.CreatePopulatedManagerAsync();

        using MemoryStream stream = new();
        using (Utf8JsonWriter writer = new(stream, new JsonWriterOptions { Indented = true, NewLine = "\n" }))
        {
            manager.WriteReportData(writer);
        }

        Assert.Equal(ExpectedJson.ReplaceLineEndings("\n"), MaskJson(Encoding.UTF8.GetString(stream.ToArray())));
    }

    private async Task<TaskManager> CreatePopulatedManagerAsync()
    {
        TaskManager manager = _host.CreateManager(new TaskManagerOptions
        {
            CleanupInterval = TimeSpan.FromMinutes(5),
            DynamicAdjustmentEnabled = false,
            IsEnableLatency = false,
            MaxWorkers = 8
        });

        IRecurringHandle failing = ScheduleIdleJob(manager, "job.failing.with.a.name.longer.than.the.column", tag: "maintenance");
        MarkFailed(failing, times: 2);

        IWorkerHandle done = manager.ScheduleWorker(
            "worker.done",
            "zeta",
            static (_, _) => ValueTask.CompletedTask,
            new WorkerOptions { RetainFor = TimeSpan.FromMinutes(5) });
        await manager.WaitGroupAsync("zeta").WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(done.IsRunning);

        await this.StartBlockedWorkerAsync(manager, "worker.first", "alpha/group.name.that.does.not.fit", limit: 3);
        await this.StartBlockedWorkerAsync(manager, "worker.second", "alpha/group.name.that.does.not.fit", limit: 3);
        await this.StartBlockedWorkerAsync(manager, "worker.third", "beta", limit: null);

        return manager;
    }

    private async Task StartBlockedWorkerAsync(TaskManager manager, string name, string group, int? limit)
    {
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        WorkerOptions options = new() { RetainFor = TimeSpan.FromMinutes(5) };
        if (limit is int cap)
        {
            options.GroupConcurrencyLimit = cap;
        }

        _ = manager.ScheduleWorker(
            name,
            group,
            async (context, ct) =>
            {
                context.Advance(1500);
                _ = started.TrySetResult();
                await _release.Task.ConfigureAwait(false);
            },
            options);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static IRecurringHandle ScheduleIdleJob(TaskManager manager, string name, string? tag)
        => manager.ScheduleRecurring(
            name,
            TimeSpan.FromHours(2),
            static _ => ValueTask.CompletedTask,
            new RecurringOptions { Jitter = TimeSpan.Zero, Tag = tag });

    private static void MarkFailed(IRecurringHandle handle, int times)
    {
        MethodInfo markFailure = handle.GetType().GetMethod("MarkFailure", BindingFlags.Public | BindingFlags.Instance)!;
        for (int i = 0; i < times; i++)
        {
            _ = markFailure.Invoke(handle, null);
        }
    }

    private static string MaskText(string report)
    {
        report = report.Replace("\r\n", "\n", StringComparison.Ordinal);
        report = Regex.Replace(report, @"\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}", "<date>");
        report = Regex.Replace(report, @"\b\d{2}:\d{2}:\d{2}\b", "<time>");
        report = Regex.Replace(report, @"(?m)^((?:Working Set|Private Bytes|Virtual Memory|Managed Heap) +:) .*( MB)$", "$1 #$2");
        report = Regex.Replace(report, @"(?m)^(Threads +:) \d+ \(running: \d+\)$", "$1 # (running: #)");
        report = Regex.Replace(report, @"(?m)^((?:Completed Work Items|Handles) +:) [\d,]+$", "$1 #");
        report = Regex.Replace(report, @"Gen([012])=[\d,]+", "Gen$1=#");
        report = Regex.Replace(report, @"(?m)^(Uptime +:) [\d.]+ days", "$1 # days");
        report = Regex.Replace(report, @"(?m)^\S+( \| worker\.)", "<id>$1");
        return Regex.Replace(report, @"\| +\d+s \|", "| <age> |");
    }

    private static string MaskJson(string json)
    {
        json = Regex.Replace(json, @"""\d{4}-\d{2}-\d{2}T(?!00:00:00\+00:00)[^""]+""", "\"<date>\"");
        json = Regex.Replace(json, @"(""Id"": )""[^""]+""", "$1\"<id>\"");
        return Regex.Replace(
            json,
            @"(""(?:WorkingSetMB|PrivateMB|VirtualMB|Threads|CompletedWorkItems|ThreadsRunning|Handles|GCGen\d|ManagedHeapMB|UptimeDays)"": )[-+\d.E]+",
            "$1#");
    }
}
