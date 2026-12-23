// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Harness.Contracts.Wire;
using Nalix.Harness.Socket.Connection;

namespace Nalix.Harness.Socket.LoadEngine;

/// <summary>
/// Supported multi-connection load benchmark scenarios.
/// </summary>
public enum LoadScenarioKind
{
    /// <summary>16-byte fixed-size ping-pong.</summary>
    PingFixed16B = 0,

    /// <summary>Variable-length pooled payload echo.</summary>
    EchoVariablePayload = 1,

    /// <summary>Encrypted stateful login + atomic state mutations through full middleware.</summary>
    StatefulMutate = 2,

    /// <summary>Group join + multicast fan-out across connected clients.</summary>
    GroupFanOut = 3,

    /// <summary>Server-to-client multi-frame burst streaming.</summary>
    ServerBurstStream = 4
}

/// <summary>
/// Configuration for a single load benchmark run.
/// </summary>
public sealed class LoadRunRequest
{
    /// <summary>Gets or sets the target endpoint options.</summary>
    public required HarnessEndpointOptions Endpoint { get; init; }

    /// <summary>Gets or sets the workload scenario.</summary>
    public LoadScenarioKind Scenario { get; init; } = LoadScenarioKind.PingFixed16B;

    /// <summary>Gets or sets the number of concurrent client connections.</summary>
    public int Concurrency { get; init; } = 16;

    /// <summary>Gets or sets the payload size in bytes for echo or burst frames.</summary>
    public int PayloadBytes { get; init; } = 256;

    /// <summary>Gets or sets the number of frames per burst request.</summary>
    public int BurstFrameCount { get; init; } = 64;

    /// <summary>Gets or sets the warmup duration in seconds.</summary>
    public int WarmupSeconds { get; init; } = 2;

    /// <summary>Gets or sets the measurement duration in seconds.</summary>
    public int DurationSeconds { get; init; } = 10;
}

/// <summary>
/// Real-time telemetry snapshot emitted every 250 ms during a load run.
/// </summary>
public sealed record LoadLiveSnapshot
{
    /// <summary>Gets the current phase label (<c>Warmup</c> or <c>Measure</c>).</summary>
    public string Phase { get; init; } = "Warmup";

    /// <summary>Gets elapsed seconds in the current run.</summary>
    public double ElapsedSeconds { get; init; }

    /// <summary>Gets completion percentage (0..100).</summary>
    public double ProgressPercent { get; init; }

    /// <summary>Gets instantaneous requests (or frames) per second.</summary>
    public double CurrentRps { get; init; }

    /// <summary>Gets cumulative average requests per second in the measurement phase.</summary>
    public double AverageRps { get; init; }

    /// <summary>Gets current throughput in megabits per second.</summary>
    public double ThroughputMbps { get; init; }

    /// <summary>Gets total completed operations.</summary>
    public long TotalOperations { get; init; }

    /// <summary>Gets total failed operations.</summary>
    public long TotalErrors { get; init; }

    /// <summary>Gets estimated p50 latency in microseconds.</summary>
    public double P50Us { get; init; }

    /// <summary>Gets estimated p95 latency in microseconds.</summary>
    public double P95Us { get; init; }

    /// <summary>Gets estimated p99 latency in microseconds.</summary>
    public double P99Us { get; init; }

    /// <summary>Gets maximum observed latency in microseconds.</summary>
    public double MaxUs { get; init; }
}

/// <summary>
/// Final aggregated benchmark report with exact percentiles across all workers.
/// </summary>
public sealed record LoadFinalReport
{
    /// <summary>Gets the scenario executed.</summary>
    public LoadScenarioKind Scenario { get; init; }

    /// <summary>Gets the transport used.</summary>
    public HarnessTransportKind Transport { get; init; }

    /// <summary>Gets the security mode used.</summary>
    public HarnessSecurityMode Security { get; init; }

    /// <summary>Gets the concurrency level.</summary>
    public int Concurrency { get; init; }

    /// <summary>Gets the payload size in bytes.</summary>
    public int PayloadBytes { get; init; }

