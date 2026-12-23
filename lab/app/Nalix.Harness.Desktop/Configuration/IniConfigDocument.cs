// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Nalix.Harness.Desktop.Configuration;

internal enum IniValueKind : byte
{
    Text = 0,
    Boolean = 1,
    Enum = 2
}

internal sealed partial class IniEntryItem : ObservableObject
{
    private readonly Action _onMutated;
    private bool _suppressNotification;

    [ObservableProperty]
    private string _value;

    [ObservableProperty]
    private bool _boolValue;

    public IniEntryItem(
        string sectionName,
        string key,
        string description,
        string value,
        string baselineValue,
        IniValueKind kind,
        IReadOnlyList<string> enumChoices,
        Action onMutated)
    {
        this.SectionName = sectionName;
        this.Key = key;
        this.Description = description;
        this.BaselineValue = baselineValue;
        this.Kind = kind;
        this.EnumChoices = enumChoices;
        _onMutated = onMutated;

        _suppressNotification = true;
        _value = value;
        _boolValue = string.Equals(value, "True", StringComparison.OrdinalIgnoreCase);
        _suppressNotification = false;
    }

    public string SectionName { get; }

    public string Key { get; }

    public string Description { get; }

    public string BaselineValue { get; }

    public IniValueKind Kind { get; }

    public IReadOnlyList<string> EnumChoices { get; }

    public bool IsBoolean => this.Kind == IniValueKind.Boolean;

    public bool IsEnum => this.Kind == IniValueKind.Enum;

    public bool IsText => this.Kind == IniValueKind.Text;

    public bool IsPortKey =>
        (string.Equals(this.SectionName, "NetworkSocket", StringComparison.OrdinalIgnoreCase)
         || string.Equals(this.SectionName, "NetworkWebSocket", StringComparison.OrdinalIgnoreCase))
        && string.Equals(this.Key, "Port", StringComparison.OrdinalIgnoreCase);

    public bool IsModified => !string.Equals(this.Value.Trim(), this.BaselineValue.Trim(), StringComparison.Ordinal);

    public string SectionTag => $"[{this.SectionName}]";

    public string BaselineHintText => $"Server: {this.BaselineValue}";

    public bool HasDescription => !string.IsNullOrWhiteSpace(this.Description);

    partial void OnValueChanged(string value)
    {
        if (_suppressNotification)
        {
            return;
        }

        if (this.Kind == IniValueKind.Boolean)
        {
            bool parsed = string.Equals(value.Trim(), "True", StringComparison.OrdinalIgnoreCase);
            if (_boolValue != parsed)
            {
                _suppressNotification = true;
                this.BoolValue = parsed;
                _suppressNotification = false;
            }
        }

        this.OnPropertyChanged(nameof(this.IsModified));
        _onMutated();
    }

    partial void OnBoolValueChanged(bool value)
    {
        if (_suppressNotification)
        {
            return;
        }

        string nextText = value ? "True" : "False";
        if (!string.Equals(this.Value, nextText, StringComparison.Ordinal))
        {
            _suppressNotification = true;
            this.Value = nextText;
            _suppressNotification = false;
        }

        this.OnPropertyChanged(nameof(this.IsModified));
        _onMutated();
    }

    public void SetValueSilent(string newValue)
    {
        _suppressNotification = true;
        this.Value = newValue;
        if (this.Kind == IniValueKind.Boolean)
        {
            this.BoolValue = string.Equals(newValue.Trim(), "True", StringComparison.OrdinalIgnoreCase);
        }

        _suppressNotification = false;
        this.OnPropertyChanged(nameof(this.IsModified));
    }
}

internal sealed partial class IniSectionItem : ObservableObject
{
    [ObservableProperty]
    private int _modifiedCount;

    public IniSectionItem(string name, string description, IReadOnlyList<IniEntryItem> entries)
    {
        this.Name = name;
        this.Description = description;
        this.Entries = entries;
        this.RecalculateModifiedCount();
    }

    public string Name { get; }

    public string Description { get; }

    public IReadOnlyList<IniEntryItem> Entries { get; }

