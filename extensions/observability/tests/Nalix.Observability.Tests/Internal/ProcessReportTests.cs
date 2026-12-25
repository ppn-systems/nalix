// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nalix.Observability.Internal;
using Nalix.Observability.Tests.TestSupport;

namespace Nalix.Observability.Tests.Internal;

/// <summary>
/// Verifies the process figures written by <see cref="ProcessReport"/>.
/// </summary>
[Collection(TestCollections.ObservabilityState)]
public sealed class ProcessReportTests
{
    internal static readonly string[] NumericFields =
    [
        "ProcessorCount", "CpuLimitCores", "UptimeMs", "CpuTimeMs", "UserCpuTimeMs", "KernelCpuTimeMs",
        "WorkingSetBytes", "ManagedHeapBytes", "HeapSizeBytes", "CommittedBytes", "FragmentedBytes",
        "Gen0SizeBytes", "Gen1SizeBytes", "Gen2SizeBytes", "LohSizeBytes", "PohSizeBytes", "MemoryLoadBytes",
        "HighMemoryLoadBytes", "GcHeapLimitBytes", "TotalAllocatedBytes", "GcPauseTimePercent", "GcTotalPauseMs",
        "LastGcPauseMs", "Gen0Collections", "Gen1Collections", "Gen2Collections", "PinnedObjects",
        "FinalizationPending", "ThreadPoolThreads", "ThreadPoolMinThreads", "ThreadPoolMaxThreads",
        "ThreadPoolBusyThreads", "ThreadPoolPendingItems", "ThreadPoolCompletedItems", "ExceptionCount",
        "LockContentions", "ActiveTimers",
    ];

    private static readonly string[] s_stringFields =
        ["Runtime", "Os", "AppName", "AppVersion", "NalixVersion", "StartedAt", "LatencyMode"];

    // Null only until something has been measured, which here depends on which reports ran before.
    private const string DelayField = "ThreadPoolDelayMs";

    private static readonly string[] s_fromTheLastCollection =
    [
        "HeapSizeBytes", "CommittedBytes", "FragmentedBytes", "Gen0SizeBytes", "Gen1SizeBytes", "Gen2SizeBytes",
        "LohSizeBytes", "PohSizeBytes", "MemoryLoadBytes", "GcPauseTimePercent", "LastGcPauseMs", "PinnedObjects",
        "FinalizationPending",
    ];

    [Fact]
    public void WriteReportData_WhenInvoked_WritesEveryNumericCounter()
    {
        GC.Collect();

        using JsonDocument document = ReportJson.Capture(ProcessReport.Instance);

        foreach (string name in NumericFields)
        {
            Assert.True(document.RootElement.TryGetProperty(name, out JsonElement value), name);
            Assert.True(value.ValueKind == JsonValueKind.Number, name);
            Assert.True(value.GetDouble() >= 0, $"{name} must not be negative.");
        }
    }

