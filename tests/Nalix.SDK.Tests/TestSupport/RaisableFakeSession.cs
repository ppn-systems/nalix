// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Codec.DataFrames;
using Nalix.Codec.ProtocolFrames;
using Nalix.Environment.Memory;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;

namespace Nalix.SDK.Tests.TestSupport;

/// <summary>A session that never touches the network and lets a test raise message and disconnect events on demand.</summary>
internal sealed class RaisableFakeSession : TransportSession
{
    private IPacket _next = new Control();

    public override TransportOptions Options { get; } = new();

    /// <summary>Gets or sets what <see cref="IsConnected"/> reports. Defaults to <see langword="true"/>.</summary>
    public bool Connected { get; set; } = true;

    /// <summary>Runs at the start of <see cref="SendAsync(IPacket, bool?, CancellationToken)"/>, before it completes. Null by default.</summary>
    public Action? BeforeSend { get; set; }

    /// <summary>Gets each packet given to <see cref="SendAsync(IPacket, bool?, CancellationToken)"/>, so a test can answer as the server. Null by default.</summary>
    public Action<IPacket>? Sent { get; set; }

    public override bool IsConnected => this.Connected;

    public override event EventHandler? OnConnected
    {
        add { }
        remove { }
    }
    public override event EventHandler<Exception>? OnDisconnected;
    public override event EventHandler<IBufferLease>? OnMessageReceived;
    public override event EventHandler<Exception>? OnError
    {
        add { }
        remove { }
    }

    public override Task ConnectAsync(string? host = null, ushort? port = null, CancellationToken ct = default)
        => Task.CompletedTask;

    public override Task DisconnectAsync()
    {
        OnDisconnected?.Invoke(this, new InvalidOperationException("disconnect"));
        return Task.CompletedTask;
    }

    public override Task SendAsync(IPacket packet, CancellationToken ct = default)
        => Task.CompletedTask;

    public override Task SendAsync(IPacket packet, bool? encrypt = null, CancellationToken ct = default)
    {
        this.BeforeSend?.Invoke();
        this.Sent?.Invoke(packet);
        return Task.CompletedTask;
    }

    public override Task SendAsync(ReadOnlyMemory<byte> payload, bool? encrypt = null, CancellationToken ct = default)
        => Task.CompletedTask;

    public override void ResetSequenceCounters() { }

    protected override void Dispose(bool disposing)
    {
    }

    public void SetNextPacket(IPacket packet) => _next = packet;

    public void EnsureRegistry() => PacketRegistry.Build();

    public void RaiseMessage()
    {
        byte[] data = _next.Serialize();

        using BufferLease lease = BufferLease.CopyFrom(data);

        // As the real transports raise it: through Options.Dispatcher when one is set.
        this.DispatchLeaseEvent(OnMessageReceived, lease);
    }

    /// <summary>
    /// Delivers each packet to the handlers subscribed when the call starts, as when frames arrive back to back
    /// before a handler's continuation has had a chance to unsubscribe.
    /// </summary>
    public void RaiseMessagesBackToBack(params IPacket[] packets)
    {
        EventHandler<IBufferLease>? handlers = OnMessageReceived;
        foreach (IPacket packet in packets)
        {
            using BufferLease lease = BufferLease.CopyFrom(packet.Serialize());
            handlers?.Invoke(this, lease);
        }
    }

    // As the real transports raise it: through Options.Dispatcher when one is set.
    public void RaiseDisconnect(Exception ex) => this.DispatchEvent(OnDisconnected, ex);

    public int DisconnectHandlerCount => OnDisconnected?.GetInvocationList().Length ?? 0;
}
