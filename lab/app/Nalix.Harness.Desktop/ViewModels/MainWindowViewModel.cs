// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Styling;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nalix.Harness.Contracts.Wire;
using Nalix.Harness.Desktop.Persistence;
using Nalix.Harness.Socket.Connection;

namespace Nalix.Harness.Desktop.ViewModels;

internal sealed record ActivityLogEntry(
    string Timestamp,
    string Level,
    string Message,
    bool IsError,
    bool IsSuccess);

internal sealed partial class MainWindowViewModel : ObservableObject
{
    private HarnessClientSession? _activeSession;
    private IDisposable? _groupSubscription;
    private int _toastVersion;

    [ObservableProperty]
    private int _selectedNavIndex;

    [ObservableProperty]
    private bool _isDarkTheme = true;

    [ObservableProperty]
    private bool _isConsoleOpen;

    [ObservableProperty]
    private bool _isToastVisible;

    [ObservableProperty]
    private string _toastTitle = string.Empty;

    [ObservableProperty]
    private string _toastMessage = string.Empty;

    [ObservableProperty]
    private bool _isToastError;

    [ObservableProperty]
    private string _host = "127.0.0.1";

    [ObservableProperty]
    private int _tcpPort = 57206;

    [ObservableProperty]
    private int _webSocketPort = 57207;

    [ObservableProperty]
    private string _webSocketPath = "/ws/";

    [ObservableProperty]
    private int _selectedTransportIndex;

    [ObservableProperty]
    private int _selectedSecurityIndex = 1;

    [ObservableProperty]
    private bool _allowTofu = true;

    [ObservableProperty]
    private int _selectedIpModeIndex;

    [ObservableProperty]
    private string _customIpOrCidr = "45.76.0.0/16";

    [ObservableProperty]
    private bool _tcpProxyProtocolEnabled;

    [ObservableProperty]
    private string _serverPublicKeyHex = string.Empty;

    [ObservableProperty]
    private string _keyFingerprintDisplay = "TOFU (unpinned)";

    [ObservableProperty]
    private bool _isConnected;

    [ObservableProperty]
    private string _connectionBadgeText = "Disconnected";

    [ObservableProperty]
    private string _observedClientIpDisplay = "Unconnected";

    [ObservableProperty]
    private string _connectButtonText = "Connect";

    [ObservableProperty]
    private string _quickPingText = "-";

    [ObservableProperty]
    private string _newProfileName = "Custom VPS";

    [ObservableProperty]
    private ServerProfileItem? _selectedProfile;

    [ObservableProperty]
    private string _latestLogPreview = "Workbench ready.";

    [ObservableProperty]
    private int _logCount;

    public MainWindowViewModel()
    {
        this.LoadBenchmark = new LoadBenchmarkViewModel(this.BuildEndpointOptions, this.AppendLog);
        this.InteractiveLab = new InteractiveLabViewModel(() => _activeSession, this.AppendLog);
        this.ServerControl = new ServerControlViewModel(
            this.BuildEndpointOptions,
            this.ReconnectIfConnectedAsync,
            this.OnServerPortsChanged,
            this.AppendLog,
            this.ShowToast);

        List<ServerProfileItem> saved = ProfileStore.Load();
        for (int i = 0; i < saved.Count; i++)
        {
            this.Profiles.Add(saved[i]);
        }

        if (this.Profiles.Count > 0)
        {
            this.SelectedProfile = this.Profiles[0];
        }

        this.SyncActiveProfileFlags();
        this.AppendLog("Nalix.Harness Desktop Workbench ready.");
    }

    public IReadOnlyList<string> TransportModes { get; } = ["TCP", "WebSocket"];

    public IReadOnlyList<string> SecurityModes { get; } = ["Plaintext", "Encrypted AEAD (X25519)"];

    public IReadOnlyList<string> IpSimulationModes { get; } =
    [
        "Real IP (Off)",
        "Random Public IPv4",
        "Random CIDR Pool",
        "Fixed Custom IP"
    ];

    public LoadBenchmarkViewModel LoadBenchmark { get; }

