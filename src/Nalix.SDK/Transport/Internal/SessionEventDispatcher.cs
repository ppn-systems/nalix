// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Exceptions;
using Nalix.SDK.Options;

namespace Nalix.SDK.Transport.Internal;

/// <summary>
/// Runs the application's event handlers for one <see cref="TransportSession"/>: inline, or on the configured
/// <see cref="TransportOptions.Dispatcher"/>. It also keeps a message lease alive until the last handler that was
/// given it has finished.
/// </summary>
internal sealed class SessionEventDispatcher(TransportSession session)
{
    // The session is the sender of every event. Its options are read per call, so a dispatcher set later takes effect.
    private readonly TransportSession _session = session;

    /// <summary>
    /// Raises an <see cref="EventHandler"/> using <see cref="TransportOptions.Dispatcher"/> when configured.
    /// </summary>
    internal void Raise(EventHandler? handler)
    {
        if (handler is null)
        {
            return;
        }

        if (_session.Options.Dispatcher is { } dispatcher and not InlineDispatcher)
        {
            dispatcher.Post(() => handler.Invoke(_session, EventArgs.Empty));
        }
        else
        {
            handler.Invoke(_session, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Raises an <see cref="EventHandler{TEventArgs}"/> using <see cref="TransportOptions.Dispatcher"/> when configured.
    /// </summary>
    internal void Raise<TEventArgs>(EventHandler<TEventArgs>? handler, TEventArgs args)
    {
        if (handler is null)
        {
            return;
        }

        if (_session.Options.Dispatcher is { } dispatcher and not InlineDispatcher)
        {
            dispatcher.Post(() => handler.Invoke(_session, args));
        }
        else
        {
            handler.Invoke(_session, args);
        }
    }

    /// <summary>
    /// Raises <see cref="TransportSession.OnMessageReceived"/>, retaining <paramref name="lease"/> across thread dispatch if needed.
    /// </summary>
    internal void RaiseWithLease(EventHandler<IBufferLease>? handler, [Borrowed] IBufferLease lease)
    {
        if (handler is null)
        {
            return;
        }

        if (_session.Options.Dispatcher is { } dispatcher and not InlineDispatcher)
        {
            lease.Retain();
            try
            {
                dispatcher.Post(() =>
                {
                    try
                    {
                        handler.Invoke(_session, lease);
                    }
                    finally
                    {
                        lease.Dispose();
                    }
                });
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }
        else
        {
            handler.Invoke(_session, lease);
        }
    }

    /// <summary>
    /// Runs every handler subscribed to an <c>OnMessageAsync</c> event for <paramref name="lease"/>, on the dispatcher.
    /// The lease stays alive until the last handler's task has finished, and a handler's failure (thrown or faulted)
    /// is reported through <paramref name="onError"/> without stopping the other handlers.
    /// </summary>
    internal void RunAsyncHandlers(Func<ReadOnlyMemory<byte>, Task>? handler, [Borrowed] IBufferLease lease, EventHandler<Exception>? onError)
    {
        if (handler is null)
        {
            return;
        }

        lease.Retain();
        try
        {
            this.Post(() => this.InvokeEachHandler(handler, lease, onError));
        }
        catch
        {
            // The dispatcher refused the work item, so nothing will release the reference taken for it.
            lease.Dispose();
            throw;
        }
    }

    private void InvokeEachHandler(Func<ReadOnlyMemory<byte>, Task> handler, IBufferLease lease, EventHandler<Exception>? onError)
    {
        try
        {
            // Invoked one by one: invoking the multicast delegate returns only the last handler's task, so a slower
            // earlier handler would still be reading the buffer after it went back to the pool.
            foreach (Delegate subscriber in handler.GetInvocationList())
            {
                Task task;
                try
                {
                    task = ((Func<ReadOnlyMemory<byte>, Task>)subscriber)(lease.Memory);
                }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                {
                    this.Raise(onError, ex);
                    continue;
                }

                if (task.IsCompletedSuccessfully)
                {
                    continue;
                }

                lease.Retain();
                _ = task.ContinueWith(static (completed, state) =>
                {
                    (SessionEventDispatcher self, IBufferLease retained, EventHandler<Exception>? errorHandler) =
                        ((SessionEventDispatcher, IBufferLease, EventHandler<Exception>?))state!;
                    try
                    {
                        if (completed.Exception?.GetBaseException() is Exception ex)
                        {
                            self.Raise(errorHandler, ex);
                        }
                    }
                    finally
                    {
                        retained.Dispose();
                    }
                }, (this, lease, onError), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        finally
        {
            lease.Dispose();
        }
    }

    /// <summary>
    /// Invokes <paramref name="action"/> via <see cref="TransportOptions.Dispatcher"/> when a custom
    /// dispatcher is configured, or runs it inline otherwise.
    /// </summary>
    private void Post(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);

        if (_session.Options.Dispatcher is { } dispatcher and not InlineDispatcher)
        {
            dispatcher.Post(action);
        }
        else
        {
            action();
        }
    }
}