    /// <summary>Gets the measurement duration in seconds.</summary>
    public double DurationSeconds { get; init; }

    /// <summary>Gets total successful operations.</summary>
    public long TotalOperations { get; init; }

    /// <summary>Gets total failed operations.</summary>
    public long TotalErrors { get; init; }

    /// <summary>Gets average requests (or operations) per second.</summary>
    public double AverageRps { get; init; }

    /// <summary>Gets average throughput in megabits per second.</summary>
    public double ThroughputMbps { get; init; }

    /// <summary>Gets minimum latency in microseconds.</summary>
    public double MinUs { get; init; }

    /// <summary>Gets mean latency in microseconds.</summary>
    public double MeanUs { get; init; }

    /// <summary>Gets 50th percentile latency in microseconds.</summary>
    public double P50Us { get; init; }

    /// <summary>Gets 90th percentile latency in microseconds.</summary>
    public double P90Us { get; init; }

    /// <summary>Gets 95th percentile latency in microseconds.</summary>
    public double P95Us { get; init; }

    /// <summary>Gets 99th percentile latency in microseconds.</summary>
    public double P99Us { get; init; }

    /// <summary>Gets 99.9th percentile latency in microseconds.</summary>
    public double P999Us { get; init; }

    /// <summary>Gets maximum latency in microseconds.</summary>
    public double MaxUs { get; init; }

    /// <summary>Gets the number of distinct client IP addresses observed by the server.</summary>
    public int DistinctObservedIps { get; init; }

    /// <summary>Formats this report as a single Markdown table row.</summary>
    public string FormatMarkdownRow()
        => string.Format(
            CultureInfo.InvariantCulture,
            "| {0} | {1}/{2} | {3} ({4} IPs) | {5} B | {6:N0} | {7:F2} Mbps | {8:F1} µs | {9:F1} µs | {10:F1} µs | {11:N0} |",
            this.Scenario,
            this.Transport,
            this.Security == HarnessSecurityMode.EncryptedAead ? "AEAD" : "Plain",
            this.Concurrency,
            this.DistinctObservedIps,
            this.PayloadBytes,
            this.AverageRps,
            this.ThroughputMbps,
            this.P50Us,
            this.P95Us,
            this.P99Us,
            this.TotalErrors);

    /// <summary>Formats a list of completed reports as a full Markdown table.</summary>
    public static string FormatMarkdownTable(IReadOnlyList<LoadFinalReport> reports)
    {
        ArgumentNullException.ThrowIfNull(reports);

        StringBuilder sb = new();
        _ = sb.AppendLine("| Scenario | Mode | Clients | Payload | Avg RPS | Throughput | p50 | p95 | p99 | Errors |");
        _ = sb.AppendLine("| :--- | :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");
        for (int i = 0; i < reports.Count; i++)
        {
            _ = sb.AppendLine(reports[i].FormatMarkdownRow());
        }

        return sb.ToString();
    }
}

/// <summary>
/// Multi-connection benchmark driver producing live telemetry and exact percentile reports.
/// </summary>
public static class WorkloadRunner
{
    private sealed class WorkerStats
    {
        public long Ops;
        public long Bytes;
        public long Errors;
        public readonly List<double> LatenciesUs = new(capacity: 8192);
        public readonly Lock SampleLock = new();
    }