    public InteractiveLabViewModel InteractiveLab { get; }

    public ServerControlViewModel ServerControl { get; }

    public ObservableCollection<ServerProfileItem> Profiles { get; } = [];

    public ObservableCollection<ActivityLogEntry> ActivityLogs { get; } = [];

    public bool IsLoadTab => this.SelectedNavIndex == 0;

    public bool IsInteractiveTab => this.SelectedNavIndex == 1;

    public bool IsControlTab => this.SelectedNavIndex == 2;

    public bool IsProfilesTab => this.SelectedNavIndex == 3;

    public bool IsTcpTransport => this.SelectedTransportIndex == 0;

    public bool IsWebSocketTransport => this.SelectedTransportIndex == 1;

    public bool IsPlainSecurity => this.SelectedSecurityIndex == 0;

    public bool IsAeadSecurity => this.SelectedSecurityIndex == 1;

    public bool IsIpMode0 => this.SelectedIpModeIndex == 0;

    public bool IsIpMode1 => this.SelectedIpModeIndex == 1;

    public bool IsIpMode2 => this.SelectedIpModeIndex == 2;

    public bool IsIpMode3 => this.SelectedIpModeIndex == 3;

    public bool IsIpModeOff => this.SelectedIpModeIndex == 0;

    public bool IsIpSimulationActive => this.SelectedIpModeIndex > 0;

    public bool NeedsCustomIpInput => this.SelectedIpModeIndex is 2 or 3;

    public string ActiveEndpointDisplay => this.IsTcpTransport
        ? $"{this.Host}:{this.TcpPort}"
        : $"{this.Host}:{this.WebSocketPort}{this.WebSocketPath}";

    public string ActiveEndpointUriPreview => this.IsTcpTransport
        ? $"tcp://{this.Host}:{this.TcpPort}"
        : $"ws://{this.Host}:{this.WebSocketPort}{this.WebSocketPath}";

    public string ActiveModeSummary =>
        $"{(this.IsTcpTransport ? "TCP" : "WebSocket")} · {(this.IsAeadSecurity ? "AEAD X25519" : "Plaintext")}";

    public string ActiveProfileTitle
    {
        get
        {
            for (int i = 0; i < this.Profiles.Count; i++)
            {
                if (this.Profiles[i].IsActive)
                {
                    return this.Profiles[i].Name;
                }
            }

            return string.IsNullOrWhiteSpace(this.Host) ? "Custom Endpoint" : this.Host;
        }
    }

    public string TopbarSubtitle
    {
        get
        {
            string shortMode = $"{(this.IsTcpTransport ? "TCP" : "WS")} · {(this.IsAeadSecurity ? "AEAD" : "Plain")}";
            return this.IsIpSimulationActive
                ? $"{this.ActiveEndpointDisplay} · {shortMode} · {this.ActiveIpSummary}"
                : $"{this.ActiveEndpointDisplay} · {shortMode}";
        }
    }

    public string StatusPillText
    {
        get
        {
            if (!this.IsConnected)
            {
                return "Offline";
            }

            return string.Equals(this.QuickPingText, "-", StringComparison.Ordinal)
                ? "Live"
                : $"Live, {this.QuickPingText}";
        }
    }

    public string ActiveIpSummary
    {
        get
        {
            string baseText = this.SelectedIpModeIndex switch
            {
                1 => "Random Public IPv4",
                2 => $"CIDR {this.CustomIpOrCidr}",
                3 => $"IP {this.CustomIpOrCidr}",
                _ => "Real IP"
            };

            return this.IsTcpTransport && this.TcpProxyProtocolEnabled
                ? $"{baseText} · Proxy v2"
                : baseText;
        }
    }

    partial void OnSelectedNavIndexChanged(int value)
    {
        this.OnPropertyChanged(nameof(this.IsLoadTab));
        this.OnPropertyChanged(nameof(this.IsInteractiveTab));
        this.OnPropertyChanged(nameof(this.IsControlTab));
        this.OnPropertyChanged(nameof(this.IsProfilesTab));
    }

