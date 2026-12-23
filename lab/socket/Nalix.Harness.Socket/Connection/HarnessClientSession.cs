// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Codec.Pooling;
using Nalix.Environment.Memory;
using Nalix.Harness.Contracts.Control;
using Nalix.Harness.Contracts.Echo;
using Nalix.Harness.Contracts.Groups;
using Nalix.Harness.Contracts.Session;
using Nalix.Harness.Contracts.Streaming;
using Nalix.Harness.Contracts.Wire;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;

namespace Nalix.Harness.Socket.Connection;

/// <summary>
/// High-level client wrapper around Nalix <see cref="TcpSession"/> and <see cref="WebSocketSession"/>
/// for interactive testing and multi-connection load benchmarking.
/// </summary>
public sealed class HarnessClientSession : IAsyncDisposable
{
    private readonly HarnessEndpointOptions _options;
    private readonly TransportSession _session;
    private readonly ushort _targetPort;
    private readonly bool _useEncryption;
    private readonly string? _simulatedIp;
    private ForwardedWebSocketRelay? _wsRelay;
    private bool _disposed;

    /// <summary>Initializes a new <see cref="HarnessClientSession"/>.</summary>
    /// <param name="options">Endpoint, transport, and security options.</param>
    public HarnessClientSession(HarnessEndpointOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Host);

        _options = options;
        _useEncryption = options.Security == HarnessSecurityMode.EncryptedAead;
        _targetPort = options.Transport == HarnessTransportKind.WebSocket ? options.WebSocketPort : options.TcpPort;
        _simulatedIp = !string.IsNullOrWhiteSpace(options.AssignedSimulatedIp)
            ? options.AssignedSimulatedIp.Trim()
            : SimulatedIpGenerator.NextIpString(options.IpMode, options.CustomIpOrCidr);

        bool hasPinnedKey = IsValidPublicKeyHex(options.ServerPublicKeyHex);
        if (_useEncryption && !hasPinnedKey && !options.AllowTofu)
        {
            throw new ArgumentException(
                "ServerPublicKeyHex must be a valid 64-character hex X25519 key unless AllowTofu is enabled.",
                nameof(options));
        }

        TransportOptions transportOptions = new()
        {
            Address = options.Host.Trim(),
            Port = _targetPort,
            ServerPublicKey = hasPinnedKey ? options.ServerPublicKeyHex!.Trim().ToLowerInvariant() : string.Empty,
            AllowTofu = !hasPinnedKey && options.AllowTofu,
            PersistTofuKey = false,
            TofuKeyPersister = null,
            EncryptRequestsByDefault = _useEncryption,
            ConnectTimeoutMillis = Math.Max(2_000, options.TimeoutMs),
            KeepAliveIntervalMillis = 15_000,
            KeepAliveTimeoutMillis = 5_000,
            KeepAliveMissThreshold = 3,
            AutoReconnectEnabled = false
        };

