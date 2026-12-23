// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Nalix.Codec.Options;
using Nalix.Environment.Configuration;
using Nalix.Environment.IO;
using Nalix.Environment.Options;
using Nalix.Framework.Options;
using Nalix.Harness.Contracts.Wire;
using Nalix.Hosting.Options;
using Nalix.Network.Options;
using Nalix.Runtime.Options;

namespace Nalix.Harness.Host.Configuration;

internal readonly record struct ServerConfigState(
    HarnessStatus Status,
    string Message,
    ushort TcpPort,
    ushort WebSocketPort,
    bool TcpProxyProtocolEnabled,
    bool HasBackup,
    string ConfigHashHex,
    string ServerIniText,
    string TrustedProxiesText,
    string BlacklistText);

/// <summary>
/// Manages <c>server.ini</c>, trusted proxies, and IP blacklists as the single source of truth
/// for <c>Nalix.Harness.Host</c>, with staging pre-validation and <c>.bak</c> rollback.
/// </summary>
internal sealed class ServerConfigStore
{
    private const string SeedMarkerFileName = "harness.seeded";
    private const string ServerIniFileName = "server.ini";
    private const string ServerIniBackupFileName = "server.ini.bak";
    private const string ServerIniStagingFileName = "server.staging.ini";

    private readonly HostOptions _bootstrapOptions;
    private readonly Lock _gate = new();

    public ServerConfigStore(HostOptions bootstrapOptions)
        => _bootstrapOptions = bootstrapOptions ?? throw new ArgumentNullException(nameof(bootstrapOptions));

    public ushort CurrentTcpPort => ConfigurationManager.Instance.Get<NetworkSocketOptions>().Port;

    public ushort CurrentWebSocketPort => ConfigurationManager.Instance.Get<NetworkWebSocketOptions>().Port;

    public string CurrentWebSocketPath
    {
        get
        {
            string path = ConfigurationManager.Instance.Get<NetworkWebSocketOptions>().Path;
            return string.IsNullOrWhiteSpace(path) ? HostOptions.DefaultWebSocketPath : path;
        }
    }

    public bool IsTcpProxyProtocolEnabled => ConfigurationManager.Instance.Get<ProxyProtocolOptions>().Enabled;

    private static string ConfigDirectory => Directories.ConfigurationDirectory;

    private static string ServerIniPath => Path.Combine(ConfigDirectory, ServerIniFileName);

    private static string ServerIniBackupPath => Path.Combine(ConfigDirectory, ServerIniBackupFileName);

    private static string ServerIniStagingPath => Path.Combine(ConfigDirectory, ServerIniStagingFileName);

    private static string SeedMarkerPath => Path.Combine(ConfigDirectory, SeedMarkerFileName);