    partial void OnHostChanged(string value)
    {
        this.OnPropertyChanged(nameof(this.ActiveEndpointDisplay));
        this.OnPropertyChanged(nameof(this.ActiveEndpointUriPreview));
        this.SyncActiveProfileFlags();
    }

    partial void OnTcpPortChanged(int value)
    {
        this.OnPropertyChanged(nameof(this.ActiveEndpointDisplay));
        this.OnPropertyChanged(nameof(this.ActiveEndpointUriPreview));
        this.SyncActiveProfileFlags();
    }

    partial void OnWebSocketPortChanged(int value)
    {
        this.OnPropertyChanged(nameof(this.ActiveEndpointDisplay));
        this.OnPropertyChanged(nameof(this.ActiveEndpointUriPreview));
        this.SyncActiveProfileFlags();
    }

    partial void OnWebSocketPathChanged(string value)
    {
        this.OnPropertyChanged(nameof(this.ActiveEndpointDisplay));
        this.OnPropertyChanged(nameof(this.ActiveEndpointUriPreview));
        this.SyncActiveProfileFlags();
    }

    partial void OnSelectedTransportIndexChanged(int value)
    {
        this.OnPropertyChanged(nameof(this.IsTcpTransport));
        this.OnPropertyChanged(nameof(this.IsWebSocketTransport));
        this.OnPropertyChanged(nameof(this.ActiveEndpointDisplay));
        this.OnPropertyChanged(nameof(this.ActiveEndpointUriPreview));
        this.OnPropertyChanged(nameof(this.ActiveModeSummary));
        this.OnPropertyChanged(nameof(this.ActiveIpSummary));
        this.SyncActiveProfileFlags();
    }

    partial void OnSelectedSecurityIndexChanged(int value)
    {
        this.OnPropertyChanged(nameof(this.IsPlainSecurity));
        this.OnPropertyChanged(nameof(this.IsAeadSecurity));
        this.OnPropertyChanged(nameof(this.ActiveModeSummary));
        this.SyncActiveProfileFlags();
    }

    partial void OnSelectedIpModeIndexChanged(int value)
    {
        this.OnPropertyChanged(nameof(this.IsIpMode0));
        this.OnPropertyChanged(nameof(this.IsIpMode1));
        this.OnPropertyChanged(nameof(this.IsIpMode2));
        this.OnPropertyChanged(nameof(this.IsIpMode3));
        this.OnPropertyChanged(nameof(this.IsIpModeOff));
        this.OnPropertyChanged(nameof(this.IsIpSimulationActive));
        this.OnPropertyChanged(nameof(this.NeedsCustomIpInput));
        this.OnPropertyChanged(nameof(this.ActiveIpSummary));
        this.SyncActiveProfileFlags();
    }

    partial void OnCustomIpOrCidrChanged(string value)
    {
        this.OnPropertyChanged(nameof(this.ActiveIpSummary));
        this.SyncActiveProfileFlags();
    }

    partial void OnTcpProxyProtocolEnabledChanged(bool value)
    {
        this.OnPropertyChanged(nameof(this.ActiveIpSummary));
        this.SyncActiveProfileFlags();
    }

    partial void OnIsConnectedChanged(bool value) => this.OnPropertyChanged(nameof(this.StatusPillText));

    partial void OnQuickPingTextChanged(string value) => this.OnPropertyChanged(nameof(this.StatusPillText));

    partial void OnServerPublicKeyHexChanged(string value)
    {
        this.KeyFingerprintDisplay = HarnessClientSession.IsValidPublicKeyHex(value)
            ? HarnessClientSession.FormatFingerprint(value)
            : "TOFU (unpinned)";
    }