        if (options.Transport == HarnessTransportKind.WebSocket)
        {
            WebSocketTransportOptions wsOptions = new()
            {
                Path = NormalizePath(options.WebSocketPath),
                UseTls = _simulatedIp is null && options.UseTls
            };
            _session = new WebSocketSession(transportOptions, wsOptions);
        }
        else
        {
            _session = new TcpSession(transportOptions);
        }
    }

    /// <summary>Gets a value indicating whether the underlying transport is connected.</summary>
    public bool IsConnected => _session.IsConnected;

    /// <summary>Gets the assigned connection identifier from <see cref="WireHelloReply"/>.</summary>
    public ulong ConnectionId { get; private set; }

    /// <summary>Gets the simulated IPv4 address asserted by this client, if any.</summary>
    public string? SimulatedClientIp => _simulatedIp;

    /// <summary>Gets the client IP address observed by the server in <see cref="WireHelloReply"/>.</summary>
    public string ObservedClientIp { get; private set; } = string.Empty;

    /// <summary>Gets the server X25519 public key observed or pinned on this session.</summary>
    public string ObservedServerPublicKeyHex
        => string.IsNullOrWhiteSpace(_session.Options.ServerPublicKey)
            ? string.Empty
            : _session.Options.ServerPublicKey.Trim().ToLowerInvariant();

    /// <summary>Validates whether <paramref name="hex"/> is a 64-character hex X25519 key.</summary>
    public static bool IsValidPublicKeyHex(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return false;
        }

        string trimmed = hex.Trim();
        if (trimmed.Length != 64)
        {
            return false;
        }

        for (int i = 0; i < trimmed.Length; i++)
        {
            if (!Uri.IsHexDigit(trimmed[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Formats a 64-hex key into a compact grouped fingerprint.</summary>
    public static string FormatFingerprint(string keyHex)
    {
        if (string.IsNullOrWhiteSpace(keyHex) || keyHex.Length < 16)
        {
            return "-";
        }

        string upper = keyHex.Trim().ToUpperInvariant();
        return $"{upper[..4]}:{upper[4..8]}:{upper[8..12]}...{upper[^8..^4]}:{upper[^4..]}";
    }

    /// <summary>
    /// Probes a server using temporary TOFU (<c>AllowTofu = true</c>, <c>PersistTofuKey = false</c>)
    /// to retrieve its X25519 public key and wire protocol version.
    /// </summary>
    public static async Task<KeyProbeResult> ProbeServerKeyAsync(HarnessEndpointOptions endpoint, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(endpoint);

        HarnessEndpointOptions probeOptions = new()
        {
            Host = endpoint.Host,
            TcpPort = endpoint.TcpPort,
            WebSocketPort = endpoint.WebSocketPort,
            WebSocketPath = endpoint.WebSocketPath,
            UseTls = endpoint.UseTls,
            Transport = endpoint.Transport,
            Security = HarnessSecurityMode.EncryptedAead,
            ServerPublicKeyHex = null,
            AllowTofu = true,
            TimeoutMs = endpoint.TimeoutMs,
            IpMode = endpoint.IpMode,
            CustomIpOrCidr = endpoint.CustomIpOrCidr,
            AssignedSimulatedIp = endpoint.AssignedSimulatedIp,
            TcpProxyProtocol = endpoint.TcpProxyProtocol
        };

        long started = Stopwatch.GetTimestamp();
        HarnessClientSession session = new(probeOptions);
        await using (session.ConfigureAwait(false))
        {
            try
            {
                WireHelloReply hello = await session.ConnectAsync(ct).ConfigureAwait(false);
                string key = session.ObservedServerPublicKeyHex;
                double elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;

                if (!IsValidPublicKeyHex(key))
                {
                    return new KeyProbeResult
                    {
                        Success = false,
                        ErrorMessage = "Server did not return a valid X25519 public key."
                    };
                }

                return new KeyProbeResult
                {
                    Success = true,
                    PublicKeyHex = key,
                    Fingerprint = FormatFingerprint(key),
                    HandshakeMs = elapsedMs,
                    ServerVersion = hello.ServerVersion,
                    ObservedClientIp = hello.ObservedClientIp
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return new KeyProbeResult
                {
                    Success = false,
                    ErrorMessage = ex.Message
                };
            }
        }
    }

    /// <summary>
    /// Connects to the server, performs the X25519 handshake when configured, and negotiates <see cref="WireHello"/>.
    /// </summary>
    public async Task<WireHelloReply> ConnectAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_session is TcpSession tcpSession && (_options.TcpProxyProtocol || _simulatedIp is not null))
        {
            byte[] header = _simulatedIp is not null && IPAddress.TryParse(_simulatedIp, out IPAddress? sourceIp)
                ? ProxyProtocolV2Encoder.BuildIpv4Header(
                    sourceIp,
                    (ushort)Random.Shared.Next(1024, 65000),
                    IPAddress.Loopback,
                    _targetPort)
                : ProxyProtocolV2Encoder.BuildLocalPassThroughHeader();

            await tcpSession.ConnectWithProxyAsync(header, _options.Host.Trim(), _targetPort, ct).ConfigureAwait(false);
        }
        else if (_session is WebSocketSession && _simulatedIp is not null)
        {
            _wsRelay = new ForwardedWebSocketRelay(_options.Host.Trim(), _targetPort, _options.UseTls, _simulatedIp);
            await _session.ConnectAsync("127.0.0.1", _wsRelay.LocalPort, ct).ConfigureAwait(false);
        }
        else
        {
            await _session.ConnectAsync(_options.Host.Trim(), _targetPort, ct).ConfigureAwait(false);
        }

        if (_useEncryption)
        {
            await _session.HandshakeAsync(ct).ConfigureAwait(false);
        }

        using PacketScope<WireHello> lease = PacketFactory<WireHello>.Acquire();
        lease.Value.ProtocolVersion = WireProtocol.Version;
        lease.Value.ClientTag = "Nalix.Harness";

        RequestOptions requestOptions = RequestOptions.Default
            .WithTimeout(_options.TimeoutMs)
            .WithEncrypt(false)
            .WithFailOnDirective();

        WireHelloReply reply = await _session
            .RequestAsync<WireHelloReply>(lease.Value, requestOptions, predicate: null, ct)
            .ConfigureAwait(false);

        this.ConnectionId = reply.ConnectionId;
        this.ObservedClientIp = reply.ObservedClientIp;
        if (reply.Status != HarnessStatus.Ok)
        {
            ushort serverVersion = reply.ServerVersion;
            reply.Dispose();
            throw new InvalidOperationException(
                $"WireHello failed with status {reply.Status} (server protocol v{serverVersion}).");
        }

        return reply;
    }

    /// <summary>Sends a 16-byte fixed-size ping packet (plaintext or AEAD) and returns measured RTT.</summary>
    public async Task<EchoCallResult> PingFixedAsync(ulong sequence, CancellationToken ct = default)
    {
        long started = Stopwatch.GetTimestamp();
        RequestOptions opts = RequestOptions.Default.WithTimeout(_options.TimeoutMs).WithEncrypt(_useEncryption);

        if (_useEncryption)
        {
            using PacketScope<PingFixedEncrypted> lease = PacketFactory<PingFixedEncrypted>.Acquire();
            lease.Value.Sequence = sequence;
            lease.Value.TimestampTicks = started;

            using PingFixedReply reply = await _session
                .RequestAsync<PingFixedReply>(lease.Value, opts, predicate: null, ct)
                .ConfigureAwait(false);

            double rttUs = Stopwatch.GetElapsedTime(started).TotalMicroseconds;
            return new EchoCallResult(reply.Sequence, 16, rttUs);
        }
        else
        {
            using PacketScope<PingFixed> lease = PacketFactory<PingFixed>.Acquire();
            lease.Value.Sequence = sequence;
            lease.Value.TimestampTicks = started;

            using PingFixedReply reply = await _session
                .RequestAsync<PingFixedReply>(lease.Value, opts, predicate: null, ct)
                .ConfigureAwait(false);

            double rttUs = Stopwatch.GetElapsedTime(started).TotalMicroseconds;
            return new EchoCallResult(reply.Sequence, 16, rttUs);
        }
    }

    /// <summary>Sends a variable-length pooled payload echo packet (plaintext or AEAD) and returns measured RTT.</summary>
    public async Task<EchoCallResult> EchoPayloadAsync(ulong sequence, ReadOnlyMemory<byte> payload, CancellationToken ct = default)
    {
        long started = Stopwatch.GetTimestamp();
        RequestOptions opts = RequestOptions.Default.WithTimeout(_options.TimeoutMs).WithEncrypt(_useEncryption);

        if (_useEncryption)
        {
            using PacketScope<EchoPayloadEncrypted> lease = PacketFactory<EchoPayloadEncrypted>.Acquire();
            lease.Value.Sequence = sequence;
            lease.Value.Data = payload.IsEmpty ? null : BufferLease.CopyFrom(payload.Span);

            using EchoPayloadReply reply = await _session
                .RequestAsync<EchoPayloadReply>(lease.Value, opts, predicate: null, ct)
                .ConfigureAwait(false);

            int receivedLength = reply.Data?.Length ?? 0;
            double rttUs = Stopwatch.GetElapsedTime(started).TotalMicroseconds;
            return new EchoCallResult(reply.Sequence, receivedLength, rttUs);
        }
        else
        {
            using PacketScope<EchoPayload> lease = PacketFactory<EchoPayload>.Acquire();
            lease.Value.Sequence = sequence;
            lease.Value.Data = payload.IsEmpty ? null : BufferLease.CopyFrom(payload.Span);

            using EchoPayloadReply reply = await _session
                .RequestAsync<EchoPayloadReply>(lease.Value, opts, predicate: null, ct)
                .ConfigureAwait(false);

            int receivedLength = reply.Data?.Length ?? 0;
            double rttUs = Stopwatch.GetElapsedTime(started).TotalMicroseconds;
            return new EchoCallResult(reply.Sequence, receivedLength, rttUs);
        }
    }

    /// <summary>Elevates the encrypted session to <c>PermissionLevel.USER</c>.</summary>
    public async Task<SessionLoginResult> LoginAsync(string clientName, CancellationToken ct = default)
    {
        using PacketScope<SessionLogin> lease = PacketFactory<SessionLogin>.Acquire();
        lease.Value.ClientName = clientName;

        RequestOptions opts = RequestOptions.Default
            .WithTimeout(_options.TimeoutMs)
            .WithEncrypt(true)
            .WithFailOnDirective();

        using SessionLoginReply reply = await _session
            .RequestAsync<SessionLoginReply>(lease.Value, opts, predicate: null, ct)
            .ConfigureAwait(false);

        return new SessionLoginResult(reply.Status, reply.ConnectionId, reply.GrantedLevel);
    }

    /// <summary>Atomically increments an in-memory counter on the server.</summary>
    public async Task<StateResult> MutateStateAsync(string key, long delta, CancellationToken ct = default)
    {
        using PacketScope<StateMutate> lease = PacketFactory<StateMutate>.Acquire();
        lease.Value.Key = key;
        lease.Value.Delta = delta;

        RequestOptions opts = RequestOptions.Default
            .WithTimeout(_options.TimeoutMs)
            .WithEncrypt(true)
            .WithFailOnDirective();

        using StateMutateReply reply = await _session
            .RequestAsync<StateMutateReply>(lease.Value, opts, predicate: null, ct)
            .ConfigureAwait(false);

        return new StateResult(reply.Status, reply.CurrentValue, KeyCount: 0, reply.TotalMutations);
    }

    /// <summary>Queries an in-memory counter on the server.</summary>
    public async Task<StateResult> QueryStateAsync(string key, CancellationToken ct = default)
    {
        using PacketScope<StateQuery> lease = PacketFactory<StateQuery>.Acquire();
        lease.Value.Key = key;

        RequestOptions opts = RequestOptions.Default
            .WithTimeout(_options.TimeoutMs)
            .WithEncrypt(true)
            .WithFailOnDirective();

        using StateQueryReply reply = await _session
            .RequestAsync<StateQueryReply>(lease.Value, opts, predicate: null, ct)
            .ConfigureAwait(false);

        return new StateResult(reply.Status, reply.CurrentValue, reply.KeyCount, reply.TotalMutations);
    }

    /// <summary>Joins a named broadcast group.</summary>
    public async Task<GroupActionResult> JoinGroupAsync(string groupName, CancellationToken ct = default)
    {
        using PacketScope<GroupJoin> lease = PacketFactory<GroupJoin>.Acquire();
        lease.Value.GroupName = groupName;

        RequestOptions opts = RequestOptions.Default.WithTimeout(_options.TimeoutMs).WithEncrypt(true).WithFailOnDirective();
        using GroupJoinReply reply = await _session
            .RequestAsync<GroupJoinReply>(lease.Value, opts, predicate: null, ct)
            .ConfigureAwait(false);

        return new GroupActionResult(reply.Status, reply.MemberCount);
    }

    /// <summary>Leaves a named broadcast group.</summary>
    public async Task<GroupActionResult> LeaveGroupAsync(string groupName, CancellationToken ct = default)
    {
        using PacketScope<GroupLeave> lease = PacketFactory<GroupLeave>.Acquire();
        lease.Value.GroupName = groupName;

        RequestOptions opts = RequestOptions.Default.WithTimeout(_options.TimeoutMs).WithEncrypt(true).WithFailOnDirective();
        using GroupLeaveReply reply = await _session
            .RequestAsync<GroupLeaveReply>(lease.Value, opts, predicate: null, ct)
            .ConfigureAwait(false);

        return new GroupActionResult(reply.Status, reply.MemberCount);
    }

    /// <summary>Broadcasts a message to all members of a group.</summary>
    public async Task<GroupActionResult> BroadcastGroupAsync(
        string groupName,
        ulong sequence,
        string message,
        CancellationToken ct = default)
    {
        using PacketScope<GroupBroadcast> lease = PacketFactory<GroupBroadcast>.Acquire();
        lease.Value.GroupName = groupName;
        lease.Value.Sequence = sequence;
        lease.Value.SentAtTicks = Stopwatch.GetTimestamp();
        lease.Value.Message = message;

        RequestOptions opts = RequestOptions.Default.WithTimeout(_options.TimeoutMs).WithEncrypt(true).WithFailOnDirective();
        using GroupBroadcastReply reply = await _session
            .RequestAsync<GroupBroadcastReply>(lease.Value, opts, predicate: null, ct)
            .ConfigureAwait(false);

        return new GroupActionResult(reply.Status, reply.RecipientCount);
    }

    /// <summary>Subscribes to unsolicited <see cref="GroupMessageEvent"/> pushes on this connection.</summary>
    public IDisposable SubscribeGroupPushes(Action<GroupPushMessage> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        return _session.On<GroupMessageEvent>(evt =>
        {
            double oneWayUs = evt.SentAtTicks > 0
                ? Stopwatch.GetElapsedTime(evt.SentAtTicks).TotalMicroseconds
                : 0.0;

            GroupPushMessage snapshot = new(
                evt.GroupName,
                evt.SenderConnectionId,
                evt.Sequence,
                evt.SentAtTicks,
                evt.Message,
                oneWayUs);

            handler(snapshot);
        });
    }

    /// <summary>Requests a server-to-client burst stream and consumes all frames until end-of-stream.</summary>
    public async Task<BurstStreamSummary> RunBurstStreamAsync(int frameCount, int payloadSize, CancellationToken ct = default)
    {
        long started = Stopwatch.GetTimestamp();
        RequestOptions opts = RequestOptions.Default.WithTimeout(_options.TimeoutMs).WithEncrypt(_useEncryption);

        int framesReceived = 0;
        long totalBytes = 0;

        if (_useEncryption)
        {
            using PacketScope<BurstStreamEncryptedRequest> lease = PacketFactory<BurstStreamEncryptedRequest>.Acquire();
            lease.Value.FrameCount = frameCount;
            lease.Value.PayloadSize = payloadSize;

            await foreach (BurstStreamFrame frame in _session
                .StreamAsync<BurstStreamFrame>(lease.Value, opts, ct, inactivityTimeoutMs: 15_000)
                .ConfigureAwait(false))
            {
                using (frame)
                {
                    if (!frame.IsTerminatorFlag)
                    {
                        framesReceived++;
                        totalBytes += frame.Data?.Length ?? 0;
                    }
                }
            }
        }
        else
        {
            using PacketScope<BurstStreamRequest> lease = PacketFactory<BurstStreamRequest>.Acquire();
            lease.Value.FrameCount = frameCount;
            lease.Value.PayloadSize = payloadSize;

            await foreach (BurstStreamFrame frame in _session
                .StreamAsync<BurstStreamFrame>(lease.Value, opts, ct, inactivityTimeoutMs: 15_000)
                .ConfigureAwait(false))
            {
                using (frame)
                {
                    if (!frame.IsTerminatorFlag)
                    {
                        framesReceived++;
                        totalBytes += frame.Data?.Length ?? 0;
                    }
                }
            }
        }

        double elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        double mbps = elapsedMs > 0 ? totalBytes * 8.0 / (elapsedMs * 1_000.0) : 0.0;
        return new BurstStreamSummary(framesReceived, totalBytes, elapsedMs, mbps);
    }

    /// <summary>Executes an administrative status query or lifecycle command on the host.</summary>
    public async Task<ServerStatusSnapshot> ControlServerAsync(
        ServerControlAction action,
        string adminKey,
        CancellationToken ct = default)
    {
        using PacketScope<ServerControlRequest> lease = PacketFactory<ServerControlRequest>.Acquire();
        lease.Value.Action = action;
        lease.Value.AdminKey = adminKey;

        RequestOptions opts = RequestOptions.Default
            .WithTimeout(_options.TimeoutMs)
            .WithEncrypt(true)
            .WithFailOnDirective();

        using ServerControlReply reply = await _session
            .RequestAsync<ServerControlReply>(lease.Value, opts, predicate: null, ct)
            .ConfigureAwait(false);

        return new ServerStatusSnapshot
        {
            Status = reply.Status,
            Action = reply.Action,
            UptimeSeconds = reply.UptimeSeconds,
            ActiveConnections = reply.ActiveConnections,
            StateKeyCount = reply.StateKeyCount,
            TotalMutations = reply.TotalMutations,
            TcpPort = reply.TcpPort,
            WebSocketPort = reply.WebSocketPort,
            ReloadGeneration = reply.ReloadGeneration,
            Message = reply.Message,
            TcpProxyProtocolEnabled = reply.TcpProxyProtocolEnabled
        };
    }

    /// <summary>Queries, validates, applies, resets, or rolls back remote server INI and access-list configuration.</summary>
    public async Task<ServerConfigSnapshot> ManageServerConfigAsync(
        ServerConfigOperation operation,
        string adminKey,
        string serverIniText = "",
        string trustedProxiesText = "",
        string blacklistText = "",
        bool allowPortChange = false,
        string expectedHashHex = "",
        CancellationToken ct = default)
    {
        using PacketScope<ServerConfigRequest> lease = PacketFactory<ServerConfigRequest>.Acquire();
        lease.Value.Operation = operation;
        lease.Value.AdminKey = adminKey;
        lease.Value.AllowPortChange = allowPortChange;
        lease.Value.ExpectedHashHex = expectedHashHex;
        lease.Value.ServerIniText = serverIniText;
        lease.Value.TrustedProxiesText = trustedProxiesText;
        lease.Value.BlacklistText = blacklistText;

        RequestOptions opts = RequestOptions.Default
            .WithTimeout(Math.Max(10_000, _options.TimeoutMs))
            .WithEncrypt(true)
            .WithFailOnDirective();

        using ServerConfigReply reply = await _session
            .RequestAsync<ServerConfigReply>(lease.Value, opts, predicate: null, ct)
            .ConfigureAwait(false);

        return new ServerConfigSnapshot
        {
            Status = reply.Status,
            Operation = reply.Operation,
            ReloadGeneration = reply.ReloadGeneration,
            TcpPort = reply.TcpPort,
            WebSocketPort = reply.WebSocketPort,
            TcpProxyProtocolEnabled = reply.TcpProxyProtocolEnabled,
            HasBackup = reply.HasBackup,
            ConfigHashHex = reply.ConfigHashHex,
            Message = reply.Message,
            ServerIniText = reply.ServerIniText,
            TrustedProxiesText = reply.TrustedProxiesText,
            BlacklistText = reply.BlacklistText
        };
    }

    /// <inheritdoc />
    [SuppressMessage("Design", "CA1031", Justification = "Best-effort graceful disconnect during disposal.")]
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        try
        {
            if (_session.IsConnected)
            {
                await _session.DisconnectGracefullyAsync().ConfigureAwait(false);
            }
        }
        catch
        {
        }
        finally
        {
            _session.Dispose();
            if (_wsRelay is not null)
            {
                await _wsRelay.DisposeAsync().ConfigureAwait(false);
                _wsRelay = null;
            }
        }
    }

    private static string NormalizePath(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "/ws/";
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
}
