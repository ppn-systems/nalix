// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nalix.Harness.Socket.Connection;
using Nalix.Harness.Socket.LoadEngine;

namespace Nalix.Harness.Desktop.ViewModels;

internal sealed record LoadRunSummaryItem(
    string Timestamp,
    string Scenario,
    string Mode,
    string ClientsAndIps,
    int PayloadBytes,
    string AvgRps,
    string ThroughputMbps,
    string P50,
    string P95,
    string P99,
    long Errors,
    LoadFinalReport Report)
{
    public string PayloadDisplay => this.PayloadBytes >= 1024 && this.PayloadBytes % 1024 == 0
        ? $"{this.PayloadBytes / 1024} KB"
        : $"{this.PayloadBytes} B";

    public bool HasErrors => this.Errors > 0;
}

internal sealed partial class LoadBenchmarkViewModel : ObservableObject, IDisposable
{
    private const int MaxStoredSamples = 600;

    private readonly Func<HarnessEndpointOptions> _endpointProvider;
    private readonly Action<string> _log;
    private readonly List<double> _rpsBuffer = new(MaxStoredSamples);
    private readonly List<double> _latBuffer = new(MaxStoredSamples);
    private readonly List<double> _p50Buffer = new(MaxStoredSamples);
    private readonly List<double> _mbpsBuffer = new(MaxStoredSamples);
    private readonly List<DateTime> _timestampsBuffer = new(MaxStoredSamples);
    private CancellationTokenSource? _runCts;

    [ObservableProperty]
    private int _selectedScenarioIndex;

    [ObservableProperty]
    private int _concurrency = 16;

    [ObservableProperty]
    private int _payloadBytes = 256;

    [ObservableProperty]
    private int _burstFrameCount = 64;

    [ObservableProperty]
    private int _warmupSeconds = 2;

