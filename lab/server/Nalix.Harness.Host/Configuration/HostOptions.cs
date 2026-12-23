// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using Nalix.Observability;

namespace Nalix.Harness.Host.Configuration;

/// <summary>
/// Runtime configuration for <c>Nalix.Harness.Host</c>, parsed from environment variables without reflection.
/// </summary>
internal sealed class HostOptions
{
    public const string TcpPortVariable = "HARNESS_TCP_PORT";
    public const string WebSocketPortVariable = "HARNESS_WS_PORT";
    public const string WebSocketPathVariable = "HARNESS_WS_PATH";
    public const string MaxConnectionsVariable = "HARNESS_MAX_CONNECTIONS";
    public const string MaxConnectionsPerIpVariable = "HARNESS_MAX_CONNECTIONS_PER_IP";
    public const string AdminKeyVariable = "HARNESS_ADMIN_KEY";
    public const string CertificatePathVariable = "HARNESS_CERT_PATH";
    public const string ObservabilityHistoryVariable = "HARNESS_OBS_HISTORY_ENABLED";
    public const string ObservabilityKeyPathVariable = "HARNESS_OBS_KEY_PATH";
    public const string TrustedProxiesVariable = "HARNESS_TRUSTED_PROXIES";
    public const string TcpProxyProtocolVariable = "HARNESS_TCP_PROXY_PROTOCOL";
    public const string TrustedProxiesFileName = "harness_trusted_proxies.txt";
    public const string DefaultTrustedProxies = "127.0.0.0/8,::1/128,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16";

    public const ushort DefaultTcpPort = 57206;
    public const ushort DefaultWebSocketPort = 57207;
    public const string DefaultWebSocketPath = "/ws/";
    public const int DefaultMaxConnections = 10_000;
    public const int DefaultMaxConnectionsPerIp = 10_000;
    public const string DefaultAdminKey = "harness-admin";

    public ushort TcpPort { get; init; } = DefaultTcpPort;

    public ushort WebSocketPort { get; init; } = DefaultWebSocketPort;

    public string WebSocketPath { get; init; } = DefaultWebSocketPath;

    public int MaxConnections { get; init; } = DefaultMaxConnections;

    public int MaxConnectionsPerIp { get; init; } = DefaultMaxConnectionsPerIp;

    public string AdminKey { get; init; } = DefaultAdminKey;

    public bool IsDefaultAdminKey { get; init; } = true;

    public string? CertificatePath { get; init; }

    public bool ObservabilityHistoryEnabled { get; init; } = true;

    public string? ObservabilityKeyPath { get; init; }

    public IReadOnlyList<string> TrustedProxyEntries { get; init; } = [];

    public bool TcpProxyProtocolEnabled { get; init; }

    public static HostOptions Parse()
    {
        ushort tcpPort = ReadPort(TcpPortVariable, DefaultTcpPort);
        ushort wsPort = ReadPort(WebSocketPortVariable, DefaultWebSocketPort);
        string wsPath = NormalizePath(global::System.Environment.GetEnvironmentVariable(WebSocketPathVariable));
        int maxConnections = ReadPositiveInt(MaxConnectionsVariable, DefaultMaxConnections);
        int maxPerIp = ReadPositiveInt(MaxConnectionsPerIpVariable, DefaultMaxConnectionsPerIp);

        string? rawAdminKey = global::System.Environment.GetEnvironmentVariable(AdminKeyVariable);
        bool isDefaultAdminKey = string.IsNullOrWhiteSpace(rawAdminKey);
        string adminKey = isDefaultAdminKey ? DefaultAdminKey : rawAdminKey!.Trim();

        string? certPath = global::System.Environment.GetEnvironmentVariable(CertificatePathVariable);
        bool historyEnabled = ReadBool(ObservabilityHistoryVariable, defaultValue: true);
        string? obsKeyPath = global::System.Environment.GetEnvironmentVariable(ObservabilityKeyPathVariable);
        string? rawProxies = global::System.Environment.GetEnvironmentVariable(TrustedProxiesVariable);
        IReadOnlyList<string> trustedProxies = ParseTrustedProxies(rawProxies);
        bool tcpProxyEnabled = ReadBool(TcpProxyProtocolVariable, defaultValue: false);

        return new HostOptions
        {
            TcpPort = tcpPort,
            WebSocketPort = wsPort,
            WebSocketPath = wsPath,
            MaxConnections = maxConnections,
            MaxConnectionsPerIp = maxPerIp,
            AdminKey = adminKey,
            IsDefaultAdminKey = isDefaultAdminKey,
            CertificatePath = string.IsNullOrWhiteSpace(certPath) ? null : certPath.Trim(),
            ObservabilityHistoryEnabled = historyEnabled,
            ObservabilityKeyPath = string.IsNullOrWhiteSpace(obsKeyPath) ? null : obsKeyPath.Trim(),
            TrustedProxyEntries = trustedProxies,
            TcpProxyProtocolEnabled = tcpProxyEnabled
        };
    }

