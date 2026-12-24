// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Environment.Sequencing;
using Nalix.Environment.Time;
using Nalix.Framework.Memory.Objects;
using Nalix.Network.Connections;
using Nalix.Network.Internal.Metrics;
using Nalix.Network.Internal.Pooling;
using Nalix.Network.Internal.Transport;
using Nalix.Network.Options;

namespace Nalix.Network.Internal.Connections;

internal sealed class ConnectionBacking : IPoolStateTracked
{
    private static readonly ObjectPoolManager s_pool = ObjectPoolManager.Shared;
    private int _poolState;

    public readonly Lock Lock = new();

    // Per-connection local pool for packet arguments to avoid global pool contention.
    // Two slots each; what does not fit comes from the shared pool.
    public LocalPool<ConnectionEventArgs> ArgsPool;
    public LocalPool<PooledConnectEventContext> ContextPool;

    public SocketConnection? Socket;

    /// <summary>
    /// The counters this connection feeds, set by <see cref="AttachProtocol"/>. <see langword="null"/> for a connection
    /// no listener wired, or wired to an <see cref="IProtocol"/> that is not a <see cref="Protocols.Protocol"/>.
    /// </summary>
    public ProtocolStatistics? Statistics;

    // Sequence counters are pooled with the backing so a connection that is not pooled itself
    // (Connection / WebSocketConnection) owns no per-connection counter objects.
    public readonly SequenceCounter SendSequence = new();
    public readonly SequenceCounter ReceiveSequence = new();

    public long BytesSent;
    public long BytesReceived;
    public long PacketsDropped;

    public int ErrorCount;
    public long ErrorWindowStartTicks;
    public int DisposeState; // 0=Active, 1=Closing(Event running), 2=Disposed
    public int CloseSignaled;
    public int IsDispatchingClose; // 0=no, 1=yes
    public int PendingProcessCallbacks;

    public IObjectMap<AttributeKey, object>? Attributes;
    public ConcurrentDictionary<ushort, object>? RateLimitCache;

    public EventHandler<IConnectionEventArgs>? ConnectionClosed;
    public EventHandler<IConnectionEventArgs>? MessageProcessed;
    public EventHandler<IConnectionEventArgs>? MessageProcessing;

    public ref int PoolState => ref _poolState;

