// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Globalization;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nalix.Harness.Contracts.Wire;
using Nalix.Harness.Socket.Connection;

namespace Nalix.Harness.Desktop.ViewModels;

internal sealed partial class ServerControlViewModel : ObservableObject
{
    private readonly Func<HarnessEndpointOptions> _endpointProvider;
    private readonly Func<Task> _reconnectCallback;
    private readonly Action<string> _log;

    [ObservableProperty]
    private string _adminKey = "harness-admin";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ReloadRuntimeCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestartProcessCommand))]
    [NotifyCanExecuteChangedFor(nameof(ShutdownServerCommand))]
    [NotifyCanExecuteChangedFor(nameof(EnableTcpProxyCommand))]
    [NotifyCanExecuteChangedFor(nameof(DisableTcpProxyCommand))]
    private bool _confirmDangerousActions;

    [ObservableProperty]
    private string _tcpProxyStatusText = "-";

    [ObservableProperty]
    private string _statusBadge = "Unknown";

    [ObservableProperty]
    private string _uptimeText = "-";

    [ObservableProperty]
    private string _activeConnectionsText = "-";

    [ObservableProperty]
    private string _stateKeysText = "-";

    [ObservableProperty]
    private string _totalMutationsText = "-";

    [ObservableProperty]
    private string _reloadGenerationText = "-";

    [ObservableProperty]
    private string _portsText = "-";

    [ObservableProperty]
    private string _lastResponseMessage = "Press Refresh Status to query the server.";

    public ServerControlViewModel(
        Func<HarnessEndpointOptions> endpointProvider,
        Func<Task> reconnectCallback,
        Action<string> log)
    {
        _endpointProvider = endpointProvider;
        _reconnectCallback = reconnectCallback;
        _log = log;
    }

    public bool IsStatusOk => string.Equals(this.StatusBadge, "Ok", StringComparison.OrdinalIgnoreCase);

    public bool IsTcpProxyEnabled => string.Equals(this.TcpProxyStatusText, "ON (v2)", StringComparison.Ordinal);

    partial void OnStatusBadgeChanged(string value) => this.OnPropertyChanged(nameof(this.IsStatusOk));

    partial void OnTcpProxyStatusTextChanged(string value) => this.OnPropertyChanged(nameof(this.IsTcpProxyEnabled));

    [RelayCommand]
    private Task RefreshStatusAsync() => this.ExecuteControlAsync(ServerControlAction.Status, reconnectAfter: false);

    [RelayCommand(CanExecute = nameof(CanExecuteDangerousAction))]
    private Task ReloadRuntimeAsync() => this.ExecuteControlAsync(ServerControlAction.ReloadRuntime, reconnectAfter: true);

    [RelayCommand(CanExecute = nameof(CanExecuteDangerousAction))]
    private Task RestartProcessAsync() => this.ExecuteControlAsync(ServerControlAction.RestartProcess, reconnectAfter: true);

    [RelayCommand(CanExecute = nameof(CanExecuteDangerousAction))]
    private Task ShutdownServerAsync() => this.ExecuteControlAsync(ServerControlAction.Shutdown, reconnectAfter: false);

    [RelayCommand(CanExecute = nameof(CanExecuteDangerousAction))]
    private Task EnableTcpProxyAsync() => this.ExecuteControlAsync(ServerControlAction.EnableTcpProxyProtocol, reconnectAfter: true);

    [RelayCommand(CanExecute = nameof(CanExecuteDangerousAction))]
    private Task DisableTcpProxyAsync() => this.ExecuteControlAsync(ServerControlAction.DisableTcpProxyProtocol, reconnectAfter: true);

    private bool CanExecuteDangerousAction() => this.ConfirmDangerousActions;

    private async Task ExecuteControlAsync(ServerControlAction action, bool reconnectAfter)
    {
        HarnessEndpointOptions baseEndpoint = _endpointProvider();
        HarnessEndpointOptions controlEndpoint = new()
        {
            Host = baseEndpoint.Host,
            TcpPort = baseEndpoint.TcpPort,
            WebSocketPort = baseEndpoint.WebSocketPort,
            WebSocketPath = baseEndpoint.WebSocketPath,
            UseTls = baseEndpoint.UseTls,
            Transport = baseEndpoint.Transport,
            Security = HarnessSecurityMode.EncryptedAead,
            ServerPublicKeyHex = baseEndpoint.ServerPublicKeyHex,
            AllowTofu = baseEndpoint.AllowTofu,
            TimeoutMs = baseEndpoint.TimeoutMs
        };

        try
        {
            await using HarnessClientSession session = new(controlEndpoint);
            using WireHelloReply _ = await session.ConnectAsync();

            ServerStatusSnapshot snap = await session.ControlServerAsync(action, this.AdminKey);
            this.StatusBadge = snap.Status.ToString();
            this.UptimeText = $"{snap.UptimeSeconds}s";
            this.ActiveConnectionsText = snap.ActiveConnections.ToString(CultureInfo.InvariantCulture);
            this.StateKeysText = snap.StateKeyCount.ToString(CultureInfo.InvariantCulture);
            this.TotalMutationsText = snap.TotalMutations.ToString(CultureInfo.InvariantCulture);
            this.ReloadGenerationText = $"Gen #{snap.ReloadGeneration}";
            this.PortsText = $"TCP:{snap.TcpPort} / WS:{snap.WebSocketPort}";
            this.TcpProxyStatusText = snap.TcpProxyProtocolEnabled ? "ON (v2)" : "OFF";
            this.LastResponseMessage = snap.Message;

            _log($"ServerControl({action}) -> {snap.Status}: {snap.Message}");

            if (snap.Status == HarnessStatus.Ok && reconnectAfter)
            {
                await this.PollUntilAliveAsync(controlEndpoint);
            }
        }
        catch (Exception ex)
        {
            this.StatusBadge = "Error";
            this.LastResponseMessage = ex.Message;
            _log($"ServerControl({action}) failed: {ex.Message}");
        }
    }

    private async Task PollUntilAliveAsync(HarnessEndpointOptions endpoint)
    {
        this.LastResponseMessage = "Waiting for server to come back online...";
        for (int attempt = 1; attempt <= 20; attempt++)
        {
            await Task.Delay(500);
            try
            {
                await using HarnessClientSession probe = new(endpoint);
                using WireHelloReply _ = await probe.ConnectAsync();
                ServerStatusSnapshot status = await probe.ControlServerAsync(ServerControlAction.Status, this.AdminKey);
                this.ReloadGenerationText = $"Gen #{status.ReloadGeneration}";
                this.StatusBadge = status.Status.ToString();
                this.LastResponseMessage = $"Server online (Gen #{status.ReloadGeneration}).";
                _log(this.LastResponseMessage);
                await _reconnectCallback();
                return;
            }
            catch
            {
            }
        }

        this.LastResponseMessage = "Timed out waiting for server restart.";
        _log(this.LastResponseMessage);
    }
}
