// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;

namespace Nalix.SDK.Tests.TestSupport;

/// <summary>
/// A session without a network that feeds the pending-request table as TCP and WebSocket do: a test hands frames and
/// disconnects to <c>DispatchPendingMessage</c> and <c>DispatchPendingDisconnect</c>.
/// </summary>
internal sealed class DirectDispatchSession : TransportSession
{
    public override TransportOptions Options { get; } = new();

    public override bool IsConnected => true;

    internal override bool HasDirectPendingDispatch => true;

    /// <summary>Gets or sets what receives each sent packet. Null by default.</summary>
    public Action<IPacket>? Sent { get; set; }

    public override event EventHandler? OnConnected
    {
        add { }
        remove { }
    }

    public override event EventHandler<Exception>? OnDisconnected
    {
        add { }
        remove { }
    }

    public override event EventHandler<IBufferLease>? OnMessageReceived
    {
        add { }
        remove { }
    }

    public override event EventHandler<Exception>? OnError
    {
        add { }
        remove { }
    }

    public override Task ConnectAsync(string? host = null, ushort? port = null, CancellationToken ct = default) => Task.CompletedTask;

    public override Task DisconnectAsync() => Task.CompletedTask;

    public override Task SendAsync(IPacket packet, CancellationToken ct = default) => this.SendAsync(packet, encrypt: null, ct);

    public override Task SendAsync(IPacket packet, bool? encrypt = null, CancellationToken ct = default)
    {
        this.Sent?.Invoke(packet);
        return Task.CompletedTask;
    }

    public override Task SendAsync(ReadOnlyMemory<byte> payload, bool? encrypt = null, CancellationToken ct = default) => Task.CompletedTask;

    public override void ResetSequenceCounters() { }

    protected override void Dispose(bool disposing) { }
}
