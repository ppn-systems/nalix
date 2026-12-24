// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
using Nalix.Abstractions;

namespace Nalix.SDK.Transport.Internal;

/// <summary>
/// Reports one disconnect of a session to a single waiting exchange until it is disposed. A session that feeds the
/// direct pending-request table hands the disconnect over during its own teardown, so the watch registers there;
/// any other session is watched through its <c>OnDisconnected</c> event.
/// </summary>
internal sealed class DisconnectWatch : IPendingRequestObserver, IDisposable
{
    private readonly ITransportSession _session;
    private readonly PendingRequestTable? _table;
    private readonly Action<Exception> _onDisconnected;
    private readonly EventHandler<Exception> _onDisconnectedEvent;
    private int _registered;

    /// <summary>Starts watching <paramref name="session"/>; <paramref name="onDisconnected"/> runs once per disconnect.</summary>
    internal DisconnectWatch(ITransportSession session, Action<Exception> onDisconnected)
    {
        _session = session;
        _onDisconnected = onDisconnected;
        _onDisconnectedEvent = this.OnDisconnectedEvent;
        _table = session.GetDirectPendingRequests();
        _registered = 1;

        if (_table is not null)
        {
            _table.Register(this);
        }
        else
        {
            _session.OnDisconnected += _onDisconnectedEvent;
        }
    }

    /// <inheritdoc/>
    public int Slot { get; set; }

    // The instance is not pooled, so it has one use.
    int IPendingRequestObserver.CurrentUse => 0;

    // The watch waits for no frame. The table may still hand it one of opcode 0, which it ignores.
    /// <inheritdoc/>
    public ushort OpCode => 0;

    /// <inheritdoc/>
    public ushort ExpectedSequenceId => 0;

    /// <inheritdoc/>
    public ushort RejectSequenceId => 0;

    /// <inheritdoc/>
    public void OnMessageReceived([Borrowed] IBufferLease buffer, int use)
    {
        // The watch waits for a disconnect only; the reply is handled by the request that owns it.
    }

    /// <inheritdoc/>
    public void OnDisconnected(Exception error, int use) => _onDisconnected(error);

    /// <summary>Stops watching. Safe to call more than once.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _registered, 0) == 0)
        {
            return;
        }

        if (_table is not null)
        {
            _table.Unregister(this);
        }
        else
        {
            _session.OnDisconnected -= _onDisconnectedEvent;
        }
    }

    private void OnDisconnectedEvent(object? sender, Exception error) => _onDisconnected(error);
}
