// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nalix.Harness.Socket.Connection;

namespace Nalix.Harness.Desktop.ViewModels;

internal sealed partial class InteractiveLabViewModel : ObservableObject
{
    private readonly Func<HarnessClientSession?> _sessionProvider;
    private readonly Action<string> _log;
    private ulong _sequence;

    [ObservableProperty]
    private int _echoPayloadBytes = 512;

    [ObservableProperty]
    private string _echoResultText = "Not tested";

    [ObservableProperty]
    private int _burstFrameCount = 200;

    [ObservableProperty]
    private int _burstPayloadBytes = 1024;

    [ObservableProperty]
    private string _burstResultText = "Not tested";

    [ObservableProperty]
    private string _clientName = "desktop-tester";

    [ObservableProperty]
    private string _sessionStatusText = "Not logged in";

    [ObservableProperty]
    private string _stateKey = "harness.counter";

    [ObservableProperty]
    private long _stateDelta = 1;

    [ObservableProperty]
    private string _stateResultText = "-";

    [ObservableProperty]
    private string _groupName = "perf-room";

    [ObservableProperty]
    private string _broadcastMessage = "hello from Nalix.Harness";

    [ObservableProperty]
    private string _groupStatusText = "Not joined";

    public InteractiveLabViewModel(Func<HarnessClientSession?> sessionProvider, Action<string> log)
    {
        _sessionProvider = sessionProvider;
        _log = log;
        this.GroupFeed.CollectionChanged += (_, _) => this.OnPropertyChanged(nameof(this.HasGroupFeed));
    }

    public ObservableCollection<string> GroupFeed { get; } = [];

    public bool HasGroupFeed => this.GroupFeed.Count > 0;

    public bool IsEcho64 => this.EchoPayloadBytes == 64;

    public bool IsEcho512 => this.EchoPayloadBytes == 512;

    public bool IsEcho4096 => this.EchoPayloadBytes == 4096;

    public bool IsEcho16384 => this.EchoPayloadBytes == 16384;

    partial void OnEchoPayloadBytesChanged(int value)
    {
        this.OnPropertyChanged(nameof(this.IsEcho64));
        this.OnPropertyChanged(nameof(this.IsEcho512));
        this.OnPropertyChanged(nameof(this.IsEcho4096));
        this.OnPropertyChanged(nameof(this.IsEcho16384));
    }

    public void OnGroupPushReceived(GroupPushMessage push)
    {
        string line = string.Format(
            CultureInfo.InvariantCulture,
            "[{0}] #{1} from conn={2}: {3} ({4:F1} µs)",
            push.GroupName,
            push.Sequence,
            push.SenderConnectionId,
            push.Message,
            push.OneWayMicroseconds);

        Dispatcher.UIThread.Post(() =>
        {
            this.GroupFeed.Insert(0, line);
            while (this.GroupFeed.Count > 100)
            {
                this.GroupFeed.RemoveAt(this.GroupFeed.Count - 1);
            }
        });
    }

    [RelayCommand]
    private void ClearGroupFeed() => this.GroupFeed.Clear();

    [RelayCommand]
    private void SetEchoPreset(string bytesText)
    {
        if (int.TryParse(bytesText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int bytes))
        {
            this.EchoPayloadBytes = bytes;
        }
    }

    [RelayCommand]
    private async Task SendPingFixedAsync()
    {
        HarnessClientSession? session = this.RequireConnectedSession();
        if (session is null)
        {
            return;
        }

        try
        {
            EchoCallResult res = await session.PingFixedAsync(++_sequence);
            this.EchoResultText = string.Format(CultureInfo.InvariantCulture, "Ping 16B seq={0} -> {1:F1} µs", res.Sequence, res.RoundTripMicroseconds);
            _log(this.EchoResultText);
        }
        catch (Exception ex)
        {
            this.EchoResultText = $"Error: {ex.Message}";
            _log(this.EchoResultText);
        }
    }

    [RelayCommand]
    private async Task SendEchoPayloadAsync()
    {
        HarnessClientSession? session = this.RequireConnectedSession();
        if (session is null)
        {
            return;
        }

        try
        {
            int size = Math.Clamp(this.EchoPayloadBytes, 0, 65_536);
            byte[] data = new byte[size];
            Array.Fill(data, (byte)0x5A);

            EchoCallResult res = await session.EchoPayloadAsync(++_sequence, data);
            this.EchoResultText = string.Format(
                CultureInfo.InvariantCulture,
                "Echo {0}B seq={1} -> {2:F1} µs",
                res.PayloadBytes,
                res.Sequence,
                res.RoundTripMicroseconds);
            _log(this.EchoResultText);
        }
        catch (Exception ex)
        {
            this.EchoResultText = $"Error: {ex.Message}";
            _log(this.EchoResultText);
        }
    }

