// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace Nalix.Network.Internal.Connections;

/// <summary>
/// Admission of sends on a stream connection: the lock that serializes writes, the count of sends waiting for it and
/// the reusable timeout source of the send that holds it.
/// </summary>
/// <remarks>
/// One per connection. It is also the scope handed out by <c>AcquireSendLockAsync</c>: a separate object, not the
/// connection itself, because if the connection implemented <see cref="IAsyncDisposable"/>, <c>await using</c> (or any
/// disposer that prefers <see cref="IAsyncDisposable.DisposeAsync"/>) would release the lock instead of closing the
/// connection.
/// </remarks>
internal sealed class ConnectionSendGate : IAsyncDisposable
{
#pragma warning disable CA2213 // A SemaphoreSlim without AvailableWaitHandle holds no unmanaged resource.
    public readonly SemaphoreSlim Lock = new(1, 1);
#pragma warning restore CA2213

    // 1 while the lock was handed out through AcquireScopeAsync and that scope has not been disposed yet.
    private int _held;
    private int _pendingSends;
    private CancellationTokenSource? _timeoutCts;

    /// <summary>Counts one more pending send, or refuses it when <paramref name="maxPending"/> are already pending.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool TryEnterPending(int maxPending)
    {
        int pending = Interlocked.Increment(ref _pendingSends);
        if (maxPending > 0 && pending > maxPending)
        {
            _ = Interlocked.Decrement(ref _pendingSends);
            return false;
        }

        return true;
    }

    /// <summary>Ends a send admitted by <see cref="TryEnterPending"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void LeavePending() => _ = Interlocked.Decrement(ref _pendingSends);

    /// <summary>Takes the send lock and returns the scope whose disposal releases it.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ValueTask<IAsyncDisposable> AcquireScopeAsync(CancellationToken cancellationToken)
    {
        if (!cancellationToken.IsCancellationRequested && this.Lock.Wait(0, cancellationToken))
        {
            return new ValueTask<IAsyncDisposable>(this.EnterScope());
        }

        return this.AWAIT_SCOPE_ASYNC(cancellationToken);
    }

    private async ValueTask<IAsyncDisposable> AWAIT_SCOPE_ASYNC(CancellationToken cancellationToken)
    {
        await this.Lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        return this.EnterScope();
    }

    private ConnectionSendGate EnterScope()
    {
        Volatile.Write(ref _held, 1);
        return this;
    }

    /// <summary>
    /// Releases the send lock taken by <see cref="AcquireScopeAsync"/>. Only the first dispose of an acquisition releases
    /// the lock; a repeated dispose is a no-op.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _held, 0) == 1)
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
