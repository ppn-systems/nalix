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

    // Null when handlers run on the calling thread. Nothing on that path may capture: it is taken for every frame.
    private IThreadDispatcher? Target => _session.Options.Dispatcher is { } dispatcher and not InlineDispatcher ? dispatcher : null;

    // The lambdas are in methods of their own: the compiler creates the object for captured variables on entry to the
    // method that declares them, whether or not the lambda is reached.

    /// <summary>
    /// Raises an <see cref="EventHandler"/> using <see cref="TransportOptions.Dispatcher"/> when configured.
    /// </summary>
    internal void Raise(EventHandler? handler)
    {
        if (handler is null)
        {
            return;
        }

        if (this.Target is { } dispatcher)
        {
            this.Post(dispatcher, handler);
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

        if (this.Target is { } dispatcher)
        {
            this.Post(dispatcher, handler, args);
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

        if (this.Target is { } dispatcher)
        {
            new PostedRaise(_session, handler).Post(dispatcher, lease);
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

        if (this.Target is { } dispatcher)
        {
            new PostedHandlers(this, handler, onError).Post(dispatcher, lease);
        }
        else
        {
            // The caller holds its reference until this returns; only an unfinished task needs one of its own.
            this.InvokeEachHandler(handler, lease, onError);
        }
    }

    private void Post(IThreadDispatcher dispatcher, EventHandler handler)
        => dispatcher.Post(() => handler.Invoke(_session, EventArgs.Empty));

    private void Post<TEventArgs>(IThreadDispatcher dispatcher, EventHandler<TEventArgs> handler, TEventArgs args)
        => dispatcher.Post(() => handler.Invoke(_session, args));

    private void InvokeEachHandler(Func<ReadOnlyMemory<byte>, Task> handler, [Borrowed] IBufferLease lease, EventHandler<Exception>? onError)
    {
        // Invoked one by one: invoking the multicast delegate returns only the last handler's task, so a slower
        // earlier handler would still be reading the buffer after it went back to the pool.
        foreach (Func<ReadOnlyMemory<byte>, Task> subscriber in Delegate.EnumerateInvocationList(handler))
        {
            Task task;
            try
            {
                task = subscriber(lease.Memory);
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

    /// <summary>
    /// A message posted to the dispatcher: holds a reference to its lease until it has run. It is the only object
    /// a posted message needs besides the delegate, which closures would make two of each.
    /// </summary>
    private abstract class PostedMessage
    {
        // Null once the work has started or was refused: the reference is then gone, and a dispatcher that still
        // runs the item (again) finds nothing to do.
        private IBufferLease? _lease;

        internal void Post(IThreadDispatcher dispatcher, [Borrowed] IBufferLease lease)
        {
            lease.Retain();
            _lease = lease;
            try
            {
                dispatcher.Post(this.Run);
            }
            catch when (_lease is { } refused)
            {
                // The dispatcher refused the work item, so nothing will release the reference taken for it. An
                // exception from work that did run (a dispatcher that runs it inside Post) has released it already.
                _lease = null;
                refused.Dispose();
                throw;
            }
        }

        protected abstract void Invoke([Borrowed] IBufferLease lease);

        private void Run()
        {
            if (_lease is not { } lease)
            {
                return;
            }

            _lease = null;
            try
            {
                this.Invoke(lease);
            }
            finally
            {
                lease.Dispose();
            }
        }
    }

    private sealed class PostedRaise(TransportSession session, EventHandler<IBufferLease> handler) : PostedMessage
    {
        protected override void Invoke([Borrowed] IBufferLease lease) => handler.Invoke(session, lease);
    }

    private sealed class PostedHandlers(SessionEventDispatcher owner, Func<ReadOnlyMemory<byte>, Task> handler, EventHandler<Exception>? onError)
        : PostedMessage
    {
        protected override void Invoke([Borrowed] IBufferLease lease) => owner.InvokeEachHandler(handler, lease, onError);
    }
}