    [ObservableProperty]
    private int _durationSeconds = 10;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StartLoadCommand))]
    [NotifyCanExecuteChangedFor(nameof(StopLoadCommand))]
    private bool _isRunning;

    [ObservableProperty]
    private string _phaseText = "Idle";

    [ObservableProperty]
    private double _progressPercent;

    [ObservableProperty]
    private string _liveRpsText = "0";

    [ObservableProperty]
    private string _avgRpsText = "0";

    [ObservableProperty]
    private string _mbpsText = "0.00 Mbps";

    [ObservableProperty]
    private string _p50Text = "0.0 µs";

    [ObservableProperty]
    private string _p95Text = "0.0 µs";

    [ObservableProperty]
    private string _p99Text = "0.0 µs";

    [ObservableProperty]
    private string _maxLatencyText = "0.0 µs";

    [ObservableProperty]
    private string _totalOpsText = "0";

    [ObservableProperty]
    private string _errorsText = "0";

    [ObservableProperty]
    private bool _hasLiveErrors;

    [ObservableProperty]
    private int _chartWindowSamples = 120;

    [ObservableProperty]
    private string _windowStartText = "--:--:--";

    [ObservableProperty]
    private string _windowEndText = "--:--:--";

    [ObservableProperty]
    private string _sampleCountText = "Every 250 ms";

    [ObservableProperty]
    private IReadOnlyList<double> _rpsHistory = Array.Empty<double>();

    [ObservableProperty]
    private IReadOnlyList<double> _latencyP95History = Array.Empty<double>();

    [ObservableProperty]
    private IReadOnlyList<double> _latencyP50History = Array.Empty<double>();

    [ObservableProperty]
    private IReadOnlyList<double> _throughputMbpsHistory = Array.Empty<double>();

    public LoadBenchmarkViewModel(Func<HarnessEndpointOptions> endpointProvider, Action<string> log)
    {
        _endpointProvider = endpointProvider;
        _log = log;
        this.CompletedRuns.CollectionChanged += (_, _) =>
        {
            this.OnPropertyChanged(nameof(this.HasCompletedRuns));
            this.OnPropertyChanged(nameof(this.CompletedRunsCount));
        };
    }

    public IReadOnlyList<string> Scenarios { get; } =
    [
        "Ping Fixed (16B)",
        "Echo Variable Payload (BufferLease)",
        "Stateful Session + Middleware",
        "Group Pub/Sub Fan-out",
        "Server Burst Stream"
    ];

    public ObservableCollection<LoadRunSummaryItem> CompletedRuns { get; } = [];

    public bool HasCompletedRuns => this.CompletedRuns.Count > 0;

    public int CompletedRunsCount => this.CompletedRuns.Count;

    public bool IsVariablePayloadScenario => this.SelectedScenarioIndex != 0;

    public bool IsBurstScenario => this.SelectedScenarioIndex == 4;

    public bool IsWindow30s => this.ChartWindowSamples == 120;

    public bool IsWindow60s => this.ChartWindowSamples == 240;

    public bool IsWindowAll => this.ChartWindowSamples == 0;

    public bool IsHeadlineDanger => this.HasLiveErrors || string.Equals(this.PhaseText, "Error", StringComparison.Ordinal);

    public bool IsHeadlineRunning => this.IsRunning && !this.IsHeadlineDanger;

    public bool IsHeadlineHealthy => !this.IsRunning && !this.IsHeadlineDanger;

    public string HeadlineTitle
    {
        get
        {
            if (this.IsHeadlineDanger)
            {
                return string.Equals(this.PhaseText, "Error", StringComparison.Ordinal)
                    ? "Benchmark Failed"
                    : $"Attention · {this.ErrorsText} Errors";
            }

            if (this.IsRunning)
            {
                return $"{this.PhaseText} · {this.LiveRpsText} req/s";
            }

            if (string.Equals(this.PhaseText, "Completed", StringComparison.Ordinal))
            {
                return $"Healthy · {this.AvgRpsText} req/s";
            }

            return "Ready to Benchmark";
        }
    }

    public string HeadlineDetail
    {
        get
        {
            string scenario = this.Scenarios[Math.Clamp(this.SelectedScenarioIndex, 0, this.Scenarios.Count - 1)];
            if (this.IsRunning)
            {
                return $"{scenario} across {this.Concurrency} concurrent clients ({this.ProgressPercent:F0}% complete).";
            }

            if (string.Equals(this.PhaseText, "Completed", StringComparison.Ordinal))
            {
                return $"Completed {this.TotalOpsText} operations · p50 {this.P50Text} · p95 {this.P95Text} · {this.MbpsText}.";
            }

            return $"{scenario} configured with {this.Concurrency} clients for {this.DurationSeconds}s measurement.";
        }
    }

    public bool IsPayload16 => this.PayloadBytes == 16;

    public bool IsPayload256 => this.PayloadBytes == 256;

    public bool IsPayload1024 => this.PayloadBytes == 1024;

    public bool IsPayload4096 => this.PayloadBytes == 4096;

    public bool IsPayload16384 => this.PayloadBytes == 16384;

    public bool IsPayload65536 => this.PayloadBytes == 65536;

    partial void OnSelectedScenarioIndexChanged(int value)
    {
        this.OnPropertyChanged(nameof(this.IsVariablePayloadScenario));
        this.OnPropertyChanged(nameof(this.IsBurstScenario));
        this.OnPropertyChanged(nameof(this.HeadlineDetail));
    }

    partial void OnConcurrencyChanged(int value) => this.OnPropertyChanged(nameof(this.HeadlineDetail));

    partial void OnDurationSecondsChanged(int value) => this.OnPropertyChanged(nameof(this.HeadlineDetail));

    partial void OnIsRunningChanged(bool value) => this.NotifyHeadlineProperties();

    partial void OnPhaseTextChanged(string value) => this.NotifyHeadlineProperties();

    partial void OnHasLiveErrorsChanged(bool value) => this.NotifyHeadlineProperties();

    partial void OnChartWindowSamplesChanged(int value)
    {
        this.OnPropertyChanged(nameof(this.IsWindow30s));
        this.OnPropertyChanged(nameof(this.IsWindow60s));
        this.OnPropertyChanged(nameof(this.IsWindowAll));
        this.RefreshChartWindow();
    }

    partial void OnPayloadBytesChanged(int value)
    {
        this.OnPropertyChanged(nameof(this.IsPayload16));
        this.OnPropertyChanged(nameof(this.IsPayload256));
        this.OnPropertyChanged(nameof(this.IsPayload1024));
        this.OnPropertyChanged(nameof(this.IsPayload4096));
        this.OnPropertyChanged(nameof(this.IsPayload16384));
        this.OnPropertyChanged(nameof(this.IsPayload65536));
    }

    [RelayCommand]
    private void SetChartWindow(string samplesText)
    {
        if (int.TryParse(samplesText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int samples))
        {
            this.ChartWindowSamples = samples;
        }
    }

    [RelayCommand]
    private void SetPayloadPreset(string bytesText)
    {
        if (int.TryParse(bytesText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int bytes))
        {
            this.PayloadBytes = bytes;
        }
    }

    [RelayCommand(CanExecute = nameof(CanStartLoad))]
    private async Task StartLoadAsync()
    {
        this.IsRunning = true;
        this.HasLiveErrors = false;
        _rpsBuffer.Clear();
        _latBuffer.Clear();
        _p50Buffer.Clear();
        _mbpsBuffer.Clear();
        _timestampsBuffer.Clear();
        this.RpsHistory = Array.Empty<double>();
        this.LatencyP95History = Array.Empty<double>();
        this.LatencyP50History = Array.Empty<double>();
        this.ThroughputMbpsHistory = Array.Empty<double>();
        this.WindowStartText = "--:--:--";
        this.WindowEndText = "--:--:--";
        this.SampleCountText = "Every 250 ms";
        this.ProgressPercent = 0;
        this.PhaseText = "Connecting";

        _runCts = new CancellationTokenSource();
        LoadScenarioKind scenario = (LoadScenarioKind)Math.Clamp(this.SelectedScenarioIndex, 0, 4);
        HarnessEndpointOptions endpoint = _endpointProvider();

        LoadRunRequest request = new()
        {
            Endpoint = endpoint,
            Scenario = scenario,
            Concurrency = Math.Clamp(this.Concurrency, 1, 256),
            PayloadBytes = Math.Clamp(this.PayloadBytes, 0, 65_536),
            BurstFrameCount = Math.Clamp(this.BurstFrameCount, 1, 10_000),
            WarmupSeconds = Math.Clamp(this.WarmupSeconds, 0, 30),
            DurationSeconds = Math.Clamp(this.DurationSeconds, 1, 300)
        };

        _log($"Starting {scenario} ({endpoint.Transport}/{endpoint.Security}, c={request.Concurrency}, payload={request.PayloadBytes}B)...");

        bool finished = false;
        Progress<LoadLiveSnapshot> progress = new(snap => Dispatcher.UIThread.Post(() =>
        {
            if (!finished)
            {
                this.ApplySnapshot(snap);
            }
        }));

        try
        {
            LoadFinalReport report = await WorkloadRunner.RunAsync(request, progress, _runCts.Token);
            finished = true;

            this.PhaseText = "Completed";
            this.ProgressPercent = 100;
            this.AvgRpsText = report.AverageRps.ToString("N0", CultureInfo.InvariantCulture);
            this.MbpsText = string.Format(CultureInfo.InvariantCulture, "{0:F2} Mbps", report.ThroughputMbps);
            this.P50Text = string.Format(CultureInfo.InvariantCulture, "{0:F1} µs", report.P50Us);
            this.P95Text = string.Format(CultureInfo.InvariantCulture, "{0:F1} µs", report.P95Us);
            this.P99Text = string.Format(CultureInfo.InvariantCulture, "{0:F1} µs", report.P99Us);
            this.MaxLatencyText = string.Format(CultureInfo.InvariantCulture, "{0:F1} µs", report.MaxUs);
            this.TotalOpsText = report.TotalOperations.ToString("N0", CultureInfo.InvariantCulture);
            this.ErrorsText = report.TotalErrors.ToString("N0", CultureInfo.InvariantCulture);
            this.HasLiveErrors = report.TotalErrors > 0;
            this.NotifyHeadlineProperties();

            string mode = $"{report.Transport}/{(report.Security == HarnessSecurityMode.EncryptedAead ? "AEAD" : "Plain")}";
            string clientsAndIps = $"{report.Concurrency} ({report.DistinctObservedIps} IPs)";
            this.CompletedRuns.Insert(0, new LoadRunSummaryItem(
                DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                report.Scenario.ToString(),
                mode,
                clientsAndIps,
                report.PayloadBytes,
                this.AvgRpsText,
                this.MbpsText,
                this.P50Text,
                this.P95Text,
                this.P99Text,
                report.TotalErrors,
                report));

            _log($"Finished {report.Scenario} ({clientsAndIps}): avg={this.AvgRpsText} RPS, p95={this.P95Text}, p99={this.P99Text}, errs={report.TotalErrors}");
        }
        catch (OperationCanceledException)
        {
            finished = true;
            this.PhaseText = "Cancelled";
            _log("Load benchmark cancelled.");
        }
        catch (Exception ex)
        {
            finished = true;
            this.PhaseText = "Error";
            _log($"Load benchmark failed: {ex.Message}");
        }
        finally
        {
            finished = true;
            _runCts?.Dispose();
            _runCts = null;
            this.IsRunning = false;
        }
    }

    private bool CanStartLoad() => !this.IsRunning;

    [RelayCommand(CanExecute = nameof(CanStopLoad))]
    private void StopLoad() => _runCts?.Cancel();

    private bool CanStopLoad() => this.IsRunning;

    [RelayCommand]
    private void RemoveRun(LoadRunSummaryItem? item)
    {
        if (item is not null)
        {
            _ = this.CompletedRuns.Remove(item);
        }
    }

    [RelayCommand]
    private void ClearHistory() => this.CompletedRuns.Clear();

    public string BuildMarkdownReport()
    {
        List<LoadFinalReport> reports = new(this.CompletedRuns.Count);
        for (int i = 0; i < this.CompletedRuns.Count; i++)
        {
            reports.Add(this.CompletedRuns[i].Report);
        }

        return LoadFinalReport.FormatMarkdownTable(reports);
    }

    public void Dispose()
    {
        _runCts?.Dispose();
        _runCts = null;
    }

    public void RefreshChartWindow()
    {
        int total = _rpsBuffer.Count;
        if (total == 0)
        {
            this.RpsHistory = Array.Empty<double>();
            this.LatencyP95History = Array.Empty<double>();
            this.LatencyP50History = Array.Empty<double>();
            this.ThroughputMbpsHistory = Array.Empty<double>();
            this.WindowStartText = "--:--:--";
            this.WindowEndText = "--:--:--";
            this.SampleCountText = "Every 250 ms";
            return;
        }

        int start = this.ChartWindowSamples > 0 && total > this.ChartWindowSamples
            ? total - this.ChartWindowSamples
            : 0;
        int count = total - start;

        this.RpsHistory = _rpsBuffer.GetRange(start, count);
        this.LatencyP95History = _latBuffer.GetRange(start, count);
        this.LatencyP50History = _p50Buffer.GetRange(start, count);
        this.ThroughputMbpsHistory = _mbpsBuffer.GetRange(start, count);
        this.WindowStartText = _timestampsBuffer[start].ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        this.WindowEndText = _timestampsBuffer[total - 1].ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        this.SampleCountText = $"Every 250 ms · {count} samples";
    }

    private void ApplySnapshot(LoadLiveSnapshot snap)
    {
        this.PhaseText = snap.Phase;
        this.ProgressPercent = snap.ProgressPercent;
        this.LiveRpsText = snap.CurrentRps.ToString("N0", CultureInfo.InvariantCulture);
        this.AvgRpsText = snap.AverageRps.ToString("N0", CultureInfo.InvariantCulture);
        this.MbpsText = string.Format(CultureInfo.InvariantCulture, "{0:F2} Mbps", snap.ThroughputMbps);
        this.P50Text = string.Format(CultureInfo.InvariantCulture, "{0:F1} µs", snap.P50Us);
        this.P95Text = string.Format(CultureInfo.InvariantCulture, "{0:F1} µs", snap.P95Us);
        this.P99Text = string.Format(CultureInfo.InvariantCulture, "{0:F1} µs", snap.P99Us);
        this.MaxLatencyText = string.Format(CultureInfo.InvariantCulture, "{0:F1} µs", snap.MaxUs);
        this.TotalOpsText = snap.TotalOperations.ToString("N0", CultureInfo.InvariantCulture);
        this.ErrorsText = snap.TotalErrors.ToString("N0", CultureInfo.InvariantCulture);
        this.HasLiveErrors = snap.TotalErrors > 0;
        this.NotifyHeadlineProperties();

        _rpsBuffer.Add(snap.CurrentRps);
        _latBuffer.Add(snap.P95Us);
        _p50Buffer.Add(snap.P50Us);
        _mbpsBuffer.Add(snap.ThroughputMbps);
        _timestampsBuffer.Add(DateTime.Now);

        if (_rpsBuffer.Count > MaxStoredSamples)
        {
            _rpsBuffer.RemoveAt(0);
            _latBuffer.RemoveAt(0);
            _p50Buffer.RemoveAt(0);
            _mbpsBuffer.RemoveAt(0);
            _timestampsBuffer.RemoveAt(0);
        }

        this.RefreshChartWindow();
    }

    private void NotifyHeadlineProperties()
    {
        this.OnPropertyChanged(nameof(this.IsHeadlineDanger));
        this.OnPropertyChanged(nameof(this.IsHeadlineRunning));
        this.OnPropertyChanged(nameof(this.IsHeadlineHealthy));
        this.OnPropertyChanged(nameof(this.HeadlineTitle));
        this.OnPropertyChanged(nameof(this.HeadlineDetail));
    }
}