    /// <summary>
    /// Executes a load benchmark according to <paramref name="request"/>.
    /// </summary>
    public static async Task<LoadFinalReport> RunAsync(
        LoadRunRequest request,
        IProgress<LoadLiveSnapshot>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfLessThan(request.Concurrency, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(request.DurationSeconds, 1);

        HarnessEndpointOptions effectiveEndpoint = BuildEffectiveEndpoint(request);
        int workerCount = request.Concurrency;
        WorkerStats[] stats = new WorkerStats[workerCount];
        HarnessClientSession[] sessions = new HarnessClientSession[workerCount];
        List<IDisposable> subscriptions = new(workerCount);
        Lock subLock = new();
        byte[] payload = CreatePayload(request.PayloadBytes);

        for (int i = 0; i < workerCount; i++)
        {
            stats[i] = new WorkerStats();
            string? assignedIp = effectiveEndpoint.AssignedSimulatedIp
                ?? SimulatedIpGenerator.NextIpString(effectiveEndpoint.IpMode, effectiveEndpoint.CustomIpOrCidr);

            HarnessEndpointOptions workerEndpoint = new()
            {
                Host = effectiveEndpoint.Host,
                TcpPort = effectiveEndpoint.TcpPort,
                WebSocketPort = effectiveEndpoint.WebSocketPort,
                WebSocketPath = effectiveEndpoint.WebSocketPath,
                UseTls = effectiveEndpoint.UseTls,
                Transport = effectiveEndpoint.Transport,
                Security = effectiveEndpoint.Security,
                ServerPublicKeyHex = effectiveEndpoint.ServerPublicKeyHex,
                AllowTofu = effectiveEndpoint.AllowTofu,
                TimeoutMs = effectiveEndpoint.TimeoutMs,
                IpMode = effectiveEndpoint.IpMode,
                CustomIpOrCidr = effectiveEndpoint.CustomIpOrCidr,
                AssignedSimulatedIp = assignedIp,
                TcpProxyProtocol = effectiveEndpoint.TcpProxyProtocol
            };

            sessions[i] = new HarnessClientSession(workerEndpoint);
        }

        try
        {
            Task[] connectTasks = new Task[workerCount];
            for (int i = 0; i < workerCount; i++)
            {
                int idx = i;
                connectTasks[i] = PrepareWorkerAsync(sessions[idx], request.Scenario, idx, subscriptions, subLock, ct);
            }

            await Task.WhenAll(connectTasks).ConfigureAwait(false);

            int warmupFlag = request.WarmupSeconds > 0 ? 1 : 0;
            int stopFlag = 0;
            using CancellationTokenSource runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            Task[] workerTasks = new Task[workerCount];
            for (int i = 0; i < workerCount; i++)
            {
                int idx = i;
                workerTasks[i] = Task.Run(
                    () => ExecuteWorkerLoopAsync(
                        sessions[idx],
                        stats[idx],
                        request,
                        payload,
                        idx,
                        () => Volatile.Read(ref warmupFlag) == 1,
                        () => Volatile.Read(ref stopFlag) == 1,
                        runCts.Token),
                    runCts.Token);
            }

            long totalStartTicks = Stopwatch.GetTimestamp();
            double totalTargetSeconds = request.WarmupSeconds + request.DurationSeconds;

            if (request.WarmupSeconds > 0)
            {
                await MonitorPhaseAsync(
                    "Warmup",
                    request.WarmupSeconds,
                    totalStartTicks,
                    totalTargetSeconds,
                    stats,
                    progress,
                    ct).ConfigureAwait(false);

                for (int i = 0; i < workerCount; i++)
                {
                    _ = Interlocked.Exchange(ref stats[i].Ops, 0);
                    _ = Interlocked.Exchange(ref stats[i].Bytes, 0);
                    _ = Interlocked.Exchange(ref stats[i].Errors, 0);
                    lock (stats[i].SampleLock)
                    {
                        stats[i].LatenciesUs.Clear();
                    }
                }
            }

            _ = Interlocked.Exchange(ref warmupFlag, 0);
            long measureStartTicks = Stopwatch.GetTimestamp();

            await MonitorPhaseAsync(
                "Measure",
                request.DurationSeconds,
                totalStartTicks,
                totalTargetSeconds,
                stats,
                progress,
                ct).ConfigureAwait(false);

            _ = Interlocked.Exchange(ref stopFlag, 1);
            await runCts.CancelAsync().ConfigureAwait(false);

            try
            {
                await Task.WhenAll(workerTasks).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }

            double measureSeconds = Math.Max(0.001, Stopwatch.GetElapsedTime(measureStartTicks).TotalSeconds);
            HashSet<string> distinctIps = new(StringComparer.Ordinal);
            for (int i = 0; i < workerCount; i++)
            {
                if (!string.IsNullOrWhiteSpace(sessions[i].ObservedClientIp))
                {
                    _ = distinctIps.Add(sessions[i].ObservedClientIp);
                }
            }

            return BuildFinalReport(request, effectiveEndpoint, stats, measureSeconds, distinctIps.Count);
        }
        finally
        {
            for (int i = 0; i < subscriptions.Count; i++)
            {
                subscriptions[i].Dispose();
            }

            for (int i = 0; i < workerCount; i++)
            {
                await sessions[i].DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static HarnessEndpointOptions BuildEffectiveEndpoint(LoadRunRequest request)
    {
        bool forceEncryption = request.Scenario is LoadScenarioKind.StatefulMutate or LoadScenarioKind.GroupFanOut;
        HarnessSecurityMode security = forceEncryption
            ? HarnessSecurityMode.EncryptedAead
            : request.Endpoint.Security;

        return new HarnessEndpointOptions
        {
            Host = request.Endpoint.Host,
            TcpPort = request.Endpoint.TcpPort,
            WebSocketPort = request.Endpoint.WebSocketPort,
            WebSocketPath = request.Endpoint.WebSocketPath,
            UseTls = request.Endpoint.UseTls,
            Transport = request.Endpoint.Transport,
            Security = security,
            ServerPublicKeyHex = request.Endpoint.ServerPublicKeyHex,
            AllowTofu = request.Endpoint.AllowTofu,
            TimeoutMs = request.Endpoint.TimeoutMs,
            IpMode = request.Endpoint.IpMode,
            CustomIpOrCidr = request.Endpoint.CustomIpOrCidr,
            AssignedSimulatedIp = request.Endpoint.AssignedSimulatedIp,
            TcpProxyProtocol = request.Endpoint.TcpProxyProtocol
        };
    }

    private static async Task PrepareWorkerAsync(
        HarnessClientSession session,
        LoadScenarioKind scenario,
        int workerIndex,
        List<IDisposable> subscriptions,
        Lock subLock,
        CancellationToken ct)
    {
        using WireHelloReply _ = await session.ConnectAsync(ct).ConfigureAwait(false);

        if (scenario == LoadScenarioKind.StatefulMutate)
        {
            SessionLoginResult login = await session.LoginAsync($"worker-{workerIndex}", ct).ConfigureAwait(false);
            if (login.Status != HarnessStatus.Ok)
            {
                throw new InvalidOperationException($"Session login failed: {login.Status}");
            }
        }
        else if (scenario == LoadScenarioKind.GroupFanOut)
        {
            IDisposable sub = session.SubscribeGroupPushes(static _ => { });
            lock (subLock)
            {
                subscriptions.Add(sub);
            }

            GroupActionResult join = await session.JoinGroupAsync("perf-fanout", ct).ConfigureAwait(false);
            if (join.Status != HarnessStatus.Ok)
            {
                throw new InvalidOperationException($"Group join failed: {join.Status}");
            }
        }
    }

    [SuppressMessage("Design", "CA1031", Justification = "Load worker isolates per-request failures into error counters.")]
    private static async Task ExecuteWorkerLoopAsync(
        HarnessClientSession session,
        WorkerStats stats,
        LoadRunRequest request,
        byte[] payload,
        int workerIndex,
        Func<bool> isWarmup,
        Func<bool> isStopped,
        CancellationToken ct)
    {
        ulong seq = 0;
        string stateKey = $"counter-{workerIndex}";

        while (!ct.IsCancellationRequested && !isStopped())
        {
            seq++;
            try
            {
                double latencyUs = 0;
                long bytes = 0;

                switch (request.Scenario)
                {
                    case LoadScenarioKind.PingFixed16B:
                        {
                            EchoCallResult res = await session.PingFixedAsync(seq, ct).ConfigureAwait(false);
                            latencyUs = res.RoundTripMicroseconds;
                            bytes = 16;
                            break;
                        }
                    case LoadScenarioKind.EchoVariablePayload:
                        {
                            EchoCallResult res = await session.EchoPayloadAsync(seq, payload, ct).ConfigureAwait(false);
                            latencyUs = res.RoundTripMicroseconds;
                            bytes = res.PayloadBytes;
                            break;
                        }
                    case LoadScenarioKind.StatefulMutate:
                        {
                            long started = Stopwatch.GetTimestamp();
                            StateResult res = await session.MutateStateAsync(stateKey, 1, ct).ConfigureAwait(false);
                            latencyUs = Stopwatch.GetElapsedTime(started).TotalMicroseconds;
                            bytes = 32;
                            if (res.Status != HarnessStatus.Ok)
                            {
                                _ = Interlocked.Increment(ref stats.Errors);
                                continue;
                            }

                            break;
                        }
                    case LoadScenarioKind.GroupFanOut:
                        {
                            long started = Stopwatch.GetTimestamp();
                            GroupActionResult res = await session
                                .BroadcastGroupAsync("perf-fanout", seq, "bench-msg", ct)
                                .ConfigureAwait(false);
                            latencyUs = Stopwatch.GetElapsedTime(started).TotalMicroseconds;
                            bytes = 64 * Math.Max(1, res.Count);
                            break;
                        }
                    case LoadScenarioKind.ServerBurstStream:
                        {
                            BurstStreamSummary sum = await session
                                .RunBurstStreamAsync(request.BurstFrameCount, request.PayloadBytes, ct)
                                .ConfigureAwait(false);
                            latencyUs = sum.ElapsedMilliseconds * 1_000.0;
                            bytes = sum.TotalBytes;
                            break;
                        }
                    default:
                        break;
                }

                _ = Interlocked.Increment(ref stats.Ops);
                _ = Interlocked.Add(ref stats.Bytes, bytes);

                if (!isWarmup())
                {
                    lock (stats.SampleLock)
                    {
                        if (stats.LatenciesUs.Count < 250_000)
                        {
                            stats.LatenciesUs.Add(latencyUs);
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                _ = Interlocked.Increment(ref stats.Errors);
            }
        }
    }

    private static async Task MonitorPhaseAsync(
        string phaseName,
        int phaseSeconds,
        long totalStartTicks,
        double totalTargetSeconds,
        WorkerStats[] stats,
        IProgress<LoadLiveSnapshot>? progress,
        CancellationToken ct)
    {
        long phaseStartTicks = Stopwatch.GetTimestamp();
        long prevOps = 0;
        long prevBytes = 0;
        long prevTick = phaseStartTicks;

        while (!ct.IsCancellationRequested)
        {
            double phaseElapsed = Stopwatch.GetElapsedTime(phaseStartTicks).TotalSeconds;
            if (phaseElapsed >= phaseSeconds)
            {
                break;
            }

            await Task.Delay(250, ct).ConfigureAwait(false);

            long nowTick = Stopwatch.GetTimestamp();
            double deltaSec = Math.Max(0.001, Stopwatch.GetElapsedTime(prevTick, nowTick).TotalSeconds);
            double totalElapsed = Stopwatch.GetElapsedTime(totalStartTicks, nowTick).TotalSeconds;
            double measureElapsed = Math.Max(0.001, Stopwatch.GetElapsedTime(phaseStartTicks, nowTick).TotalSeconds);

            long sumOps = 0;
            long sumBytes = 0;
            long sumErrors = 0;
            for (int i = 0; i < stats.Length; i++)
            {
                sumOps += Volatile.Read(ref stats[i].Ops);
                sumBytes += Volatile.Read(ref stats[i].Bytes);
                sumErrors += Volatile.Read(ref stats[i].Errors);
            }

            long deltaOps = Math.Max(0, sumOps - prevOps);
            long deltaBytes = Math.Max(0, sumBytes - prevBytes);
            prevOps = sumOps;
            prevBytes = sumBytes;
            prevTick = nowTick;

            (double p50, double p95, double p99, double max) = EstimateRecentPercentiles(stats);

            progress?.Report(new LoadLiveSnapshot
            {
                Phase = phaseName,
                ElapsedSeconds = totalElapsed,
                ProgressPercent = Math.Min(100.0, totalElapsed / totalTargetSeconds * 100.0),
                CurrentRps = deltaOps / deltaSec,
                AverageRps = sumOps / measureElapsed,
                ThroughputMbps = deltaBytes * 8.0 / (deltaSec * 1_000_000.0),
                TotalOperations = sumOps,
                TotalErrors = sumErrors,
                P50Us = p50,
                P95Us = p95,
                P99Us = p99,
                MaxUs = max
            });
        }
    }

    private static (double P50, double P95, double P99, double Max) EstimateRecentPercentiles(WorkerStats[] stats)
    {
        List<double> merged = new(512);
        for (int i = 0; i < stats.Length; i++)
        {
            lock (stats[i].SampleLock)
            {
                int count = stats[i].LatenciesUs.Count;
                int start = Math.Max(0, count - 64);
                for (int j = start; j < count; j++)
                {
                    merged.Add(stats[i].LatenciesUs[j]);
                }
            }
        }

        if (merged.Count == 0)
        {
            return (0, 0, 0, 0);
        }

        merged.Sort();
        return (
            Percentile(merged, 0.50),
            Percentile(merged, 0.95),
            Percentile(merged, 0.99),
            merged[^1]);
    }

    private static LoadFinalReport BuildFinalReport(
        LoadRunRequest request,
        HarnessEndpointOptions endpoint,
        WorkerStats[] stats,
        double measureSeconds,
        int distinctObservedIps)
    {
        long totalOps = 0;
        long totalBytes = 0;
        long totalErrors = 0;
        List<double> allSamples = new();

        for (int i = 0; i < stats.Length; i++)
        {
            totalOps += Volatile.Read(ref stats[i].Ops);
            totalBytes += Volatile.Read(ref stats[i].Bytes);
            totalErrors += Volatile.Read(ref stats[i].Errors);
            lock (stats[i].SampleLock)
            {
                allSamples.AddRange(stats[i].LatenciesUs);
            }
        }

        allSamples.Sort();
        double min = allSamples.Count > 0 ? allSamples[0] : 0;
        double max = allSamples.Count > 0 ? allSamples[^1] : 0;
        double mean = 0;
        if (allSamples.Count > 0)
        {
            double sum = 0;
            for (int i = 0; i < allSamples.Count; i++)
            {
                sum += allSamples[i];
            }

            mean = sum / allSamples.Count;
        }

        return new LoadFinalReport
        {
            Scenario = request.Scenario,
            Transport = endpoint.Transport,
            Security = endpoint.Security,
            Concurrency = request.Concurrency,
            PayloadBytes = request.PayloadBytes,
            DurationSeconds = measureSeconds,
            TotalOperations = totalOps,
            TotalErrors = totalErrors,
            AverageRps = totalOps / measureSeconds,
            ThroughputMbps = totalBytes * 8.0 / (measureSeconds * 1_000_000.0),
            MinUs = min,
            MeanUs = mean,
            P50Us = Percentile(allSamples, 0.50),
            P90Us = Percentile(allSamples, 0.90),
            P95Us = Percentile(allSamples, 0.95),
            P99Us = Percentile(allSamples, 0.99),
            P999Us = Percentile(allSamples, 0.999),
            MaxUs = max,
            DistinctObservedIps = distinctObservedIps
        };
    }

    private static double Percentile(List<double> sorted, double q)
    {
        if (sorted.Count == 0)
        {
            return 0;
        }

        int index = (int)Math.Ceiling(q * sorted.Count) - 1;
        index = Math.Clamp(index, 0, sorted.Count - 1);
        return sorted[index];
    }

    private static byte[] CreatePayload(int size)
    {
        int clamped = Math.Max(0, size);
        byte[] data = new byte[clamped];
        for (int i = 0; i < data.Length; i++)
        {
            data[i] = (byte)(i & 0xFF);
        }

        return data;
    }
}
