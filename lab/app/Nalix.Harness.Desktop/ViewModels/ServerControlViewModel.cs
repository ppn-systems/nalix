// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Nalix.Harness.Contracts.Wire;
using Nalix.Harness.Desktop.Configuration;
using Nalix.Harness.Socket.Connection;

namespace Nalix.Harness.Desktop.ViewModels;

internal sealed partial class ServerControlViewModel : ObservableObject
{
    private const string DefaultTrustedProxyCidrs =
        "127.0.0.0/8\n::1/128\n10.0.0.0/8\n172.16.0.0/12\n192.168.0.0/16\n";

    private readonly Func<HarnessEndpointOptions> _endpointProvider;
    private readonly Func<Task> _reconnectCallback;
    private readonly Action<ushort, ushort> _portSyncedCallback;
    private readonly Action<string> _log;
    private readonly Action<string, string, bool> _notify;

    private string _baselineIniText = string.Empty;
    private string _baselineTrustedText = string.Empty;
    private string _baselineBlacklistText = string.Empty;
    private string _activeConfigHash = string.Empty;
    private bool _serverTcpProxyProtocolEnabled;
    private bool _suppressRawSync;

    [ObservableProperty]
    private string _adminKey = "harness-admin";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ReloadRuntimeCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestartProcessCommand))]
    [NotifyCanExecuteChangedFor(nameof(ShutdownServerCommand))]
    [NotifyCanExecuteChangedFor(nameof(RollbackBackupCommand))]
    [NotifyCanExecuteChangedFor(nameof(ResetLabDefaultsCommand))]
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
    private string _lastResponseMessage = "Press Sync Server to load live status and server.ini.";

    [ObservableProperty]
    private int _selectedEditorModeIndex;

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private bool _showModifiedOnly;

    [ObservableProperty]
    private IniSectionItem? _selectedSection;

    [ObservableProperty]
    private string _rawServerIniText = string.Empty;

    [ObservableProperty]
    private string _trustedProxiesText = string.Empty;

    [ObservableProperty]
    private string _blacklistText = string.Empty;

    [ObservableProperty]
    private bool _allowPortChange;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ApplyHotReloadCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplyAndRebuildCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportIniFileCommand))]
    private bool _hasServerConfigLoaded;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RollbackBackupCommand))]
    private bool _hasBackupOnServer;

    [ObservableProperty]
    private string _configHashDisplay = "unsynced";

    [ObservableProperty]
    private int _modifiedCount;

    [ObservableProperty]
    private string _sectionCountText = "0 sections";

    public ServerControlViewModel(
        Func<HarnessEndpointOptions> endpointProvider,
        Func<Task> reconnectCallback,
        Action<ushort, ushort> portSyncedCallback,
        Action<string> log,
        Action<string, string, bool> notify)
    {
        _endpointProvider = endpointProvider;
        _reconnectCallback = reconnectCallback;
        _portSyncedCallback = portSyncedCallback;
        _log = log;
        _notify = notify;
    }

    public ObservableCollection<IniSectionItem> Sections { get; } = [];

    public ObservableCollection<IniEntryItem> VisibleEntries { get; } = [];

    public bool IsStatusOk => string.Equals(this.StatusBadge, "Ok", StringComparison.OrdinalIgnoreCase);

    public bool IsVisualMode => this.SelectedEditorModeIndex == 0;

    public bool IsRawIniMode => this.SelectedEditorModeIndex == 1;

    public bool IsAccessListMode => this.SelectedEditorModeIndex == 2;

    public bool HasModifiedEntries => this.ModifiedCount > 0 || this.AreAccessListsModified();

    public string ModifiedSummaryText => this.HasModifiedEntries
        ? $"{this.ModifiedCount} INI + {(this.AreAccessListsModified() ? "lists" : "0 lists")} modified"
        : "In sync with server";

    public bool HasActiveSection => this.SelectedSection is not null;

    public string SelectedSectionTitle => !string.IsNullOrWhiteSpace(this.SearchQuery)
        ? $"Search: \"{this.SearchQuery.Trim()}\""
        : (this.SelectedSection?.Name ?? "No Section Loaded");

    public string SelectedSectionDescription => !string.IsNullOrWhiteSpace(this.SearchQuery)
        ? "Showing matching parameters across all server.ini sections."
        : (this.SelectedSection?.Description ?? "Click Sync Server to pull the active Nalix server.ini.");

    public bool IsSearchEmpty => string.IsNullOrWhiteSpace(this.SearchQuery);

    partial void OnStatusBadgeChanged(string value) => this.OnPropertyChanged(nameof(this.IsStatusOk));

    partial void OnSelectedEditorModeIndexChanged(int value)
    {
        if (value == 0 && !string.IsNullOrWhiteSpace(this.RawServerIniText) && this.Sections.Count > 0)
        {
            this.RebuildSectionsFromRaw(this.RawServerIniText);
        }

        this.OnPropertyChanged(nameof(this.IsVisualMode));
        this.OnPropertyChanged(nameof(this.IsRawIniMode));
        this.OnPropertyChanged(nameof(this.IsAccessListMode));
    }

    partial void OnSearchQueryChanged(string value)
    {
        this.OnPropertyChanged(nameof(this.IsSearchEmpty));
        this.OnPropertyChanged(nameof(this.SelectedSectionTitle));
        this.OnPropertyChanged(nameof(this.SelectedSectionDescription));
        this.RefreshVisibleEntries();
    }

    partial void OnShowModifiedOnlyChanged(bool value) => this.RefreshVisibleEntries();

    partial void OnSelectedSectionChanged(IniSectionItem? value)
    {
        this.OnPropertyChanged(nameof(this.HasActiveSection));
        this.OnPropertyChanged(nameof(this.SelectedSectionTitle));
        this.OnPropertyChanged(nameof(this.SelectedSectionDescription));
        this.RefreshVisibleEntries();
    }

    partial void OnRawServerIniTextChanged(string value)
    {
        if (_suppressRawSync)
        {
            return;
        }

        this.RebuildSectionsFromRaw(value);
    }

    partial void OnTrustedProxiesTextChanged(string value) => this.NotifyModificationIndicators();

    partial void OnBlacklistTextChanged(string value) => this.NotifyModificationIndicators();

    partial void OnModifiedCountChanged(int value) => this.NotifyModificationIndicators();

    [RelayCommand]
    private void SetEditorMode(string indexText)
    {
        if (int.TryParse(indexText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
        {
            this.SelectedEditorModeIndex = Math.Clamp(index, 0, 2);
        }
    }

    [RelayCommand]
    private void SelectSection(IniSectionItem? section)
    {
        if (section is null)
        {
            return;
        }

        this.SelectedSection = section;
        if (!string.IsNullOrWhiteSpace(this.SearchQuery))
        {
            this.SearchQuery = string.Empty;
        }
    }

    [RelayCommand]
    private void ClearSearch() => this.SearchQuery = string.Empty;

    [RelayCommand]
    private void ResetDefaultCidrs()
    {
        this.TrustedProxiesText = DefaultTrustedProxyCidrs;
        _notify("Trusted Proxies", "Loaded default loopback + RFC1918 private CIDRs.", false);
    }

    [RelayCommand]
    private void ApplyPresetMaxThroughput()
    {
        if (!this.EnsureConfigLoadedForPreset())
        {
            return;
        }

        IniConfigDocument.ApplyMaxThroughputPreset(this.Sections);
        this.SyncRawFromVisualSections();
        this.RecalculateTotalModified();
        this.RefreshVisibleEntries();
        _notify("Preset Applied", "Max Throughput benchmark settings staged locally. Click Apply to push to server.", false);
    }

    [RelayCommand]
    private void ApplyPresetProductionGuard()
    {
        if (!this.EnsureConfigLoadedForPreset())
        {
            return;
        }

        IniConfigDocument.ApplyProductionGuardPreset(this.Sections);
        this.SyncRawFromVisualSections();
        this.RecalculateTotalModified();
        this.RefreshVisibleEntries();
        _notify("Preset Applied", "Production DDoS Guard limits staged locally. Click Apply to push to server.", false);
    }

    [RelayCommand]
    private void ApplyPresetProxyReady()
    {
        if (!this.EnsureConfigLoadedForPreset())
        {
            return;
        }

        IniConfigDocument.ApplyProxyReadyPreset(this.Sections);
        if (string.IsNullOrWhiteSpace(this.TrustedProxiesText))
        {
            this.TrustedProxiesText = DefaultTrustedProxyCidrs;
        }

        this.SyncRawFromVisualSections();
        this.RecalculateTotalModified();
        this.RefreshVisibleEntries();
        _notify("Preset Applied", "Proxy Protocol v2 + Forwarded Headers staged locally. Click Apply & Rebuild Runtime.", false);
    }

    [RelayCommand]
    private void ApplyPresetDirectTcp()
    {
        if (!this.EnsureConfigLoadedForPreset())
        {
            return;
        }

        IniConfigDocument.ApplyDirectTcpPreset(this.Sections);
        this.SyncRawFromVisualSections();
        this.RecalculateTotalModified();
        this.RefreshVisibleEntries();
        _notify("Preset Applied", "Direct TCP (Proxy v2 Off) staged locally. Click Apply & Rebuild Runtime.", false);
    }

    [RelayCommand]
    private void DiscardLocalChanges()
    {
        if (!this.HasServerConfigLoaded)
        {
            return;
        }

        this.LoadSnapshotIntoEditor(
            _baselineIniText,
            _baselineTrustedText,
            _baselineBlacklistText,
            _activeConfigHash,
            this.HasBackupOnServer);
        _notify("Discarded Edits", "Reverted local editor changes to match active server config.", false);
    }

    [RelayCommand]
    private async Task RefreshStatusAsync()
    {
        await this.ExecuteControlAsync(ServerControlAction.Status, reconnectAfter: false);
        await this.FetchConfigCoreAsync();
    }

    [RelayCommand(CanExecute = nameof(CanApplyConfig))]
    private Task ApplyHotReloadAsync()
        => this.ExecuteConfigMutationAsync(ServerConfigOperation.ApplyHotReload, reconnectAfter: false);

    [RelayCommand(CanExecute = nameof(CanApplyConfig))]
    private Task ApplyAndRebuildAsync()
        => this.ExecuteConfigMutationAsync(ServerConfigOperation.ApplyAndReloadRuntime, reconnectAfter: true);

    [RelayCommand(CanExecute = nameof(CanRollbackBackup))]
    private Task RollbackBackupAsync()
        => this.ExecuteConfigMutationAsync(ServerConfigOperation.RollbackBackup, reconnectAfter: true);

    [RelayCommand(CanExecute = nameof(CanExecuteDangerousAction))]
    private Task ResetLabDefaultsAsync()
        => this.ExecuteConfigMutationAsync(ServerConfigOperation.ResetLabDefaults, reconnectAfter: true);

    [RelayCommand(CanExecute = nameof(CanExecuteDangerousAction))]
    private Task ReloadRuntimeAsync() => this.ExecuteControlAsync(ServerControlAction.ReloadRuntime, reconnectAfter: true);

    [RelayCommand(CanExecute = nameof(CanExecuteDangerousAction))]
    private Task RestartProcessAsync() => this.ExecuteControlAsync(ServerControlAction.RestartProcess, reconnectAfter: true);

    [RelayCommand(CanExecute = nameof(CanExecuteDangerousAction))]
    private Task ShutdownServerAsync() => this.ExecuteControlAsync(ServerControlAction.Shutdown, reconnectAfter: false);

    [RelayCommand]
    private async Task ImportIniFileAsync()
    {
        IStorageProvider? storage = GetStorageProvider();
        if (storage is null)
        {
            return;
        }

        IReadOnlyList<IStorageFile> files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import server.ini",
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("INI Configuration") { Patterns = ["*.ini", "*.txt"] }
            ]
        });

        if (files.Count == 0)
        {
            return;
        }

        await using Stream stream = await files[0].OpenReadAsync();
        using StreamReader reader = new(stream, Encoding.UTF8);
        string content = await reader.ReadToEndAsync();
        if (string.IsNullOrWhiteSpace(content))
        {
            return;
        }

        if (!this.HasServerConfigLoaded)
        {
            _baselineIniText = content;
            this.HasServerConfigLoaded = true;
        }

        _suppressRawSync = true;
        this.RawServerIniText = content;
        _suppressRawSync = false;
        this.RebuildSectionsFromRaw(content);
        _notify("Imported INI", $"Loaded {files[0].Name} into editor. Click Apply to push to server.", false);
    }

    [RelayCommand(CanExecute = nameof(CanApplyConfig))]
    private async Task ExportIniFileAsync()
    {
        IStorageProvider? storage = GetStorageProvider();
        if (storage is null)
        {
            return;
        }

        IStorageFile? file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export server.ini",
            SuggestedFileName = "server.ini",
            DefaultExtension = "ini"
        });

        if (file is null)
        {
            return;
        }

        await using Stream stream = await file.OpenWriteAsync();
        stream.SetLength(0);
        await using StreamWriter writer = new(stream, Encoding.UTF8);
        await writer.WriteAsync(this.RawServerIniText);
        _notify("Exported INI", $"Saved {file.Name}.", false);
    }

    private bool CanExecuteDangerousAction() => this.ConfirmDangerousActions;

    private bool CanApplyConfig() => this.HasServerConfigLoaded;

    private bool CanRollbackBackup() => this.ConfirmDangerousActions && this.HasBackupOnServer;

    private bool EnsureConfigLoadedForPreset()
    {
        if (this.HasServerConfigLoaded && this.Sections.Count > 0)
        {
            return true;
        }

        _notify("Sync Required", "Click 'Sync Server' first to load live server.ini before applying a preset.", true);
        return false;
    }

    private async Task FetchConfigCoreAsync()
    {
        HarnessEndpointOptions controlEndpoint = this.BuildEncryptedControlEndpoint();
        try
        {
            await using HarnessClientSession session = new(controlEndpoint);
            using WireHelloReply _ = await session.ConnectAsync();

            ServerConfigSnapshot snap = await session.ManageServerConfigAsync(
                ServerConfigOperation.Get,
                this.AdminKey);

            if (snap.Status != HarnessStatus.Ok)
            {
                this.LastResponseMessage = snap.Message;
                _log($"ServerConfig(Get) -> {snap.Status}: {snap.Message}");
                _notify("Config Sync Failed", snap.Message, true);
                return;
            }

            this.LoadSnapshotIntoEditor(
                snap.ServerIniText,
                snap.TrustedProxiesText,
                snap.BlacklistText,
                snap.ConfigHashHex,
                snap.HasBackup);
            _serverTcpProxyProtocolEnabled = snap.TcpProxyProtocolEnabled;
            this.TcpProxyStatusText = snap.TcpProxyProtocolEnabled ? "ON (v2)" : "OFF";
            this.PortsText = $"TCP:{snap.TcpPort} / WS:{snap.WebSocketPort}";
            this.ReloadGenerationText = $"Gen #{snap.ReloadGeneration}";
            _log($"Synced server.ini ({this.Sections.Count} sections, hash={snap.ConfigHashHex}).");
        }
        catch (Exception ex)
        {
            _log($"ServerConfig(Get) failed: {ex.Message}");
        }
    }

    private async Task ExecuteConfigMutationAsync(ServerConfigOperation operation, bool reconnectAfter)
    {
        HarnessEndpointOptions controlEndpoint = this.BuildEncryptedControlEndpoint();
        string iniToSend = operation is ServerConfigOperation.ApplyHotReload or ServerConfigOperation.ApplyAndReloadRuntime
            ? this.RawServerIniText
            : string.Empty;
        string trustedToSend = operation is ServerConfigOperation.ApplyHotReload or ServerConfigOperation.ApplyAndReloadRuntime
            ? this.TrustedProxiesText
            : string.Empty;
        string blacklistToSend = operation is ServerConfigOperation.ApplyHotReload or ServerConfigOperation.ApplyAndReloadRuntime
            ? this.BlacklistText
            : string.Empty;

        try
        {
            await using HarnessClientSession session = new(controlEndpoint);
            using WireHelloReply _ = await session.ConnectAsync();

            ServerConfigSnapshot snap = await session.ManageServerConfigAsync(
                operation,
                this.AdminKey,
                iniToSend,
                trustedToSend,
                blacklistToSend,
                this.AllowPortChange,
                _activeConfigHash);

            this.LastResponseMessage = snap.Message;
            _log($"ServerConfig({operation}) -> {snap.Status}: {snap.Message}");

            if (snap.Status != HarnessStatus.Ok)
            {
                _notify("Configuration Rejected", snap.Message, true);
                return;
            }

            this.LoadSnapshotIntoEditor(
                snap.ServerIniText,
                snap.TrustedProxiesText,
                snap.BlacklistText,
                snap.ConfigHashHex,
                snap.HasBackup);
            _serverTcpProxyProtocolEnabled = snap.TcpProxyProtocolEnabled;
            this.TcpProxyStatusText = snap.TcpProxyProtocolEnabled ? "ON (v2)" : "OFF";
            this.PortsText = $"TCP:{snap.TcpPort} / WS:{snap.WebSocketPort}";

            bool portsChanged = snap.TcpPort != controlEndpoint.TcpPort || snap.WebSocketPort != controlEndpoint.WebSocketPort;
            if (portsChanged)
            {
                _portSyncedCallback(snap.TcpPort, snap.WebSocketPort);
                controlEndpoint = this.BuildEncryptedControlEndpoint();
            }

            if (reconnectAfter)
            {
                HarnessEndpointOptions pollEndpoint = this.BuildEncryptedControlEndpoint(snap.TcpProxyProtocolEnabled);
                await this.PollUntilAliveAsync(pollEndpoint);
                await this.ExecuteControlAsync(ServerControlAction.Status, reconnectAfter: false, tcpProxyOverride: snap.TcpProxyProtocolEnabled);
                _notify("Runtime Rebuilt", snap.Message, false);
            }
            else
            {
                _notify("Hot Reloaded", snap.Message, false);
            }
        }
        catch (Exception ex)
        {
            this.LastResponseMessage = ex.Message;
            _log($"ServerConfig({operation}) failed: {ex.Message}");
            _notify("Config Apply Error", ex.Message, true);
        }
    }

    private async Task ExecuteControlAsync(ServerControlAction action, bool reconnectAfter, bool? tcpProxyOverride = null)
    {
        HarnessEndpointOptions controlEndpoint = this.BuildEncryptedControlEndpoint(tcpProxyOverride);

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
                this.TcpProxyStatusText = status.TcpProxyProtocolEnabled ? "ON (v2)" : "OFF";
                this.PortsText = $"TCP:{status.TcpPort} / WS:{status.WebSocketPort}";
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

    private HarnessEndpointOptions BuildEncryptedControlEndpoint(bool? tcpProxyOverride = null)
    {
        HarnessEndpointOptions baseEndpoint = _endpointProvider();
        return new HarnessEndpointOptions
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
            TimeoutMs = baseEndpoint.TimeoutMs,
            TcpProxyProtocol = tcpProxyOverride ?? (_serverTcpProxyProtocolEnabled || baseEndpoint.TcpProxyProtocol)
        };
    }

    private void LoadSnapshotIntoEditor(
        string iniText,
        string trustedProxiesText,
        string blacklistText,
        string configHashHex,
        bool hasBackup)
    {
        _baselineIniText = iniText;
        _baselineTrustedText = trustedProxiesText;
        _baselineBlacklistText = blacklistText;
        _activeConfigHash = configHashHex;

        this.HasServerConfigLoaded = true;
        this.HasBackupOnServer = hasBackup;
        this.ConfigHashDisplay = string.IsNullOrWhiteSpace(configHashHex) ? "synced" : $"#{configHashHex}";

        _suppressRawSync = true;
        this.RawServerIniText = iniText;
        this.TrustedProxiesText = trustedProxiesText;
        this.BlacklistText = blacklistText;
        _suppressRawSync = false;

        this.RebuildSectionsFromRaw(iniText);
    }

    private void RebuildSectionsFromRaw(string iniText)
    {
        string previousSelectedName = this.SelectedSection?.Name ?? string.Empty;
        IReadOnlyList<IniSectionItem> parsed = IniConfigDocument.Parse(
            iniText,
            _baselineIniText,
            this.OnVisualEntryMutated);

        this.Sections.Clear();
        IniSectionItem? toSelect = null;
        for (int i = 0; i < parsed.Count; i++)
        {
            this.Sections.Add(parsed[i]);
            if (string.Equals(parsed[i].Name, previousSelectedName, StringComparison.OrdinalIgnoreCase))
            {
                toSelect = parsed[i];
            }
        }

        this.SectionCountText = $"{this.Sections.Count} sections";
        this.SelectedSection = toSelect ?? (this.Sections.Count > 0 ? this.Sections[0] : null);
        this.RecalculateTotalModified();
        this.RefreshVisibleEntries();
    }

    private void OnVisualEntryMutated()
    {
        this.SyncRawFromVisualSections();
        this.RecalculateTotalModified();
        if (this.ShowModifiedOnly)
        {
            this.RefreshVisibleEntries();
        }
    }

    private void SyncRawFromVisualSections()
    {
        _suppressRawSync = true;
        this.RawServerIniText = IniConfigDocument.SerializeWithUpdates(
            string.IsNullOrWhiteSpace(this.RawServerIniText) ? _baselineIniText : this.RawServerIniText,
            this.Sections);
        _suppressRawSync = false;
    }

    private void RecalculateTotalModified()
    {
        int total = 0;
        for (int i = 0; i < this.Sections.Count; i++)
        {
            this.Sections[i].RecalculateModifiedCount();
            total += this.Sections[i].ModifiedCount;
        }

        this.ModifiedCount = total;
    }

    private void NotifyModificationIndicators()
    {
        this.OnPropertyChanged(nameof(this.HasModifiedEntries));
        this.OnPropertyChanged(nameof(this.ModifiedSummaryText));
    }

    private bool AreAccessListsModified()
        => !string.Equals(this.TrustedProxiesText.Trim(), _baselineTrustedText.Trim(), StringComparison.Ordinal)
            || !string.Equals(this.BlacklistText.Trim(), _baselineBlacklistText.Trim(), StringComparison.Ordinal);

    private void RefreshVisibleEntries()
    {
        this.VisibleEntries.Clear();
        string query = this.SearchQuery.Trim();
        bool hasQuery = query.Length > 0;

        if (hasQuery)
        {
            for (int s = 0; s < this.Sections.Count; s++)
            {
                IReadOnlyList<IniEntryItem> entries = this.Sections[s].Entries;
                for (int e = 0; e < entries.Count; e++)
                {
                    IniEntryItem entry = entries[e];
                    if (this.ShowModifiedOnly && !entry.IsModified)
                    {
                        continue;
                    }

                    if (entry.Key.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || entry.SectionName.Contains(query, StringComparison.OrdinalIgnoreCase)
                        || entry.Description.Contains(query, StringComparison.OrdinalIgnoreCase))
                    {
                        this.VisibleEntries.Add(entry);
                    }
                }
            }

            return;
        }

        if (this.SelectedSection is null)
        {
            return;
        }

        IReadOnlyList<IniEntryItem> selectedEntries = this.SelectedSection.Entries;
        for (int i = 0; i < selectedEntries.Count; i++)
        {
            IniEntryItem entry = selectedEntries[i];
            if (this.ShowModifiedOnly && !entry.IsModified)
            {
                continue;
            }

            this.VisibleEntries.Add(entry);
        }
    }

    private static IStorageProvider? GetStorageProvider()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            return desktop.MainWindow?.StorageProvider;
        }

        return null;
    }
}
