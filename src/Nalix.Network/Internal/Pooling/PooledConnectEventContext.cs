// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Framework.Memory.Objects;

namespace Nalix.Network.Internal.Pooling;

/// <summary>
/// Represents a reusable pooled context for invoking a connection event callback.
/// The wrapper exists so callback dispatch can reuse the same object instead of
/// allocating a fresh closure/context for every event.
/// </summary>
/// <remarks>
/// The sender, arguments, and callback delegate are copied into this object just
/// long enough for the ThreadPool work item to run, then the instance is returned
/// to the pool and reused by the next callback.
/// </remarks>
[SkipLocalsInit]
[EditorBrowsable(EditorBrowsableState.Never)]
internal sealed class PooledConnectEventContext : IPoolRentable, IThreadPoolWorkItem
{
    private static readonly ObjectPoolManager s_pool = ObjectPoolManager.Shared;

    /// <summary>
    /// The event sender captured for this callback invocation.
    /// </summary>
    public object? Sender;

    /// <summary>
    /// The event arguments captured for this callback invocation.
    /// </summary>
    public IConnectionEventArgs Args = default!;

    /// <summary>
    /// The callback delegate that will be invoked by the dispatcher.
    /// </summary>
    public EventHandler<IConnectionEventArgs>? Callback;

    /// <summary>
    /// Indicates whether completing this callback should release one per-connection
    /// pending-packet slot that was reserved by the receive loop.
    /// </summary>
    public bool ReleasePendingPacketOnCompletion;

    /// <summary>
    /// The endpoint whose per-IP callback slot was reserved for this callback, captured when it was queued so the
    /// slot is released under the same key even if the connection's endpoint changes meanwhile.
    /// </summary>
    public INetworkEndpoint? ReservedEndpoint;

    /// <summary>
    /// For local pooling! If set, calling Dispose() will invoke this owner
    /// instead of returning to the global ObjectPoolManager.
    /// </summary>
    public object? LocalOwner { get; set; }

    /// <summary>
    /// Stored invoker delegate for <see cref="IThreadPoolWorkItem"/> dispatch.
    /// Set by <c>AsyncCallback.QUEUE</c> before queueing. Cleared in
    /// <see cref="ResetForPool"/> so the context is safe to reuse.
    /// </summary>
    private Action<object>? _threadPoolInvoker;

    /// <inheritdoc />
    public void OnRent()
    {
        // Nothing to prepare: Initialize sets every field before the context is queued.
    }

    /// <summary>
    /// Initializes the pooled wrapper with the callback, sender, and arguments
    /// so they can be passed to the worker thread without allocating a closure.
    /// </summary>
    /// <param name="callback">The event handler to invoke.</param>
    /// <param name="sender">The source of the event.</param>
    /// <param name="args">The event arguments.</param>
    /// <param name="releasePendingPacketOnCompletion">
    /// <see langword="true"/> when this callback corresponds to a receive-path
    /// packet that already reserved one pending slot.
    /// </param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Initialize(
        EventHandler<IConnectionEventArgs> callback,
        object? sender,
        IConnectionEventArgs args,
        bool releasePendingPacketOnCompletion = false)
    {
        Args = args;
        Sender = sender;
        Callback = callback;
        ReleasePendingPacketOnCompletion = releasePendingPacketOnCompletion;
    }

    /// <summary>
    /// Stores the invoker delegate that the ThreadPool will call via
    /// <see cref="IThreadPoolWorkItem.Execute"/>.
    /// </summary>
    /// <param name="invoker">
    /// One of <c>AsyncCallback.s_invokeProcess</c>, <c>s_invokePost</c>, or <c>s_invokeHigh</c>.
    /// </param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void SetThreadPoolInvoker(Action<object> invoker) => _threadPoolInvoker = invoker;

    /// <inheritdoc/>
    /// <remarks>
    /// Called by the ThreadPool when this context is queued via
    /// <see cref="ThreadPool.UnsafeQueueUserWorkItem(IThreadPoolWorkItem, bool)"/>.
    /// The stored invoker (one of the static <c>AsyncCallback</c> delegates) performs
    /// pending-counter decrement, endpoint-slot release, callback invocation,
    /// exception handling, and final <see cref="Dispose"/>.
    /// </remarks>
    void IThreadPoolWorkItem.Execute()
    {
        Action<object>? invoker = _threadPoolInvoker;

        if (invoker is null)
        {
            // Defensive: should never happen in normal flow.
            this.Dispose();
            return;
        }

        invoker(this);
    }

    /// <inheritdoc/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ResetForPool()
    {
        Args = default!;
        Sender = null;
        Callback = null;
        ReleasePendingPacketOnCompletion = false;
        ReservedEndpoint = null;
        _threadPoolInvoker = null;
        this.LocalOwner = null;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (this.LocalOwner is IPooledConnectContextPool owner)
        {
            owner.ReturnContext(this);
            return;
        }

        s_pool.Return(this);
    }
}