    public void WriteTrustedProxiesFile(string directory)
    {
        _ = Directory.CreateDirectory(directory);
        StringBuilder sb = new();
        for (int i = 0; i < this.TrustedProxyEntries.Count; i++)
        {
            _ = sb.Append(this.TrustedProxyEntries[i]).Append('\n');
        }

        string target = Path.Combine(directory, TrustedProxiesFileName);
        byte[] bytes = Encoding.UTF8.GetBytes(sb.ToString());
        if (File.Exists(target))
        {
            try
            {
                if (File.ReadAllBytes(target).AsSpan().SequenceEqual(bytes))
                {
                    return;
                }
            }
            catch (IOException)
            {
            }
        }

        for (int attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                File.WriteAllBytes(target, bytes);
                return;
            }
            catch (IOException) when (attempt < 9)
            {
                Thread.Sleep(50);
            }
        }
    }

    private static IReadOnlyList<string> ParseTrustedProxies(string? raw)
    {
        string effective = string.IsNullOrWhiteSpace(raw) ? DefaultTrustedProxies : raw.Trim();
        if (string.Equals(effective, "none", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        List<string> entries = [];
        foreach (string part in effective.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part.Length > 0)
            {
                entries.Add(part);
            }
        }

        return entries;
    }

    public ObservabilityOptions CreateObservabilityOptions() => new()
    {
        PrivateKeyPath = this.ObservabilityKeyPath,
        HistoryEnabled = this.ObservabilityHistoryEnabled
    };

    private static string NormalizePath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return DefaultWebSocketPath;
        }

        string trimmed = raw.Trim();
        if (!trimmed.StartsWith('/'))
        {
            trimmed = "/" + trimmed;
        }

        if (!trimmed.EndsWith('/'))
        {
            trimmed += "/";
        }

        return trimmed;
    }

    private static ushort ReadPort(string variableName, ushort fallback)
    {
        string? raw = global::System.Environment.GetEnvironmentVariable(variableName);
        if (!string.IsNullOrWhiteSpace(raw)
            && ushort.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out ushort parsed)
            && parsed > 0)
        {
            return parsed;
        }

        return fallback;
    }

    private static int ReadPositiveInt(string variableName, int fallback)
    {
        string? raw = global::System.Environment.GetEnvironmentVariable(variableName);
        if (!string.IsNullOrWhiteSpace(raw)
            && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            && parsed > 0)
        {
            return parsed;
        }

        return fallback;
    }

    private static bool ReadBool(string variableName, bool defaultValue)
    {
        string? raw = global::System.Environment.GetEnvironmentVariable(variableName);
        if (!string.IsNullOrWhiteSpace(raw) && bool.TryParse(raw, out bool parsed))
        {
            return parsed;
        }

        return defaultValue;
    }
}
