// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Networking;

namespace Nalix.Network.Internal.Connections;

/// <summary>
/// Admission of sends on a stream connection: the lock that serializes writes, the count of pending sends and the
/// reusable timeout source of the send that holds it.
/// </summary>
/// <remarks>
/// <para>
/// Every send that has to wait for the lock counts against <c>MaxPendingSends</c>, whichever way it came (<c>0</c> means
/// no limit). A direct send beyond the limit is refused; any other send beyond it closes the connection, which does not
/// take what is sent to it.
/// </para>
/// <para>
/// One per connection. It is also the scope handed out by <c>AcquireSendLockAsync</c>: a separate object, not the
/// connection itself, because if the connection implemented <see cref="IAsyncDisposable"/>, <c>await using</c> (or any
/// disposer that prefers <see cref="IAsyncDisposable.DisposeAsync"/>) would release the lock instead of closing the
/// connection.
/// </para>
/// </remarks>
internal sealed class ConnectionSendGate : IAsyncDisposable
{
#pragma warning disable CA2213 // A SemaphoreSlim without AvailableWaitHandle holds no unmanaged resource.
    public readonly SemaphoreSlim Lock = new(1, 1);
#pragma warning restore CA2213

    // Set while the lock was handed out as a scope and that scope has not been disposed yet.
    private bool _held;
    private int _pendingSends;

    // Set once a waiting send went past the limit and the connection was told to close.
    private bool _overflowed;
    private CancellationTokenSource? _timeoutCts;

    /// <summary>Counts one more pending send, or refuses it when <paramref name="maxPending"/> are already pending.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryEnterPending(int maxPending)
    {
        if (this.CountPending(maxPending))
        {
            return true;
        }

        this.LeavePending();
        return false;
    }

    /// <summary>Ends a send admitted by <see cref="TryEnterPending"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void LeavePending() => _ = Interlocked.Decrement(ref _pendingSends);

    /// <summary>
    /// Takes the send lock if it is free. On <see langword="true"/> this gate is the scope whose disposal releases it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryAcquireScope(CancellationToken cancellationToken)
    {
#pragma warning disable CA2016 // The token was looked at just now; handing it on would register a callback for a call that never waits.
        if (!cancellationToken.IsCancellationRequested && this.Lock.Wait(0))
#pragma warning restore CA2016
        {
            _ = this.EnterScope();
            return true;
        }

        return false;
    }

    /// <summary>
    /// Waits for the send lock after <see cref="TryAcquireScope"/> did not get it. The send is pending until it has the
    /// lock or its token is cancelled. If that is one more than <paramref name="maxPending"/>, <paramref name="connection"/>
    /// is closed; the send still waits, and closing lets the waiting sends end in turn.
    /// </summary>
    /// <param name="connection">The connection the send belongs to.</param>
    /// <param name="maxPending">Most sends that may wait at once (<c>0</c> means no limit).</param>
    /// <param name="timeoutMs">Longest wait in milliseconds, after which the send fails (<c>0</c> means no limit).</param>
    /// <param name="cancellationToken">Ends the wait.</param>
    /// <exception cref="TimeoutException">The lock did not come free within <paramref name="timeoutMs"/>.</exception>
    [MethodImpl(MethodImplOptions.NoInlining)] // Keeps the way of a free lock as small as it was.
    public ValueTask<IAsyncDisposable> AcquireScopeAsync(IConnection connection, int maxPending, int timeoutMs, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<IAsyncDisposable>(cancellationToken);
        }

        if (!this.CountPending(maxPending))
        {
            this.CloseOverflowing(connection, maxPending);
        }

        return this.AWAIT_SCOPE_ASYNC(timeoutMs > 0 ? timeoutMs : Timeout.Infinite, cancellationToken);
    }

    // Counts one pending send; false when that makes more than maxPending of them (0 means no limit).
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool CountPending(int maxPending)
        => Interlocked.Increment(ref _pendingSends) <= maxPending || maxPending <= 0;

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<IAsyncDisposable> AWAIT_SCOPE_ASYNC(int timeoutMs, CancellationToken cancellationToken)
    {
        try
        {
            if (!await this.Lock.WaitAsync(timeoutMs, cancellationToken).ConfigureAwait(false))
            {
                throw new TimeoutException("Timed out waiting for the send lock.");
            }
        }
        finally
        {
            this.LeavePending();
        }

        return this.EnterScope();
    }

    private void CloseOverflowing(IConnection connection, int maxPending)
    {
        if (Interlocked.Exchange(ref _overflowed, true))
        {
            return;
        }

        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Warning))
        {
            DiagnosticsEvents.Write(
                DiagnosticsEvents.Internal.Warning,
                new DiagnosticLog(
                    "NW.ConnectionSendGate:AcquireScopeAsync",
                    $"pending-send-limit-disconnect id={connection.ConnectionId:X16} MaxPendingSends={maxPending}"));
        }

        connection.Disconnect($"More sends are waiting than MaxPendingSends ({maxPending}) allows.");
    }

    private ConnectionSendGate EnterScope()
    {
        Volatile.Write(ref _held, true);
        return this;
    }

    /// <summary>
    /// Releases the send lock taken by <see cref="TryAcquireScope"/> or <see cref="AcquireScopeAsync"/>. Only the first
    /// dispose of an acquisition releases the lock; a repeated dispose is a no-op.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _held, false))
        {
            _ = this.Lock.Release();
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Starts the timeout of one send. Without a cancelable caller token the source is reused between sends
    /// (<paramref name="pooled"/> is <see langword="true"/>); otherwise it is linked to the caller's token.
    /// </summary>
    public CancellationTokenSource? AcquireTimeout(int timeoutMs, CancellationToken callerToken, out bool pooled)
    {
        if (timeoutMs <= 0)
        {
            pooled = false;
            return null;
        }

        if (!callerToken.CanBeCanceled)
        {
            CancellationTokenSource? cts = Interlocked.Exchange(ref _timeoutCts, null);
            if (cts is null || !cts.TryReset())
            {
                cts?.Dispose();
                cts = new CancellationTokenSource();
            }

            cts.CancelAfter(timeoutMs);
            pooled = true;
            return cts;
        }

        CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        linked.CancelAfter(timeoutMs);
        pooled = false;
        return linked;
    }

    /// <summary>Ends the timeout of one send and keeps a pooled source for the next one.</summary>
    /// <param name="cts">The source returned by <see cref="AcquireTimeout"/>.</param>
    /// <param name="pooled">Whether <see cref="AcquireTimeout"/> returned it as reusable.</param>
    /// <param name="backing">
    /// The connection's backing field. By reference, so it is read after the timer was stopped, right before the source
    /// is kept: a closed connection clears it before it calls <see cref="DisposeTimeout"/>, and must keep no source after.
    /// </param>
    public void ReleaseTimeout(CancellationTokenSource? cts, bool pooled, ref ConnectionBacking? backing)
    {
        if (cts is null)
        {
            return;
        }

        if (pooled)
        {
            try
            {
                cts.CancelAfter(Timeout.Infinite);
                if (Volatile.Read(ref backing) is not null && Interlocked.CompareExchange(ref _timeoutCts, cts, null) is null)
                {
                    return;
                }
            }
            catch (ObjectDisposedException)
            {
            }
        }

        cts.Dispose();
    }

    /// <summary>Disposes the kept timeout source. Called once the connection has cleared its backing.</summary>
    public void DisposeTimeout() => Interlocked.Exchange(ref _timeoutCts, null)?.Dispose();
}