    public int EntryCount => this.Entries.Count;

    public bool HasModifications => this.ModifiedCount > 0;

    public string BadgeText => this.ModifiedCount > 0
        ? $"{this.ModifiedCount}/{this.EntryCount}"
        : $"{this.EntryCount}";

    partial void OnModifiedCountChanged(int value)
    {
        this.OnPropertyChanged(nameof(this.HasModifications));
        this.OnPropertyChanged(nameof(this.BadgeText));
    }

    public void RecalculateModifiedCount()
    {
        int count = 0;
        for (int i = 0; i < this.Entries.Count; i++)
        {
            if (this.Entries[i].IsModified)
            {
                count++;
            }
        }

        this.ModifiedCount = count;
    }
}

internal static class IniConfigDocument
{
    public static IReadOnlyList<IniSectionItem> Parse(
        string iniText,
        string baselineIniText,
        Action onEntryMutated)
    {
        Dictionary<string, Dictionary<string, string>> baselineMap = ParseRawValueMap(baselineIniText);

        List<IniSectionItem> sections = [];
        List<IniEntryItem>? currentEntries = null;
        string currentSectionName = string.Empty;
        string currentSectionDescription = string.Empty;
        List<string> pendingComments = [];

        string[] lines = iniText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            if (trimmed.StartsWith(';') || trimmed.StartsWith('#'))
            {
                string commentText = trimmed[1..].Trim();
                if (!IsDividerComment(commentText))
                {
                    pendingComments.Add(commentText);
                }

                continue;
            }

            if (trimmed.StartsWith('[') && trimmed.EndsWith(']') && trimmed.Length >= 3)
            {
                if (currentEntries is not null)
                {
                    sections.Add(new IniSectionItem(currentSectionName, currentSectionDescription, currentEntries));
                }

                currentSectionName = trimmed[1..^1].Trim();
                currentSectionDescription = pendingComments.Count > 0
                    ? string.Join(" ", pendingComments)
                    : string.Empty;
                pendingComments.Clear();
                currentEntries = [];
                continue;
            }

            int equalsIndex = trimmed.IndexOf('=', StringComparison.Ordinal);
            if (equalsIndex > 0 && currentEntries is not null)
            {
                string key = trimmed[..equalsIndex].Trim();
                string value = trimmed[(equalsIndex + 1)..].Trim();
                string description = ExtractKeyDescription(pendingComments, key);
                pendingComments.Clear();

                string baselineValue = baselineMap.TryGetValue(currentSectionName, out Dictionary<string, string>? secValues)
                    && secValues.TryGetValue(key, out string? found)
                    ? found
                    : value;

                IReadOnlyList<string> enumChoices = GetEnumChoices(currentSectionName, key);
                IniValueKind kind = enumChoices.Count > 0
                    ? IniValueKind.Enum
                    : IsBooleanLiteral(value) && IsBooleanLiteral(baselineValue)
                        ? IniValueKind.Boolean
                        : IniValueKind.Text;

                currentEntries.Add(new IniEntryItem(
                    currentSectionName,
                    key,
                    description,
                    value,
                    baselineValue,
                    kind,
                    enumChoices,
                    onEntryMutated));
            }
            else
            {
                pendingComments.Clear();
            }
        }

        if (currentEntries is not null)
        {
            sections.Add(new IniSectionItem(currentSectionName, currentSectionDescription, currentEntries));
        }