    [RelayCommand]
    private async Task RunBurstStreamAsync()
    {
        HarnessClientSession? session = this.RequireConnectedSession();
        if (session is null)
        {
            return;
        }

        try
        {
            BurstStreamSummary sum = await session.RunBurstStreamAsync(
                Math.Clamp(this.BurstFrameCount, 0, 100_000),
                Math.Clamp(this.BurstPayloadBytes, 0, 65_536));

            this.BurstResultText = string.Format(
                CultureInfo.InvariantCulture,
                "{0} frames ({1:N0} B) in {2:F2} ms -> {3:F2} Mbps",
                sum.FramesReceived,
                sum.TotalBytes,
                sum.ElapsedMilliseconds,
                sum.ThroughputMbps);
            _log($"Burst stream: {this.BurstResultText}");
        }
        catch (Exception ex)
        {
            this.BurstResultText = $"Error: {ex.Message}";
            _log(this.BurstResultText);
        }
    }

    [RelayCommand]
    private async Task LoginSessionAsync()
    {
        HarnessClientSession? session = this.RequireConnectedSession();
        if (session is null)
        {
            return;
        }

        try
        {
            SessionLoginResult res = await session.LoginAsync(this.ClientName);
            this.SessionStatusText = $"Status={res.Status}, Conn={res.ConnectionId}, Level={res.GrantedLevel}";
            _log($"Session login: {this.SessionStatusText}");
        }
        catch (Exception ex)
        {
            this.SessionStatusText = $"Error: {ex.Message}";
            _log(this.SessionStatusText);
        }
    }

    [RelayCommand]
    private async Task MutateStateAsync()
    {
        HarnessClientSession? session = this.RequireConnectedSession();
        if (session is null)
        {
            return;
        }

        try
        {
            StateResult res = await session.MutateStateAsync(this.StateKey, this.StateDelta);
            this.StateResultText = $"Status={res.Status}, Value={res.CurrentValue}, TotalMutations={res.TotalMutations}";
            _log($"State mutate [{this.StateKey}]: {this.StateResultText}");
        }
        catch (Exception ex)
        {
            this.StateResultText = $"Error: {ex.Message}";
            _log(this.StateResultText);
        }
    }

    [RelayCommand]
    private async Task QueryStateAsync()
    {
        HarnessClientSession? session = this.RequireConnectedSession();
        if (session is null)
        {
            return;
        }

        try
        {
            StateResult res = await session.QueryStateAsync(this.StateKey);
            this.StateResultText = $"Status={res.Status}, Value={res.CurrentValue}, Keys={res.KeyCount}, TotalMutations={res.TotalMutations}";
            _log($"State query [{this.StateKey}]: {this.StateResultText}");
        }
        catch (Exception ex)
        {
            this.StateResultText = $"Error: {ex.Message}";
            _log(this.StateResultText);
        }
    }

    [RelayCommand]
    private async Task JoinGroupAsync()
    {
        HarnessClientSession? session = this.RequireConnectedSession();
        if (session is null)
        {
            return;
        }

        try
        {
            GroupActionResult res = await session.JoinGroupAsync(this.GroupName);
            this.GroupStatusText = $"Joined '{this.GroupName}' (Members={res.Count})";
            _log(this.GroupStatusText);
        }
        catch (Exception ex)
        {
            this.GroupStatusText = $"Error: {ex.Message}";
            _log(this.GroupStatusText);
        }
    }

    [RelayCommand]
    private async Task LeaveGroupAsync()
    {
        HarnessClientSession? session = this.RequireConnectedSession();
        if (session is null)
        {
            return;
        }

        try
        {
            GroupActionResult res = await session.LeaveGroupAsync(this.GroupName);
            this.GroupStatusText = $"Left '{this.GroupName}' (Remaining={res.Count})";
            _log(this.GroupStatusText);
        }
        catch (Exception ex)
        {
            this.GroupStatusText = $"Error: {ex.Message}";
            _log(this.GroupStatusText);
        }
    }

    [RelayCommand]
    private async Task BroadcastGroupAsync()
    {
        HarnessClientSession? session = this.RequireConnectedSession();
        if (session is null)
        {
            return;
        }

        try
        {
            GroupActionResult res = await session.BroadcastGroupAsync(this.GroupName, ++_sequence, this.BroadcastMessage);
            this.GroupStatusText = $"Broadcast sent to {res.Count} member(s)";
            _log(this.GroupStatusText);
        }
        catch (Exception ex)
        {
            this.GroupStatusText = $"Error: {ex.Message}";
            _log(this.GroupStatusText);
        }
    }

    private HarnessClientSession? RequireConnectedSession()
    {
        HarnessClientSession? session = _sessionProvider();
        if (session is null || !session.IsConnected)
        {
            _log("Connect to the server first before running interactive tests.");
            return null;
        }

        return session;
    }
}
