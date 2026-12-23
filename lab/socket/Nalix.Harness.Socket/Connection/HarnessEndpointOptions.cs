// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Harness.Socket.Connection;

/// <summary>
/// Selects the underlying Nalix transport protocol.
/// </summary>
public enum HarnessTransportKind
{
    /// <summary>Raw TCP framing (<c>TcpSession</c>).</summary>
    Tcp = 0,

    /// <summary>WebSocket framing (<c>WebSocketSession</c>).</summary>
    WebSocket = 1
}

/// <summary>
/// Selects whether frames are sent plaintext or X25519 + AEAD encrypted.
/// </summary>
public enum HarnessSecurityMode
{
    /// <summary>Plaintext frames without X25519 handshake.</summary>
    Plaintext = 0,

    /// <summary>X25519 handshake + AEAD-encrypted frames.</summary>
    EncryptedAead = 1
}

/// <summary>
/// Connection and security options for <see cref="HarnessClientSession"/>.
/// </summary>
public sealed class HarnessEndpointOptions
{
    /// <summary>Gets or sets the target host or IP address.</summary>
    public string Host { get; init; } = "127.0.0.1";

    /// <summary>Gets or sets the TCP listener port.</summary>
    public ushort TcpPort { get; init; } = 57206;

    /// <summary>Gets or sets the WebSocket listener port.</summary>
    public ushort WebSocketPort { get; init; } = 57207;

    /// <summary>Gets or sets the WebSocket endpoint path.</summary>
    public string WebSocketPath { get; init; } = "/ws/";

    /// <summary>Gets or sets a value indicating whether WebSocket uses TLS (<c>wss://</c>).</summary>
    public bool UseTls { get; init; }

    /// <summary>Gets or sets the transport kind.</summary>
    public HarnessTransportKind Transport { get; init; } = HarnessTransportKind.Tcp;

    /// <summary>Gets or sets the security mode.</summary>
    public HarnessSecurityMode Security { get; init; } = HarnessSecurityMode.EncryptedAead;

    /// <summary>Gets or sets the pinned 64-character hex X25519 server public key.</summary>
    public string? ServerPublicKeyHex { get; init; }

    /// <summary>Gets or sets a value indicating whether unknown server keys are accepted on first use.</summary>
    public bool AllowTofu { get; init; } = true;

    /// <summary>Gets or sets the per-request timeout in milliseconds.</summary>
    public int TimeoutMs { get; init; } = 5_000;

    /// <summary>Gets or sets the simulated source IP mode.</summary>
    public SimulatedIpMode IpMode { get; init; } = SimulatedIpMode.Disabled;

    /// <summary>Gets or sets the custom IPv4 or CIDR block when <see cref="IpMode"/> uses one.</summary>
    public string? CustomIpOrCidr { get; init; }

    /// <summary>Gets or sets an explicit pre-assigned simulated IPv4 address for this session.</summary>
    public string? AssignedSimulatedIp { get; init; }

    /// <summary>Gets or sets a value indicating whether TCP connections send a HAProxy Proxy Protocol v2 header.</summary>
    public bool TcpProxyProtocol { get; init; }
}
