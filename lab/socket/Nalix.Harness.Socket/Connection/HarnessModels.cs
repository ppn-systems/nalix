// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Harness.Contracts.Wire;

namespace Nalix.Harness.Socket.Connection;

/// <summary>Result of probing a server's X25519 identity key over TOFU.</summary>
public sealed record KeyProbeResult
{
    /// <summary>Gets a value indicating whether the probe succeeded.</summary>
    public bool Success { get; init; }

    /// <summary>Gets the observed 64-character hex X25519 public key.</summary>
    public string PublicKeyHex { get; init; } = string.Empty;

    /// <summary>Gets a formatted short fingerprint for UI display.</summary>
    public string Fingerprint { get; init; } = string.Empty;

    /// <summary>Gets the handshake + WireHello elapsed milliseconds.</summary>
    public double HandshakeMs { get; init; }

    /// <summary>Gets the server wire protocol version.</summary>
    public ushort ServerVersion { get; init; }

    /// <summary>Gets the client IP address observed by the server during probe.</summary>
    public string ObservedClientIp { get; init; } = string.Empty;

    /// <summary>Gets the error message when <see cref="Success"/> is <see langword="false"/>.</summary>
    public string? ErrorMessage { get; init; }
}

/// <summary>Result of an echo or fixed ping call.</summary>
/// <param name="Sequence">Echoed sequence number.</param>
/// <param name="PayloadBytes">Echoed payload length in bytes.</param>
/// <param name="RoundTripMicroseconds">Measured round-trip latency in microseconds.</param>
public readonly record struct EchoCallResult(ulong Sequence, int PayloadBytes, double RoundTripMicroseconds);

/// <summary>Result of a stateful session login call.</summary>
/// <param name="Status">Server status.</param>
/// <param name="ConnectionId">Assigned connection id.</param>
/// <param name="GrantedLevel">Granted permission level byte.</param>
public readonly record struct SessionLoginResult(HarnessStatus Status, ulong ConnectionId, byte GrantedLevel);

/// <summary>Result of a state mutate or query call.</summary>
/// <param name="Status">Server status.</param>
/// <param name="CurrentValue">Current counter value.</param>
/// <param name="KeyCount">Number of keys in the server store.</param>
/// <param name="TotalMutations">Cumulative server mutations.</param>
public readonly record struct StateResult(HarnessStatus Status, long CurrentValue, int KeyCount, long TotalMutations);

/// <summary>Result of joining, leaving, or broadcasting to a group.</summary>
/// <param name="Status">Server status.</param>
/// <param name="Count">Member or recipient count.</param>
public readonly record struct GroupActionResult(HarnessStatus Status, int Count);

/// <summary>Snapshot of an unsolicited group message push.</summary>
/// <param name="GroupName">Name of the group.</param>
/// <param name="SenderConnectionId">Originating server connection identifier.</param>
/// <param name="Sequence">Sender-assigned sequence number.</param>
/// <param name="SentAtTicks">Sender stopwatch timestamp ticks.</param>
/// <param name="Message">Delivered message text.</param>
/// <param name="OneWayMicroseconds">Estimated one-way latency in microseconds.</param>
public sealed record GroupPushMessage(
    string GroupName,
    ulong SenderConnectionId,
    ulong Sequence,
    long SentAtTicks,
    string Message,
    double OneWayMicroseconds);

/// <summary>Summary of a completed server-to-client burst stream.</summary>
/// <param name="FramesReceived">Data frames received (excluding terminator-only frames).</param>
/// <param name="TotalBytes">Total payload bytes received.</param>
/// <param name="ElapsedMilliseconds">Total stream duration in milliseconds.</param>
/// <param name="ThroughputMbps">Effective throughput in megabits per second.</param>
public readonly record struct BurstStreamSummary(
    int FramesReceived,
    long TotalBytes,
    double ElapsedMilliseconds,
    double ThroughputMbps);

/// <summary>Snapshot returned by <c>ServerControlRequest</c>.</summary>
public sealed record ServerStatusSnapshot
{
    /// <summary>Gets the operation status.</summary>
    public HarnessStatus Status { get; init; }

    /// <summary>Gets the executed control action.</summary>
    public ServerControlAction Action { get; init; }

    /// <summary>Gets the host uptime in seconds.</summary>
    public long UptimeSeconds { get; init; }

    /// <summary>Gets the active connection count.</summary>
    public int ActiveConnections { get; init; }

    /// <summary>Gets the state store key count.</summary>
    public int StateKeyCount { get; init; }

    /// <summary>Gets the cumulative server state mutations.</summary>
    public long TotalMutations { get; init; }

    /// <summary>Gets the bound TCP port.</summary>
    public ushort TcpPort { get; init; }

    /// <summary>Gets the bound WebSocket port.</summary>
    public ushort WebSocketPort { get; init; }

    /// <summary>Gets the runtime reload generation counter.</summary>
    public int ReloadGeneration { get; init; }

    /// <summary>Gets the status message.</summary>
    public string Message { get; init; } = string.Empty;

    /// <summary>Gets a value indicating whether TCP Proxy Protocol v2 is enabled on the host.</summary>
    public bool TcpProxyProtocolEnabled { get; init; }
}

/// <summary>Snapshot returned by <c>ServerConfigRequest</c>.</summary>
public sealed record ServerConfigSnapshot
{
    /// <summary>Gets the operation status.</summary>
    public HarnessStatus Status { get; init; }

    /// <summary>Gets the executed configuration operation.</summary>
    public ServerConfigOperation Operation { get; init; }

    /// <summary>Gets the runtime reload generation counter.</summary>
    public int ReloadGeneration { get; init; }

    /// <summary>Gets the bound TCP port.</summary>
    public ushort TcpPort { get; init; }

    /// <summary>Gets the bound WebSocket port.</summary>
    public ushort WebSocketPort { get; init; }

    /// <summary>Gets a value indicating whether TCP Proxy Protocol v2 is enabled on the host.</summary>
    public bool TcpProxyProtocolEnabled { get; init; }

    /// <summary>Gets a value indicating whether a <c>.bak</c> rollback snapshot exists on the host.</summary>
    public bool HasBackup { get; init; }

    /// <summary>Gets the 16-char SHA-256 hash of the active server configuration snapshot.</summary>
    public string ConfigHashHex { get; init; } = string.Empty;

    /// <summary>Gets the result or validation error message.</summary>
    public string Message { get; init; } = string.Empty;

    /// <summary>Gets the active <c>server.ini</c> text.</summary>
    public string ServerIniText { get; init; } = string.Empty;

    /// <summary>Gets the active trusted proxy CIDR list text.</summary>
    public string TrustedProxiesText { get; init; } = string.Empty;

    /// <summary>Gets the active IP blacklist CIDR list text.</summary>
    public string BlacklistText { get; init; } = string.Empty;
}