    [Fact]
    public void WriteReportData_WhenInvoked_WritesExactlyTheKnownFieldsWithTheirTypes()
    {
        GC.Collect();
        _ = ReportJson.Capture(ProcessReport.Instance);

        using JsonDocument document = ReportJson.Capture(ProcessReport.Instance);
        JsonElement root = document.RootElement;

        Assert.Equal(
            NumericFields.Concat(s_stringFields).Append("ServerGc").Append(DelayField).Order(StringComparer.Ordinal),
            root.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.All(s_stringFields, name => Assert.Equal(JsonValueKind.String, root.GetProperty(name).ValueKind));
        Assert.True(root.GetProperty("ServerGc").ValueKind is JsonValueKind.True or JsonValueKind.False);
        Assert.True(root.GetProperty(DelayField).ValueKind is JsonValueKind.Number or JsonValueKind.Null);
    }

    [Fact]
    public void WriteReportData_WhenInvoked_MatchesTheReadmeTable()
    {
        using Stream stream = typeof(ProcessReportTests).Assembly.GetManifestResourceStream("ObservabilityReadme.md")!;
        using StreamReader reader = new(stream);
        string section = reader.ReadToEnd().Split("## The `Process` section")[1].Split("\n## ")[0];
        string[] documented = [.. Regex.Matches(section, @"^\| `(\w+)` \|", RegexOptions.Multiline).Select(m => m.Groups[1].Value)];

        using JsonDocument document = ReportJson.Capture(ProcessReport.Instance);

        Assert.Equal(
            document.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal),
            documented.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void WriteReportData_WhenInvoked_WritesRuntimeAndOsDescriptions()
    {
        using JsonDocument document = ReportJson.Capture(ProcessReport.Instance);

        Assert.Equal(JsonValueKind.String, document.RootElement.GetProperty("Runtime").ValueKind);
        Assert.False(string.IsNullOrEmpty(document.RootElement.GetProperty("Runtime").GetString()));
        Assert.Equal(JsonValueKind.String, document.RootElement.GetProperty("Os").ValueKind);
        Assert.False(string.IsNullOrEmpty(document.RootElement.GetProperty("Os").GetString()));
    }

    [Fact]
    public void Write_WhenNoCollectionHasRun_WritesNullForItsFigures()
    {
        ProcessSnapshot snapshot = TakeSnapshot() with { Gc = null, ThreadPoolDelayMs = null };

        SnapshotReport json = new(snapshot);
        using JsonDocument document = ReportJson.Capture(json);
        string text = ProcessReport.Format(snapshot, "-", ProcessIdentity.Current);

        Assert.All(
            s_fromTheLastCollection.Append(DelayField),
            name => Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty(name).ValueKind));
        Assert.Contains("GC Heap Size (bytes)  : -", text, StringComparison.Ordinal);
        Assert.Contains("Gen0=- | Gen1=- | Gen2=- | LOH=- | POH=-", text, StringComparison.Ordinal);
        Assert.Contains("ThreadPool Delay (ms) : -", text, StringComparison.Ordinal);
    }

    [Fact]
    public void From_WhenNoCollectionHasRun_ReturnsNull()
    {
        GC.Collect();

        Assert.Null(LastCollection.From(0, GC.GetGCMemoryInfo()));
        Assert.NotNull(LastCollection.From(GC.GetGCMemoryInfo()));
    }

    [Fact]
    public void WriteReportData_AfterABackgroundCollection_ReportsBothPausesTogether()
    {
        (GCMemoryInfo info, JsonDocument document) = CaptureAfterABackgroundCollection();
        using JsonDocument _ = document;

        double pause = info.PauseDurations[0].TotalMilliseconds + info.PauseDurations[1].TotalMilliseconds;
        Assert.Equal(pause, document.RootElement.GetProperty("LastGcPauseMs").GetDouble(), 6);
    }

    [Fact]
    public void TotalPauseMs_WithTwoPauses_AddsBoth()
        => Assert.Equal(7.5, LastCollection.TotalPauseMs([TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(2.5)]));

    [Fact]
    public void WriteReportData_AfterAForcedFullCollection_ReportsWhatThatCollectionLeft()
    {
        // Something in every generation, pinned and waiting for finalization, so that the figures differ.
        byte[] large = new byte[200_000];
        byte[] pinned = GC.AllocateArray<byte>(100_000, pinned: true);
        byte[] fixedInPlace = new byte[64];
        System.Runtime.InteropServices.GCHandle handle =
            System.Runtime.InteropServices.GCHandle.Alloc(fixedInPlace, System.Runtime.InteropServices.GCHandleType.Pinned);
        try
        {
            (GCMemoryInfo info, JsonDocument document) = CaptureWithStableCollection();
            using JsonDocument _ = document;
            JsonElement root = document.RootElement;

            Assert.Equal(info.HeapSizeBytes, root.GetProperty("HeapSizeBytes").GetInt64());
            Assert.Equal(info.TotalCommittedBytes, root.GetProperty("CommittedBytes").GetInt64());
            Assert.Equal(info.FragmentedBytes, root.GetProperty("FragmentedBytes").GetInt64());
            string[] generations = ["Gen0SizeBytes", "Gen1SizeBytes", "Gen2SizeBytes", "LohSizeBytes", "PohSizeBytes"];
            for (int i = 0; i < generations.Length; i++)
            {
                Assert.Equal(info.GenerationInfo[i].SizeAfterBytes, root.GetProperty(generations[i]).GetInt64());
            }

            Assert.Equal(info.MemoryLoadBytes, root.GetProperty("MemoryLoadBytes").GetInt64());
            Assert.Equal(info.HighMemoryLoadThresholdBytes, root.GetProperty("HighMemoryLoadBytes").GetInt64());
            Assert.Equal(info.TotalAvailableMemoryBytes, root.GetProperty("GcHeapLimitBytes").GetInt64());
            Assert.Equal(info.PauseTimePercentage, root.GetProperty("GcPauseTimePercent").GetDouble(), 6);
            double pause = info.PauseDurations[0].TotalMilliseconds + info.PauseDurations[1].TotalMilliseconds;
            Assert.Equal(pause, root.GetProperty("LastGcPauseMs").GetDouble(), 6);
            Assert.Equal(info.PinnedObjectsCount, root.GetProperty("PinnedObjects").GetInt64());
            Assert.Equal(info.FinalizationPendingCount, root.GetProperty("FinalizationPending").GetInt64());
            Assert.True(info.PinnedObjectsCount > 0 && info.GenerationInfo[4].SizeAfterBytes > 0);
        }
        finally
        {
            handle.Free();
            GC.KeepAlive(large);
            GC.KeepAlive(pinned);
        }
    }

    [Fact]
    public void WriteReportData_AfterAForcedCollectionWithFinalizableGarbage_ReportsThemPending()
    {
        MakeFinalizableGarbage();

        (GCMemoryInfo info, JsonDocument document) = CaptureWithStableCollection();
        using JsonDocument _ = document;

        Assert.True(info.FinalizationPendingCount > 0);
        Assert.Equal(info.FinalizationPendingCount, document.RootElement.GetProperty("FinalizationPending").GetInt64());
    }

    [Fact]
    public void WriteReportData_WhenInvoked_ReportsTheThreadPoolLimits()
    {
        ThreadPool.GetMinThreads(out int min, out _);
        ThreadPool.GetMaxThreads(out int max, out _);

        using JsonDocument document = ReportJson.Capture(ProcessReport.Instance);

        Assert.Equal(min, document.RootElement.GetProperty("ThreadPoolMinThreads").GetInt32());
        Assert.Equal(max, document.RootElement.GetProperty("ThreadPoolMaxThreads").GetInt32());
    }

    [Fact]
    public async Task WriteReportData_WhenWorkersAreBlocked_CountsThemAsBusy()
    {
        const int workers = 3;
        using ManualResetEventSlim release = new();
        using CountdownEvent running = new(workers);
        Task[] blocked = [.. Enumerable.Range(0, workers).Select(index => Task.Run(() =>
        {
            _ = running.Signal();
            release.Wait();
        }))];
        try
        {
            Assert.True(running.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));

            int threads = ThreadPool.ThreadCount;
            using JsonDocument document = ReportJson.Capture(ProcessReport.Instance);
            int busy = document.RootElement.GetProperty("ThreadPoolBusyThreads").GetInt32();

            // No more workers can be in use than the pool has threads.
            Assert.InRange(busy, workers, Math.Max(threads, ThreadPool.ThreadCount));
        }
        finally
        {
            release.Set();
            await Task.WhenAll(blocked);
        }
    }