    public ConnectionBacking()
    {
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Initialize()
    {
        ArgsPool = new LocalPool<ConnectionEventArgs>(s_pool);
        ContextPool = new LocalPool<PooledConnectEventContext>(s_pool);
    }

    /// <summary>
    /// Wires the connection to <paramref name="protocol"/>: its counters, its post-processing and its frame processor.
    /// Called by a listener before the connection can receive.
    /// </summary>
    /// <remarks>
    /// The method groups are subscribed themselves: the inline checks of <c>AsyncCallback</c> need exactly one
    /// target, the protocol or the frame processor, so a lambda or a wrapper would send every message through the
    /// thread pool.
    /// </remarks>
    public void AttachProtocol(IProtocol protocol)
    {
        Statistics = (protocol as Protocols.Protocol)?.Statistics;
        MessageProcessed += protocol.PostProcessMessage;
        MessageProcessing += protocol.FrameProcessor.ProcessFrame;
    }

    /// <summary>
    /// Records one error at <paramref name="nowTicks"/> and returns the count within the current error window.
    /// When <paramref name="windowTicks"/> has elapsed since the window opened, the count restarts at this error.
    /// </summary>
    /// <remarks>
    /// Lock-free and allocation-free. The window is claimed with a single compare-exchange; the winner clears the
    /// count. An error recorded between the claim and the clear can be dropped, which only under-counts by a
    /// concurrent race at a window boundary.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int RecordError(long nowTicks, long windowTicks)
    {
        long windowStart = Volatile.Read(ref ErrorWindowStartTicks);
        if (nowTicks - windowStart >= windowTicks &&
            Interlocked.CompareExchange(ref ErrorWindowStartTicks, nowTicks, windowStart) == windowStart)
        {
            _ = Interlocked.Exchange(ref ErrorCount, 0);
        }

        return Interlocked.Increment(ref ErrorCount);
    }

    /// <summary>
    /// Records one error at <paramref name="nowTicks"/> and tells whether the connection has reached the error limit
    /// of <paramref name="options"/> and must be closed.
    /// </summary>
    public bool RecordErrorAndCheckLimit(long nowTicks, ConnectionGuardOptions options)
    {
        long windowTicks = (long)(options.ErrorWindow.TotalSeconds * Clock.TicksPerSecond);
        int count = this.RecordError(nowTicks, windowTicks);
        Statistics?.CountError();

        return options.MaxErrorThreshold > 0 && count >= options.MaxErrorThreshold;
    }

    #region Traffic Counters

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AddBytesSent(long count) => _ = Interlocked.Add(ref BytesSent, count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AddBytesReceived(long count) => _ = Interlocked.Add(ref BytesReceived, count);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AddDroppedPacket() => _ = Interlocked.Increment(ref PacketsDropped);

    #endregion Traffic Counters

    #region Pending Packets

    /// <summary>
    /// Reserves the slot of one packet queued for processing. Reserves nothing when <paramref name="maxPending"/>
    /// packets are already pending.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryReservePendingPacket(int maxPending)
    {
        if (Interlocked.Increment(ref PendingProcessCallbacks) > maxPending)
        {
            this.ReleasePendingPacket();
            return false;
        }

        return true;
    }

    /// <summary>Gives back a slot reserved for a packet.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ReleasePendingPacket() => _ = Interlocked.Decrement(ref PendingProcessCallbacks);

    #endregion Pending Packets

    #region Local Pools

    // Static, because a closed connection has no backing: its late callbacks then use the shared pool.

    /// <summary>
    /// Rents event arguments from the local pool of <paramref name="backing"/>, or from the shared pool when the local
    /// one is exhausted or the connection has closed. The caller initializes them before use.
    /// </summary>
    public static ConnectionEventArgs AcquireEventArgs(ConnectionBacking? backing, IConnection owner)
    {
        ConnectionEventArgs? local = backing?.ArgsPool.Acquire(owner, static (arg, self) => arg.Initialize(self));
        if (local != null)
        {
            return local;
        }

        ConnectionEventArgs shared = s_pool.Get<ConnectionEventArgs>();
        shared.Initialize(owner);
        return shared;
    }

    /// <summary>Returns event arguments rented by <see cref="AcquireEventArgs"/>.</summary>
    public static void ReturnEventArgs(ConnectionBacking? backing, ConnectionEventArgs args)
    {
        if (backing != null)
        {
            backing.ArgsPool.Return(args);
        }
        else
        {
            s_pool.Return(args);
        }
    }

    /// <summary>
    /// Rents a callback context from the local pool of <paramref name="backing"/>, or from the shared pool when the
    /// local one is exhausted or the connection has closed. Used to queue packet callbacks without global pooling.
    /// </summary>
    public static PooledConnectEventContext AcquireContext(ConnectionBacking? backing, IPooledConnectContextPool owner)
    {
        PooledConnectEventContext context =
            backing?.ContextPool.Acquire(owner, static (ctx, self) => ctx.LocalOwner = self) ?? s_pool.Get<PooledConnectEventContext>();
        context.LocalOwner = owner;
        return context;
    }

    /// <summary>Returns a callback context rented by <see cref="AcquireContext"/>.</summary>
    public static void ReturnContext(ConnectionBacking? backing, PooledConnectEventContext context)
    {
        if (backing != null)
        {
            backing.ContextPool.Return(context);
        }
        else
        {
            s_pool.Return(context);
        }
    }

    #endregion Local Pools

    /// <summary>
    /// Whether the close of the connection that owns <paramref name="backing"/> has been signaled. A connection without
    /// a backing has been closed.
    /// </summary>
    public static bool IsCloseSignaled(ConnectionBacking? backing)
        => backing is null || Volatile.Read(ref backing.CloseSignaled) != 0;

    public void ResetForPool()
    {
        Socket = null;
        Statistics = null;

        SendSequence.Reset(0);
        ReceiveSequence.Reset(0);

        BytesSent = 0;
        BytesReceived = 0;
        PacketsDropped = 0;

        ErrorCount = 0;
        ErrorWindowStartTicks = 0;
        DisposeState = 0;
        CloseSignaled = 0;
        IsDispatchingClose = 0;
        PendingProcessCallbacks = 0;

        Attributes?.Return();
        Attributes = null;
        RateLimitCache?.Clear();

        ConnectionClosed = null;
        MessageProcessing = null;
        MessageProcessed = null;

        ArgsPool.Destroy();
        ContextPool.Destroy();
    }
}
