// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;
using Nalix.Harness.Socket.Connection;

namespace Nalix.Harness.Desktop.Persistence;

internal sealed partial class ServerProfileItem : ObservableObject
{
    [ObservableProperty]
    [property: JsonIgnore]
    private bool _isActive;

    public string Name { get; set; } = "Localhost";

    public string Host { get; set; } = "127.0.0.1";

    public ushort TcpPort { get; set; } = 57206;

    public ushort WebSocketPort { get; set; } = 57207;

    public string WebSocketPath { get; set; } = "/ws/";

    public HarnessTransportKind Transport { get; set; } = HarnessTransportKind.Tcp;

    public HarnessSecurityMode Security { get; set; } = HarnessSecurityMode.EncryptedAead;

    public string ServerPublicKeyHex { get; set; } = string.Empty;

    public bool AllowTofu { get; set; } = true;

    public SimulatedIpMode IpMode { get; set; } = SimulatedIpMode.Disabled;

    public string CustomIpOrCidr { get; set; } = "45.76.0.0/16";

    public bool TcpProxyProtocol { get; set; }

    [JsonIgnore]
    public string EndpointSummary => this.Transport == HarnessTransportKind.Tcp
        ? $"{this.Host}:{this.TcpPort}"
        : $"{this.Host}:{this.WebSocketPort}{this.WebSocketPath}";

    [JsonIgnore]
    public string SecurityShort => this.Security == HarnessSecurityMode.EncryptedAead ? "AEAD" : "Plain";
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(List<ServerProfileItem>))]
internal sealed partial class DesktopJsonContext : JsonSerializerContext
{
}

internal static class ProfileStore
{
    private static string GetFilePath()
    {
        string baseDir = global::System.Environment.GetFolderPath(global::System.Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(baseDir, "NalixHarness", "profiles.json");
    }

    public static List<ServerProfileItem> Load()
    {
        string path = GetFilePath();
        if (!File.Exists(path))
        {
            return CreateDefaults();
        }

        try
        {
            string json = File.ReadAllText(path);
            List<ServerProfileItem>? loaded = JsonSerializer.Deserialize(json, DesktopJsonContext.Default.ListServerProfileItem);
            return loaded is { Count: > 0 } ? loaded : CreateDefaults();
        }
        catch
        {
            return CreateDefaults();
        }
    }

    public static void Save(List<ServerProfileItem> profiles)
    {
        ArgumentNullException.ThrowIfNull(profiles);

        string path = GetFilePath();
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            _ = Directory.CreateDirectory(dir);
        }

        string json = JsonSerializer.Serialize(profiles, DesktopJsonContext.Default.ListServerProfileItem);
        File.WriteAllText(path, json);
    }

    private static List<ServerProfileItem> CreateDefaults() =>
    [
        new ServerProfileItem
        {
            Name = "Localhost (TCP + AEAD)",
            Host = "127.0.0.1",
            TcpPort = 57206,
            WebSocketPort = 57207,
            WebSocketPath = "/ws/",
            Transport = HarnessTransportKind.Tcp,
            Security = HarnessSecurityMode.EncryptedAead,
            AllowTofu = true
        },
        new ServerProfileItem
        {
            Name = "Localhost (WebSocket + AEAD)",
            Host = "127.0.0.1",
            TcpPort = 57206,
            WebSocketPort = 57207,
            WebSocketPath = "/ws/",
            Transport = HarnessTransportKind.WebSocket,
            Security = HarnessSecurityMode.EncryptedAead,
            AllowTofu = true
        }
    ];
}