    [Fact]
    public void WriteReportData_AfterBurningUserCpu_ReportsUserAndKernelTimeApart()
    {
        BurnCpu(TimeSpan.FromMilliseconds(300));
        System.Environment.ProcessCpuUsage before = System.Environment.CpuUsage;

        using JsonDocument document = ReportJson.Capture(ProcessReport.Instance);
        System.Environment.ProcessCpuUsage after = System.Environment.CpuUsage;

        Assert.InRange(
            document.RootElement.GetProperty("UserCpuTimeMs").GetInt64(),
            (long)before.UserTime.TotalMilliseconds,
            (long)after.UserTime.TotalMilliseconds);
        Assert.InRange(
            document.RootElement.GetProperty("KernelCpuTimeMs").GetInt64(),
            (long)before.PrivilegedTime.TotalMilliseconds,
            (long)after.PrivilegedTime.TotalMilliseconds);
    }

    [Fact]
    public void WriteReportData_WhenUnderAQuota_ReportsTheLimitAndTheProcessorsApart()
    {
        ProcessReport report = Report(new CpuLimit(4, static () => 0.5, new ManualClock()));

        using JsonDocument document = ReportJson.Capture(report);

        Assert.Equal(0.5, document.RootElement.GetProperty("CpuLimitCores").GetDouble());
        Assert.Equal(System.Environment.ProcessorCount, document.RootElement.GetProperty("ProcessorCount").GetInt32());
    }