    [RelayCommand]
    private void SelectNav(string indexText)
    {
        if (int.TryParse(indexText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
        {
            this.SelectedNavIndex = index;
        }
    }

    [RelayCommand]
    private void ToggleTheme()
    {
        this.IsDarkTheme = !this.IsDarkTheme;
        if (Application.Current is { } app)
        {
            app.RequestedThemeVariant = this.IsDarkTheme ? ThemeVariant.Dark : ThemeVariant.Light;
        }
    }

    [RelayCommand]
    private void ToggleConsole() => this.IsConsoleOpen = !this.IsConsoleOpen;

    [RelayCommand]
    private void DismissToast() => this.IsToastVisible = false;

    [RelayCommand]
    private void SetTransport(string indexText)
    {
        if (int.TryParse(indexText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
        {
            this.SelectedTransportIndex = Math.Clamp(index, 0, 1);
        }
    }

    [RelayCommand]
    private void SetSecurity(string indexText)
    {
        if (int.TryParse(indexText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
        {
            this.SelectedSecurityIndex = Math.Clamp(index, 0, 1);
        }
    }

    [RelayCommand]
    private void SetIpMode(string indexText)
    {
        if (int.TryParse(indexText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
        {
            this.SelectedIpModeIndex = Math.Clamp(index, 0, 3);
        }
    }

    [RelayCommand]
    private void ClearPinnedKey()
    {
        this.ServerPublicKeyHex = string.Empty;
        this.AllowTofu = true;
        this.ShowToast("Key Pin Cleared", "Reverted to TOFU for next handshake.");
    }

    [RelayCommand]
    private async Task ProbeKeyAsync()
    {
        this.AppendLog($"Probing X25519 key on {this.Host}...");
        KeyProbeResult result = await HarnessClientSession.ProbeServerKeyAsync(this.BuildEndpointOptions());
        if (!result.Success)
        {
            this.AppendLog($"Probe failed: {result.ErrorMessage}");
            this.ShowToast("Key Probe Failed", result.ErrorMessage ?? "Unknown error.", isError: true);
            return;
        }

        this.ServerPublicKeyHex = result.PublicKeyHex;
        this.AllowTofu = false;
        this.AppendLog($"Pinned key {result.Fingerprint} (Wire=v{result.ServerVersion}, {result.HandshakeMs:F1} ms).");
        this.ShowToast("Server Key Pinned", $"{result.Fingerprint} ({result.HandshakeMs:F1} ms)");
    }

    [RelayCommand]
    private async Task ToggleConnectAsync()
    {
        if (this.IsConnected)
        {
            await this.DisconnectAsync();
            return;
        }

        await this.ConnectCoreAsync();
    }

    [RelayCommand]
    private async Task QuickPingAsync()
    {
        if (_activeSession is null || !_activeSession.IsConnected)
        {
            await this.ConnectCoreAsync();
        }

        if (_activeSession is null || !_activeSession.IsConnected)
        {
            return;
        }

        try
        {
            EchoCallResult res = await _activeSession.PingFixedAsync(1);
            this.QuickPingText = string.Format(CultureInfo.InvariantCulture, "{0:F1} µs", res.RoundTripMicroseconds);
            this.AppendLog($"Quick Ping -> {this.QuickPingText}");
        }
        catch (Exception ex)
        {
            this.QuickPingText = "Err";
            this.AppendLog($"Quick Ping failed: {ex.Message}");
            this.ShowToast("Ping Failed", ex.Message, isError: true);
        }
    }

    [RelayCommand]
    private void ApplySelectedProfile()
    {
        if (this.SelectedProfile is null)
        {
            return;
        }

        this.Host = this.SelectedProfile.Host;
        this.TcpPort = this.SelectedProfile.TcpPort;
        this.WebSocketPort = this.SelectedProfile.WebSocketPort;
        this.WebSocketPath = this.SelectedProfile.WebSocketPath;
        this.SelectedTransportIndex = (int)this.SelectedProfile.Transport;
        this.SelectedSecurityIndex = (int)this.SelectedProfile.Security;
        this.ServerPublicKeyHex = this.SelectedProfile.ServerPublicKeyHex;
        this.AllowTofu = this.SelectedProfile.AllowTofu;
        this.SelectedIpModeIndex = (int)this.SelectedProfile.IpMode;
        this.CustomIpOrCidr = this.SelectedProfile.CustomIpOrCidr;
        this.TcpProxyProtocolEnabled = this.SelectedProfile.TcpProxyProtocol;
        this.SyncActiveProfileFlags();
        this.AppendLog($"Loaded profile '{this.SelectedProfile.Name}'.");
        this.ShowToast("Profile Loaded", $"{this.SelectedProfile.Name} ({this.ActiveEndpointDisplay})");
    }

    [RelayCommand]
    private void QuickSwitchProfile(ServerProfileItem? profile)
    {
        if (profile is null)
        {
            return;
        }

        this.SelectedProfile = profile;
        this.ApplySelectedProfile();
    }

    [RelayCommand]
    private void SaveCurrentProfile()
    {
        string name = string.IsNullOrWhiteSpace(this.NewProfileName) ? this.Host : this.NewProfileName.Trim();
        ServerProfileItem item = new()
        {
            Name = name,
            Host = this.Host,
            TcpPort = (ushort)Math.Clamp(this.TcpPort, 1, 65535),
            WebSocketPort = (ushort)Math.Clamp(this.WebSocketPort, 1, 65535),
            WebSocketPath = this.WebSocketPath,
            Transport = (HarnessTransportKind)this.SelectedTransportIndex,
            Security = (HarnessSecurityMode)this.SelectedSecurityIndex,
            ServerPublicKeyHex = this.ServerPublicKeyHex,
            AllowTofu = this.AllowTofu,
            IpMode = (SimulatedIpMode)Math.Clamp(this.SelectedIpModeIndex, 0, 3),
            CustomIpOrCidr = this.CustomIpOrCidr,
            TcpProxyProtocol = this.TcpProxyProtocolEnabled
        };

        this.Profiles.Add(item);
        this.SelectedProfile = item;
        this.SyncActiveProfileFlags();
        ProfileStore.Save([.. this.Profiles]);
        this.AppendLog($"Saved profile '{name}'.");
        this.ShowToast("Profile Saved", name);
    }

    [RelayCommand]
    private void DeleteProfile(ServerProfileItem? profile)
    {
        if (profile is null || this.Profiles.Count <= 1)
        {
            return;
        }

        _ = this.Profiles.Remove(profile);
        if (ReferenceEquals(this.SelectedProfile, profile))
        {
            this.SelectedProfile = this.Profiles.Count > 0 ? this.Profiles[0] : null;
        }

        this.SyncActiveProfileFlags();
        ProfileStore.Save([.. this.Profiles]);
        this.ShowToast("Profile Removed", profile.Name);
    }

    [RelayCommand]
    private void ClearLogs()
    {
        this.ActivityLogs.Clear();
        this.LogCount = 0;
        this.LatestLogPreview = "Console cleared.";
    }

    public void NotifyMarkdownCopied(int runCount)
        => this.ShowToast("Copied Markdown Report", $"{runCount} benchmark run(s) copied to clipboard.");

    public void ShowToast(string title, string message, bool isError = false)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            int version = ++_toastVersion;
            this.ToastTitle = title;
            this.ToastMessage = message;
            this.IsToastError = isError;
            this.IsToastVisible = true;

            await Task.Delay(3200);
            if (_toastVersion == version)
            {
                this.IsToastVisible = false;
            }
        });
    }

    public HarnessEndpointOptions BuildEndpointOptions() => new()
    {
        Host = this.Host.Trim(),
        TcpPort = (ushort)Math.Clamp(this.TcpPort, 1, 65535),
        WebSocketPort = (ushort)Math.Clamp(this.WebSocketPort, 1, 65535),
        WebSocketPath = this.WebSocketPath,
        Transport = (HarnessTransportKind)Math.Clamp(this.SelectedTransportIndex, 0, 1),
        Security = (HarnessSecurityMode)Math.Clamp(this.SelectedSecurityIndex, 0, 1),
        ServerPublicKeyHex = this.ServerPublicKeyHex,
        AllowTofu = this.AllowTofu,
        IpMode = (SimulatedIpMode)Math.Clamp(this.SelectedIpModeIndex, 0, 3),
        CustomIpOrCidr = this.CustomIpOrCidr,
        TcpProxyProtocol = this.TcpProxyProtocolEnabled
    };

    private void SyncActiveProfileFlags()
    {
        bool matchedOne = false;
        for (int i = 0; i < this.Profiles.Count; i++)
        {
            ServerProfileItem p = this.Profiles[i];
            bool match = !matchedOne
                && string.Equals(p.Host, this.Host, StringComparison.OrdinalIgnoreCase)
                && p.TcpPort == this.TcpPort
                && p.WebSocketPort == this.WebSocketPort
                && (int)p.Transport == this.SelectedTransportIndex
                && (int)p.Security == this.SelectedSecurityIndex;
            p.IsActive = match;
            if (match)
            {
                matchedOne = true;
            }
        }

        this.OnPropertyChanged(nameof(this.ActiveProfileTitle));
        this.OnPropertyChanged(nameof(this.TopbarSubtitle));
    }

    private async Task ConnectCoreAsync()
    {
        try
        {
            HarnessEndpointOptions opts = this.BuildEndpointOptions();
            HarnessClientSession session = new(opts);
            _groupSubscription = session.SubscribeGroupPushes(this.InteractiveLab.OnGroupPushReceived);

            using WireHelloReply reply = await session.ConnectAsync();
            _activeSession = session;
            this.IsConnected = true;
            this.ObservedClientIpDisplay = string.IsNullOrWhiteSpace(reply.ObservedClientIp)
                ? "Direct"
                : $"Observed {reply.ObservedClientIp}";
            this.ConnectionBadgeText = string.IsNullOrWhiteSpace(reply.ObservedClientIp)
                ? $"Connected · #{reply.ConnectionId}"
                : $"Connected · #{reply.ConnectionId} · {reply.ObservedClientIp}";
            this.ConnectButtonText = "Disconnect";

            if (string.IsNullOrWhiteSpace(this.ServerPublicKeyHex) && !string.IsNullOrWhiteSpace(session.ObservedServerPublicKeyHex))
            {
                this.ServerPublicKeyHex = session.ObservedServerPublicKeyHex;
            }

            this.AppendLog($"Connected ({opts.Transport}/{opts.Security}) conn={reply.ConnectionId}, ObservedIP={reply.ObservedClientIp}, Wire=v{reply.ServerVersion}.");
        }
        catch (Exception ex)
        {
            this.AppendLog($"Connect failed: {ex.Message}");
            this.ShowToast("Connection Failed", ex.Message, isError: true);
            await this.DisconnectAsync();
        }
    }

    private async Task DisconnectAsync()
    {
        _groupSubscription?.Dispose();
        _groupSubscription = null;

        if (_activeSession is not null)
        {
            await _activeSession.DisposeAsync();
            _activeSession = null;
        }

        this.IsConnected = false;
        this.ObservedClientIpDisplay = "Unconnected";
        this.ConnectionBadgeText = "Disconnected";
        this.ConnectButtonText = "Connect";
    }

    private async Task ReconnectIfConnectedAsync()
    {
        if (this.IsConnected)
        {
            await this.DisconnectAsync();
            await this.ConnectCoreAsync();
        }
    }

    private void OnServerPortsChanged(ushort tcpPort, ushort wsPort)
    {
        this.TcpPort = tcpPort;
        this.WebSocketPort = wsPort;
    }

    private void AppendLog(string message)
    {
        bool isError = message.Contains("failed", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Error", StringComparison.OrdinalIgnoreCase);
        bool isSuccess = !isError && (
            message.Contains("Connected", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Pinned", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Finished", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Saved", StringComparison.OrdinalIgnoreCase));
        string level = isError ? "ERR" : (isSuccess ? "OK" : "INFO");
        string timestamp = DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        ActivityLogEntry entry = new(timestamp, level, message, isError, isSuccess);

        Dispatcher.UIThread.Post(() =>
        {
            this.ActivityLogs.Insert(0, entry);
            while (this.ActivityLogs.Count > 200)
            {
                this.ActivityLogs.RemoveAt(this.ActivityLogs.Count - 1);
            }

            this.LogCount = this.ActivityLogs.Count;
            this.LatestLogPreview = $"[{timestamp}] {message}";
        });
    }
}