    public void EnsureInitialized()
    {
        lock (_gate)
        {
            _ = Directory.CreateDirectory(ConfigDirectory);
            ConfigurationManager.Instance.SetConfigFilePath(ServerIniPath, autoReload: false);

            if (!File.Exists(SeedMarkerPath))
            {
                this.SeedLabDefaultsLocked();
                File.WriteAllText(SeedMarkerPath, DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture), Encoding.UTF8);
                return;
            }

            this.EnsureListFilesExistLocked();
            ConfigurationManager.Instance.ReloadAll();
        }
    }

    public ServerConfigState ReadSnapshot(string message = "Configuration loaded.")
    {
        lock (_gate)
        {
            return this.ReadSnapshotLocked(HarnessStatus.Ok, message);
        }
    }

    [SuppressMessage("Design", "CA1031", Justification = "Configuration apply rolls back on any unexpected write/reload failure.")]
    public ServerConfigState Apply(
        string serverIniText,
        string trustedProxiesText,
        string blacklistText,
        bool allowPortChange,
        string expectedHashHex,
        bool hotReloadOnly)
    {
        lock (_gate)
        {
            ServerConfigState current = this.ReadSnapshotLocked(HarnessStatus.Ok, string.Empty);
            if (!string.IsNullOrWhiteSpace(expectedHashHex)
                && !string.Equals(expectedHashHex.Trim(), current.ConfigHashHex, StringComparison.OrdinalIgnoreCase))
            {
                return current with
                {
                    Status = HarnessStatus.InvalidArgument,
                    Message = $"Configuration hash mismatch (expected {expectedHashHex}, active {current.ConfigHashHex}). Sync Server and retry."
                };
            }

            if (!this.TryValidateCandidateLocked(
                serverIniText,
                trustedProxiesText,
                blacklistText,
                allowPortChange,
                current.TcpPort,
                current.WebSocketPort,
                out string? validationError))
            {
                return current with
                {
                    Status = HarnessStatus.InvalidArgument,
                    Message = validationError
                };
            }

            this.CreateBackupLocked();

            try
            {
                WriteTextWithRetry(ServerIniPath, NormalizeIniText(serverIniText));
                WriteTextWithRetry(this.GetTrustedProxiesPathLocked(), NormalizeListText(trustedProxiesText));
                WriteTextWithRetry(this.GetBlacklistPathLocked(), NormalizeListText(blacklistText));
                ConfigurationManager.Instance.ReloadAll();
            }
            catch (Exception ex)
            {
                this.RestoreBackupFilesLocked();
                try
                {
                    ConfigurationManager.Instance.ReloadAll();
                }
                catch
                {
                }

                ServerConfigState rolledBack = this.ReadSnapshotLocked(HarnessStatus.InvalidArgument, $"Apply failed and rolled back: {ex.Message}");
                return rolledBack;
            }

            string okMessage = hotReloadOnly
                ? "Configuration validated and hot-reloaded in-place."
                : "Configuration validated and saved; rebuilding runtime.";
            return this.ReadSnapshotLocked(HarnessStatus.Ok, okMessage);
        }
    }

    public ServerConfigState ResetLabDefaults()
    {
        lock (_gate)
        {
            this.CreateBackupLocked();
            this.SeedLabDefaultsLocked();
            File.WriteAllText(SeedMarkerPath, DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture), Encoding.UTF8);
            return this.ReadSnapshotLocked(HarnessStatus.Ok, "Restored lab benchmark defaults; rebuilding runtime.");
        }
    }

    public ServerConfigState RollbackBackup()
    {
        lock (_gate)
        {
            if (!File.Exists(ServerIniBackupPath))
            {
                return this.ReadSnapshotLocked(HarnessStatus.NotFound, "No .bak configuration snapshot exists on disk.");
            }

            string backupIni = File.ReadAllText(ServerIniBackupPath, Encoding.UTF8);
            string trustedBackupPath = this.GetTrustedProxiesBackupPathLocked();
            string blacklistBackupPath = this.GetBlacklistBackupPathLocked();
            string backupTrusted = File.Exists(trustedBackupPath) ? File.ReadAllText(trustedBackupPath, Encoding.UTF8) : this.ReadOptionalFileLocked(this.GetTrustedProxiesPathLocked());
            string backupBlacklist = File.Exists(blacklistBackupPath) ? File.ReadAllText(blacklistBackupPath, Encoding.UTF8) : this.ReadOptionalFileLocked(this.GetBlacklistPathLocked());

            if (!this.TryValidateCandidateLocked(
                backupIni,
                backupTrusted,
                backupBlacklist,
                allowPortChange: true,
                currentTcpPort: this.CurrentTcpPort,
                currentWsPort: this.CurrentWebSocketPort,
                out string? validationError))
            {
                return this.ReadSnapshotLocked(HarnessStatus.InvalidArgument, $"Backup validation failed: {validationError}");
            }

            this.RestoreBackupFilesLocked();
            ConfigurationManager.Instance.ReloadAll();
            return this.ReadSnapshotLocked(HarnessStatus.Ok, "Rolled back to .bak snapshot; rebuilding runtime.");
        }
    }

    public void SetTcpProxyProtocol(bool enabled)
    {
        lock (_gate)
        {
            ConfigurationManager.Instance.UpdateValue<ProxyProtocolOptions>(nameof(ProxyProtocolOptions.Enabled), enabled);
            ConfigurationManager.Instance.UpdateValue<ProxyProtocolOptions>(nameof(ProxyProtocolOptions.RequireTrustedProxy), enabled);
            ConfigurationManager.Instance.Flush();
            ConfigurationManager.Instance.ReloadAll();
        }
    }

    private void SeedLabDefaultsLocked()
    {
        _bootstrapOptions.WriteTrustedProxiesFile(ConfigDirectory);
        string blacklistPath = Path.Combine(ConfigDirectory, ConfigurationManager.Instance.Get<ConnectionBlacklistStoreOptions>().StoreFileName);
        if (!File.Exists(blacklistPath))
        {
            WriteTextWithRetry(blacklistPath, "# One IP or CIDR per line\n");
        }

        bool hasTrustedProxies = _bootstrapOptions.TrustedProxyEntries.Count > 0;
        bool tcpProxy = _bootstrapOptions.TcpProxyProtocolEnabled && hasTrustedProxies;

        ConfigurationManager cm = ConfigurationManager.Instance;
        cm.UpdateValue<NetworkSocketOptions>(nameof(NetworkSocketOptions.Port), _bootstrapOptions.TcpPort);

        cm.UpdateValue<NetworkWebSocketOptions>(nameof(NetworkWebSocketOptions.Port), _bootstrapOptions.WebSocketPort);
        cm.UpdateValue<NetworkWebSocketOptions>(nameof(NetworkWebSocketOptions.Path), _bootstrapOptions.WebSocketPath);
        cm.UpdateValue<NetworkWebSocketOptions>(nameof(NetworkWebSocketOptions.AllowMissingOrigin), true);

        cm.UpdateValue<ConnectionGuardOptions>(nameof(ConnectionGuardOptions.MaxConnections), Math.Max(1, _bootstrapOptions.MaxConnections));
        cm.UpdateValue<ConnectionGuardOptions>(nameof(ConnectionGuardOptions.MaxPacketPerSecond), 1_000_000);

        int maxPerIp = Math.Clamp(_bootstrapOptions.MaxConnectionsPerIp, 1, 10_000);
        int windowCap = Math.Clamp(Math.Max(_bootstrapOptions.MaxConnectionsPerIp, 100_000), 1, 10_000_000);
        int subnetCap = Math.Clamp(_bootstrapOptions.MaxConnectionsPerIp, 1, 100_000);
        cm.UpdateValue<ConnectionQuotaOptions>(nameof(ConnectionQuotaOptions.MaxConnectionsPerIpAddress), maxPerIp);
        cm.UpdateValue<ConnectionQuotaOptions>(nameof(ConnectionQuotaOptions.MaxConnectionsPerWindow), windowCap);
        cm.UpdateValue<ConnectionQuotaOptions>(nameof(ConnectionQuotaOptions.MaxConnectionsPerSubnet), subnetCap);
        cm.UpdateValue<ConnectionQuotaOptions>(nameof(ConnectionQuotaOptions.MaxSubnetConnectionsPerWindow), windowCap);
        cm.UpdateValue<ConnectionQuotaOptions>(nameof(ConnectionQuotaOptions.MinConnectionIntervalMs), 0);
        cm.UpdateValue<ConnectionQuotaOptions>(nameof(ConnectionQuotaOptions.BurstThreshold), 100);

        cm.UpdateValue<TrustedProxyOptions>(nameof(TrustedProxyOptions.StoreFileName), HostOptions.TrustedProxiesFileName);
        cm.UpdateValue<TrustedProxyOptions>(nameof(TrustedProxyOptions.MaxConnectionsPerTrustedProxy), Math.Clamp(_bootstrapOptions.MaxConnections, 1, 100_000));
        cm.UpdateValue<TrustedProxyOptions>(nameof(TrustedProxyOptions.MaxAttemptsPerTrustedProxyWindow), 1_000_000);

        cm.UpdateValue<ForwardedHeadersOptions>(nameof(ForwardedHeadersOptions.Enabled), hasTrustedProxies);
        cm.UpdateValue<ForwardedHeadersOptions>(nameof(ForwardedHeadersOptions.RequireTrustedProxy), true);
        cm.UpdateValue<ForwardedHeadersOptions>(nameof(ForwardedHeadersOptions.ClientIpHeader), ForwardedClientIpHeader.XForwardedFor);

        cm.UpdateValue<ProxyProtocolOptions>(nameof(ProxyProtocolOptions.Enabled), tcpProxy);
        cm.UpdateValue<ProxyProtocolOptions>(nameof(ProxyProtocolOptions.RequireTrustedProxy), tcpProxy);

        cm.UpdateValue<TimingWheelOptions>(nameof(TimingWheelOptions.HandshakeTimeoutMs), 0);

        cm.UpdateValue<TokenBucketOptions>(nameof(TokenBucketOptions.Partition), RateLimitPartition.Connection);
        cm.UpdateValue<TokenBucketOptions>(nameof(TokenBucketOptions.CapacityTokens), 1_000_000);
        cm.UpdateValue<TokenBucketOptions>(nameof(TokenBucketOptions.RefillTokensPerSecond), 10_000_000.0);
        cm.UpdateValue<TokenBucketOptions>(nameof(TokenBucketOptions.HardLockoutSeconds), 0);
        cm.UpdateValue<TokenBucketOptions>(nameof(TokenBucketOptions.AdaptiveThrottlingEnabled), false);

        cm.Flush();
        cm.ReloadAll();
    }

    private void EnsureListFilesExistLocked()
    {
        string trustedPath = this.GetTrustedProxiesPathLocked();
        if (!File.Exists(trustedPath))
        {
            _bootstrapOptions.WriteTrustedProxiesFile(ConfigDirectory);
            if (!string.Equals(trustedPath, Path.Combine(ConfigDirectory, HostOptions.TrustedProxiesFileName), StringComparison.OrdinalIgnoreCase))
            {
                WriteTextWithRetry(trustedPath, string.Join('\n', _bootstrapOptions.TrustedProxyEntries) + "\n");
            }
        }

        string blacklistPath = this.GetBlacklistPathLocked();
        if (!File.Exists(blacklistPath))
        {
            WriteTextWithRetry(blacklistPath, "# One IP or CIDR per line\n");
        }
    }

    [SuppressMessage("Design", "CA1031", Justification = "Staging validation converts any INI binding or validation exception into a user-facing rejection message.")]
    private bool TryValidateCandidateLocked(
        string serverIniText,
        string trustedProxiesText,
        string blacklistText,
        bool allowPortChange,
        ushort currentTcpPort,
        ushort currentWsPort,
        out string errorMessage)
    {
        if (!TryValidateCidrList(trustedProxiesText, "Trusted Proxies", out int trustedEntryCount, out errorMessage))
        {
            return false;
        }

        if (!TryValidateCidrList(blacklistText, "IP Blacklist", out _, out errorMessage))
        {
            return false;
        }

        string stagingPath = ServerIniStagingPath;
        try
        {
            WriteTextWithRetry(stagingPath, NormalizeIniText(serverIniText));

            using ConfigurationManager validator = new();
            validator.SetConfigFilePath(stagingPath, autoReload: false);

            _ = validator.Get<BufferOptions>();
            _ = validator.Get<CompressionOptions>();
            _ = validator.Get<FragmentOptions>();
            _ = validator.Get<ObjectPoolOptions>();
            _ = validator.Get<SecurityOptions>();
            _ = validator.Get<SnowflakeOptions>();
            _ = validator.Get<TaskManagerOptions>();

            _ = validator.Get<SequenceOptions>();
            _ = validator.Get<TimingWheelOptions>();
            _ = validator.Get<DatagramOptions>();
            _ = validator.Get<DatagramEngineOptions>();
            NetworkSocketOptions socketOpts = validator.Get<NetworkSocketOptions>();
            _ = validator.Get<ConnectionHubOptions>();
            _ = validator.Get<ConnectionQuotaOptions>();
            _ = validator.Get<ConnectionGuardOptions>();
            _ = validator.Get<ConnectionBanStoreOptions>();
            _ = validator.Get<ConnectionBlacklistStoreOptions>();
            _ = validator.Get<TrustedProxyOptions>();
            _ = validator.Get<NetworkCallbackOptions>();
            _ = validator.Get<ForwardedHeadersOptions>();
            NetworkWebSocketOptions wsOpts = validator.Get<NetworkWebSocketOptions>();
            ProxyProtocolOptions proxyOpts = validator.Get<ProxyProtocolOptions>();

            _ = validator.Get<DispatchOptions>();
            _ = validator.Get<PacketDrainOptions>();
            _ = validator.Get<TokenBucketOptions>();
            _ = validator.Get<SessionStoreOptions>();
            _ = validator.Get<DirectiveGuardOptions>();
            _ = validator.Get<HostingOptions>();

            if (proxyOpts.Enabled && trustedEntryCount == 0)
            {
                errorMessage = "ProxyProtocol.Enabled requires at least one IP/CIDR entry in Trusted Proxies; otherwise all TCP connections will be dropped.";
                return false;
            }

            if (!allowPortChange && (socketOpts.Port != currentTcpPort || wsOpts.Port != currentWsPort))
            {
                errorMessage = $"Listening port changes ({currentTcpPort}->{socketOpts.Port}, {currentWsPort}->{wsOpts.Port}) are locked. Enable 'Allow Port Change' to modify ports.";
                return false;
            }

            errorMessage = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"INI validation error: {ex.Message}";
            return false;
        }
        finally
        {
            try
            {
                if (File.Exists(stagingPath))
                {
                    File.Delete(stagingPath);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    private ServerConfigState ReadSnapshotLocked(HarnessStatus status, string message)
    {
        this.EnsureListFilesExistLocked();

        string iniText = this.ReadOptionalFileLocked(ServerIniPath);
        string trustedText = this.ReadOptionalFileLocked(this.GetTrustedProxiesPathLocked());
        string blacklistText = this.ReadOptionalFileLocked(this.GetBlacklistPathLocked());
        string hashHex = ComputeSnapshotHash(iniText, trustedText, blacklistText);

        return new ServerConfigState(
            Status: status,
            Message: message,
            TcpPort: this.CurrentTcpPort,
            WebSocketPort: this.CurrentWebSocketPort,
            TcpProxyProtocolEnabled: this.IsTcpProxyProtocolEnabled,
            HasBackup: File.Exists(ServerIniBackupPath),
            ConfigHashHex: hashHex,
            ServerIniText: iniText,
            TrustedProxiesText: trustedText,
            BlacklistText: blacklistText);
    }

    private void CreateBackupLocked()
    {
        if (File.Exists(ServerIniPath))
        {
            File.Copy(ServerIniPath, ServerIniBackupPath, overwrite: true);
        }

        string trustedPath = this.GetTrustedProxiesPathLocked();
        if (File.Exists(trustedPath))
        {
            File.Copy(trustedPath, this.GetTrustedProxiesBackupPathLocked(), overwrite: true);
        }

        string blacklistPath = this.GetBlacklistPathLocked();
        if (File.Exists(blacklistPath))
        {
            File.Copy(blacklistPath, this.GetBlacklistBackupPathLocked(), overwrite: true);
        }
    }

    private void RestoreBackupFilesLocked()
    {
        if (File.Exists(ServerIniBackupPath))
        {
            File.Copy(ServerIniBackupPath, ServerIniPath, overwrite: true);
        }

        string trustedBackupPath = this.GetTrustedProxiesBackupPathLocked();
        if (File.Exists(trustedBackupPath))
        {
            File.Copy(trustedBackupPath, this.GetTrustedProxiesPathLocked(), overwrite: true);
        }

        string blacklistBackupPath = this.GetBlacklistBackupPathLocked();
        if (File.Exists(blacklistBackupPath))
        {
            File.Copy(blacklistBackupPath, this.GetBlacklistPathLocked(), overwrite: true);
        }
    }

    private string GetTrustedProxiesPathLocked()
    {
        string fileName = ConfigurationManager.Instance.Get<TrustedProxyOptions>().StoreFileName;
        if (string.IsNullOrWhiteSpace(fileName))
        {
            fileName = HostOptions.TrustedProxiesFileName;
        }

        return Path.Combine(ConfigDirectory, Path.GetFileName(fileName));
    }

    private string GetBlacklistPathLocked()
    {
        string fileName = ConfigurationManager.Instance.Get<ConnectionBlacklistStoreOptions>().StoreFileName;
        if (string.IsNullOrWhiteSpace(fileName))
        {
            fileName = "blacklist.txt";
        }

        return Path.Combine(ConfigDirectory, Path.GetFileName(fileName));
    }

    private string GetTrustedProxiesBackupPathLocked() => this.GetTrustedProxiesPathLocked() + ".bak";

    private string GetBlacklistBackupPathLocked() => this.GetBlacklistPathLocked() + ".bak";

    private string ReadOptionalFileLocked(string path)
        => File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : string.Empty;

    private static bool TryValidateCidrList(string text, string listName, out int entryCount, out string errorMessage)
    {
        entryCount = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            errorMessage = string.Empty;
            return true;
        }

        string[] lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';'))
            {
                continue;
            }

            if (!IPNetwork.TryParse(line, out _) && !IPAddress.TryParse(line, out _))
            {
                errorMessage = $"{listName} line {i + 1} is not a valid IP or CIDR: '{line}'.";
                return false;
            }

            entryCount++;
        }

        errorMessage = string.Empty;
        return true;
    }

    private static string NormalizeIniText(string text)
    {
        string normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        return normalized.EndsWith('\n') ? normalized : normalized + "\n";
    }

    private static string NormalizeListText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        string normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd() + "\n";
        return normalized;
    }

    private static string ComputeSnapshotHash(string iniText, string trustedText, string blacklistText)
    {
        byte[] payload = Encoding.UTF8.GetBytes($"{iniText}\n--TRUSTED--\n{trustedText}\n--BLACKLIST--\n{blacklistText}");
        Span<byte> digest = stackalloc byte[32];
        _ = SHA256.HashData(payload, digest);
        return Convert.ToHexStringLower(digest[..8]);
    }

    private static void WriteTextWithRetry(string path, string content)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(content);
        for (int attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                File.WriteAllBytes(path, bytes);
                return;
            }
            catch (IOException) when (attempt < 9)
            {
                Thread.Sleep(40);
            }
        }
    }
}