    [Fact]
    public void WriteReportData_WhenTheWallClockJumps_CountsTheUptimeMonotonically()
    {
        ManualClock clock = new();
        ProcessStart start = new(clock, clock.UtcNow - TimeSpan.FromSeconds(10));
        ProcessReport report = new(CpuLimit.OfThisProcess(), ThreadPoolProbe.OfTheThreadPool(), start);

        clock.Advance(TimeSpan.FromSeconds(5));
        clock.UtcNow -= TimeSpan.FromHours(1);
        using JsonDocument document = ReportJson.Capture(report);

        Assert.Equal(15_000, document.RootElement.GetProperty("UptimeMs").GetInt64());
        Assert.Equal("2026-10-27T11:59:50.0000000Z", document.RootElement.GetProperty("StartedAt").GetString());
    }

    [Fact]
    public void WriteReportData_WhenInvoked_SaysWhichApplicationThisIs()
    {
        System.Reflection.Assembly app = System.Reflection.Assembly.GetEntryAssembly()!;
        using Process process = Process.GetCurrentProcess();

        using JsonDocument document = ReportJson.Capture(ProcessReport.Instance);
        JsonElement root = document.RootElement;

        Assert.Equal(app.GetName().Name, root.GetProperty("AppName").GetString());
        Assert.Equal(InformationalVersion(app), root.GetProperty("AppVersion").GetString());
        Assert.Equal(InformationalVersion(typeof(Nalix.Abstractions.IReportable).Assembly), root.GetProperty("NalixVersion").GetString());
        Assert.Equal(GCSettings.IsServerGC, root.GetProperty("ServerGc").GetBoolean());
        DateTime startedAt = DateTime.Parse(root.GetProperty("StartedAt").GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        Assert.Equal(DateTimeKind.Utc, startedAt.Kind);
        Assert.InRange((startedAt - process.StartTime.ToUniversalTime()).Duration(), TimeSpan.Zero, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void WriteReportData_WhenTheLatencyModeChanges_ReportsTheNewOne()
    {
        GCLatencyMode before = GCSettings.LatencyMode;
        try
        {
            foreach (GCLatencyMode mode in new[] { GCLatencyMode.SustainedLowLatency, GCLatencyMode.Batch })
            {
                GCSettings.LatencyMode = mode;

                using JsonDocument document = ReportJson.Capture(ProcessReport.Instance);

                Assert.Equal(GCSettings.LatencyMode.ToString(), document.RootElement.GetProperty("LatencyMode").GetString());
            }
        }
        finally
        {
            GCSettings.LatencyMode = before;
        }
    }

    [Fact]
    public void GenerateReport_WhenInvoked_ReturnsFormattedSummary()
    {
        GC.Collect();

        string report = ProcessReport.Instance.GenerateReport();

        Assert.Contains("Process Status:", report, StringComparison.Ordinal);
        Assert.Contains("CPU Time (ms)", report, StringComparison.Ordinal);
        Assert.Contains("Working Set", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Format_WithASnapshot_WritesEveryNewFigure()
    {
        ProcessSnapshot snapshot = TakeSnapshot() with
        {
            CpuLimitCores = 1.5,
            UserCpuTime = TimeSpan.FromMilliseconds(11),
            KernelCpuTime = TimeSpan.FromMilliseconds(12),
            Gc = new LastCollection
            {
                Gen0SizeBytes = 13,
                Gen1SizeBytes = 14,
                Gen2SizeBytes = 15,
                LohSizeBytes = 16,
                PohSizeBytes = 17,
                MemoryLoadBytes = 18,
                PauseMs = 19,
                PinnedObjects = 20,
                FinalizationPending = 21,
            },
            HighMemoryLoadBytes = 22,
            GcHeapLimitBytes = 23,
            LatencyMode = "Batch",
            ThreadPoolMinThreads = 24,
            ThreadPoolMaxThreads = 25,
            ThreadPoolBusyThreads = 26,
            ThreadPoolDelayMs = 27,
            ExceptionCount = 28,
        };

        string text = ProcessReport.Format(snapshot, "2026-10-27T00:00:00Z", new ProcessIdentity(true, "n1", "app", "a1"));

        string[] expected =
        [
            "app a1", ": n1", ": 1.5", "2026-10-27T00:00:00Z", "user=11, kernel=12", "Gen0=13 | Gen1=14 | Gen2=15 | LOH=16 | POH=17",
            "18 (high=22)", ": 23", "last=19.00", "pinned=20 | finalization pending=21", "server=True | latency=Batch",
            "busy=26 | min=24 | max=25", "Delay (ms) : 27", "Exceptions            : 28",
        ];
        Assert.All(expected, part => Assert.Contains(part, text, StringComparison.Ordinal));
    }

    private static ProcessSnapshot TakeSnapshot() => ProcessSnapshot.Take(
        CpuLimit.OfThisProcess(), ThreadPoolProbe.OfTheThreadPool(), ProcessStart.OfThisProcess());

    private static ProcessReport Report(CpuLimit cpu) => new(cpu, ThreadPoolProbe.OfTheThreadPool(), ProcessStart.OfThisProcess());

    private static string? InformationalVersion(System.Reflection.Assembly assembly)
        => ((System.Reflection.AssemblyInformationalVersionAttribute?)Attribute.GetCustomAttribute(
            assembly, typeof(System.Reflection.AssemblyInformationalVersionAttribute)))?.InformationalVersion
            ?? assembly.GetName().Version?.ToString();

    private static void BurnCpu(TimeSpan cpu)
    {
        TimeSpan until = System.Environment.CpuUsage.TotalTime + cpu;
        while (System.Environment.CpuUsage.TotalTime < until)
        {
            Thread.SpinWait(10_000);
        }
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static void MakeFinalizableGarbage()
    {
        for (int i = 0; i < 100; i++)
        {
            _ = new Finalizable();
        }
    }

    // Reads the report and the runtime's own figures until no collection ran in between.
    private static (GCMemoryInfo, JsonDocument) CaptureWithStableCollection()
    {
        for (int attempt = 0; attempt < 20; attempt++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: false);
            GCMemoryInfo before = GC.GetGCMemoryInfo();
            JsonDocument document = ReportJson.Capture(ProcessReport.Instance);
            if (GC.GetGCMemoryInfo().Index == before.Index)
            {
                return (before, document);
            }

            document.Dispose();
        }

        throw new InvalidOperationException("No report without a collection in between.");
    }

    // Reads the report while a background collection, which pauses twice, is still the last one.
    private static (GCMemoryInfo, JsonDocument) CaptureAfterABackgroundCollection()
    {
        // With a small heap the runtime collects blocking although a background collection was asked for.
        List<byte[]> live = [.. Enumerable.Range(0, 200_000).Select(index => new byte[200])];
        Stopwatch deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(30))
        {
            long previous = GC.GetGCMemoryInfo(GCKind.Background).Index;
            GC.Collect(2, GCCollectionMode.Forced, blocking: false);
            if (!SpinWait.SpinUntil(() => GC.GetGCMemoryInfo(GCKind.Background).Index != previous, TimeSpan.FromSeconds(1)))
            {
                continue;
            }

            GCMemoryInfo background = GC.GetGCMemoryInfo(GCKind.Background);
            JsonDocument document = ReportJson.Capture(ProcessReport.Instance);
            if (GC.GetGCMemoryInfo().Index == background.Index && background.PauseDurations[1] > TimeSpan.Zero)
            {
                GC.KeepAlive(live);
                return (background, document);
            }

            document.Dispose();
        }

        throw new InvalidOperationException("No report right after a background collection with two pauses.");
    }

    private sealed class Finalizable
    {
        public int Value { get; private set; }

        ~Finalizable() => this.Value++;
    }

    private sealed class SnapshotReport(ProcessSnapshot snapshot) : Nalix.Abstractions.IReportable
    {
        public string GenerateReport() => string.Empty;

        public void WriteReportData(Utf8JsonWriter writer) => ProcessReport.Write(writer, snapshot, "-", ProcessIdentity.Current);
    }
}