        return sections;
    }

    public static string SerializeWithUpdates(string templateIniText, IReadOnlyList<IniSectionItem> sections)
    {
        Dictionary<string, Dictionary<string, string>> values = new(StringComparer.OrdinalIgnoreCase);
        for (int s = 0; s < sections.Count; s++)
        {
            IniSectionItem section = sections[s];
            Dictionary<string, string> map = new(StringComparer.OrdinalIgnoreCase);
            for (int e = 0; e < section.Entries.Count; e++)
            {
                map[section.Entries[e].Key] = section.Entries[e].Value.Trim();
            }

            values[section.Name] = map;
        }

        StringBuilder sb = new(templateIniText.Length + 512);
        string[] lines = templateIniText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        string currentSection = string.Empty;

        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            string trimmed = line.Trim();

            if (trimmed.StartsWith('[') && trimmed.EndsWith(']') && trimmed.Length >= 3)
            {
                currentSection = trimmed[1..^1].Trim();
                _ = sb.Append(line).Append('\n');
                continue;
            }

            if (trimmed.Length > 0 && !trimmed.StartsWith(';') && !trimmed.StartsWith('#'))
            {
                int eq = line.IndexOf('=', StringComparison.Ordinal);
                if (eq > 0 && values.TryGetValue(currentSection, out Dictionary<string, string>? sectionMap))
                {
                    string key = line[..eq].Trim();
                    if (sectionMap.TryGetValue(key, out string? updated))
                    {
                        string prefix = line[..(eq + 1)];
                        _ = sb.Append(prefix).Append(' ').Append(updated).Append('\n');
                        continue;
                    }
                }
            }

            if (i < lines.Length - 1 || line.Length > 0)
            {
                _ = sb.Append(line).Append('\n');
            }
        }

        return sb.ToString();
    }

    public static void ApplyMaxThroughputPreset(IReadOnlyList<IniSectionItem> sections)
    {
        SetEntry(sections, "NetworkSocket", "NoDelay", "True");
        SetEntry(sections, "NetworkSocket", "TcpFastOpen", "True");
        SetEntry(sections, "NetworkSocket", "Backlog", "2048");
        SetEntry(sections, "NetworkSocket", "ProcessChannelCapacity", "1024");
        SetEntry(sections, "TimingWheel", "HandshakeTimeoutMs", "0");
        SetEntry(sections, "ConnectionGuard", "MaxConnections", "10000");
        SetEntry(sections, "ConnectionGuard", "MaxPacketPerSecond", "1000000");
        SetEntry(sections, "ConnectionQuota", "MaxConnectionsPerIpAddress", "10000");
        SetEntry(sections, "ConnectionQuota", "MaxConnectionsPerWindow", "1000000");
        SetEntry(sections, "ConnectionQuota", "MinConnectionIntervalMs", "0");
        SetEntry(sections, "ConnectionQuota", "BurstThreshold", "100");
        SetEntry(sections, "TokenBucket", "Partition", "Connection");
        SetEntry(sections, "TokenBucket", "CapacityTokens", "1000000");
        SetEntry(sections, "TokenBucket", "RefillTokensPerSecond", "10000000");
        SetEntry(sections, "TokenBucket", "HardLockoutSeconds", "0");
        SetEntry(sections, "TokenBucket", "AdaptiveThrottlingEnabled", "False");
    }

    public static void ApplyProductionGuardPreset(IReadOnlyList<IniSectionItem> sections)
    {
        SetEntry(sections, "TimingWheel", "HandshakeTimeoutMs", "15000");
        SetEntry(sections, "ConnectionGuard", "MaxConnections", "2000");
        SetEntry(sections, "ConnectionGuard", "MaxPacketPerSecond", "256");
        SetEntry(sections, "ConnectionGuard", "EnableProgressiveBanning", "True");
        SetEntry(sections, "ConnectionQuota", "MaxConnectionsPerIpAddress", "16");
        SetEntry(sections, "ConnectionQuota", "MaxConnectionsPerWindow", "64");
        SetEntry(sections, "ConnectionQuota", "MinConnectionIntervalMs", "50");
        SetEntry(sections, "ConnectionQuota", "BurstThreshold", "4");
        SetEntry(sections, "TokenBucket", "Partition", "Endpoint");
        SetEntry(sections, "TokenBucket", "CapacityTokens", "128");
        SetEntry(sections, "TokenBucket", "RefillTokensPerSecond", "64");
        SetEntry(sections, "TokenBucket", "HardLockoutSeconds", "30");
        SetEntry(sections, "TokenBucket", "AdaptiveThrottlingEnabled", "True");
    }

    public static void ApplyProxyReadyPreset(IReadOnlyList<IniSectionItem> sections)
    {
        SetEntry(sections, "ProxyProtocol", "Enabled", "True");
        SetEntry(sections, "ProxyProtocol", "RequireTrustedProxy", "True");
        SetEntry(sections, "ForwardedHeaders", "Enabled", "True");
        SetEntry(sections, "ForwardedHeaders", "RequireTrustedProxy", "True");
        SetEntry(sections, "ForwardedHeaders", "ClientIpHeader", "XForwardedFor");
    }

    public static void ApplyDirectTcpPreset(IReadOnlyList<IniSectionItem> sections)
    {
        SetEntry(sections, "ProxyProtocol", "Enabled", "False");
        SetEntry(sections, "ProxyProtocol", "RequireTrustedProxy", "False");
    }

    private static void SetEntry(IReadOnlyList<IniSectionItem> sections, string sectionName, string key, string value)
    {
        for (int s = 0; s < sections.Count; s++)
        {
            if (!string.Equals(sections[s].Name, sectionName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            IReadOnlyList<IniEntryItem> entries = sections[s].Entries;
            for (int e = 0; e < entries.Count; e++)
            {
                if (string.Equals(entries[e].Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    entries[e].SetValueSilent(value);
                    sections[s].RecalculateModifiedCount();
                    return;
                }
            }
        }
    }

    private static Dictionary<string, Dictionary<string, string>> ParseRawValueMap(string iniText)
    {
        Dictionary<string, Dictionary<string, string>> map = new(StringComparer.OrdinalIgnoreCase);
        string currentSection = string.Empty;

        string[] lines = iniText.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (int i = 0; i < lines.Length; i++)
        {
            string trimmed = lines[i].Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith(';') || trimmed.StartsWith('#'))
            {
                continue;
            }

            if (trimmed.StartsWith('[') && trimmed.EndsWith(']') && trimmed.Length >= 3)
            {
                currentSection = trimmed[1..^1].Trim();
                if (!map.ContainsKey(currentSection))
                {
                    map[currentSection] = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                }

                continue;
            }

            int eq = trimmed.IndexOf('=', StringComparison.Ordinal);
            if (eq > 0 && currentSection.Length > 0)
            {
                string key = trimmed[..eq].Trim();
                string value = trimmed[(eq + 1)..].Trim();
                map[currentSection][key] = value;
            }
        }

        return map;
    }

    private static bool IsDividerComment(string text)
    {
        if (text.Length < 4)
        {
            return false;
        }

        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '-' && text[i] != '=')
            {
                return false;
            }
        }

        return true;
    }

    private static string ExtractKeyDescription(List<string> comments, string key)
    {
        if (comments.Count == 0)
        {
            return string.Empty;
        }

        string raw = string.Join(" ", comments);
        string prefix = $"{key}:";
        if (raw.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return raw[prefix.Length..].Trim();
        }

        return raw;
    }

    private static bool IsBooleanLiteral(string value)
        => string.Equals(value.Trim(), "True", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value.Trim(), "False", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<string> GetEnumChoices(string sectionName, string key)
    {
        if (string.Equals(sectionName, "Dispatch", StringComparison.OrdinalIgnoreCase)
            && string.Equals(key, "DropPolicy", StringComparison.OrdinalIgnoreCase))
        {
            return ["DropNewest", "DropOldest", "Block"];
        }

        if (string.Equals(sectionName, "TokenBucket", StringComparison.OrdinalIgnoreCase)
            && string.Equals(key, "Partition", StringComparison.OrdinalIgnoreCase))
        {
            return ["Endpoint", "Connection"];
        }

        if (string.Equals(sectionName, "NetworkCallback", StringComparison.OrdinalIgnoreCase)
            && string.Equals(key, "OverflowPolicy", StringComparison.OrdinalIgnoreCase))
        {
            return ["DropPacket", "Disconnect"];
        }

        if (string.Equals(sectionName, "ForwardedHeaders", StringComparison.OrdinalIgnoreCase)
            && string.Equals(key, "ClientIpHeader", StringComparison.OrdinalIgnoreCase))
        {
            return ["Auto", "CfConnectingIp", "XRealIp", "XForwardedFor"];
        }

        return [];
    }
}
