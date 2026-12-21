// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Packets;

namespace Nalix.SDK.Transport.Extensions;

/// <summary>
/// Provides the client-side counterpart of a "header + N sub-streams" server response: one request
/// answered by a single header packet followed by one or more streams of item packets, all
/// correlated by the request's <c>SequenceId</c> — the shape a detail page uses when it needs one
/// summary object plus one or more related lists in a single round trip (an assessment with its
/// entries, an observation with its areas/next-steps/media, a support ticket with its messages).
/// </summary>
/// <remarks>
/// Before this existed, every such screen hand-rolled the same five steps: stamp a
/// <c>SequenceId</c>, open a <see cref="TaskCompletionSource{T}"/> per response type, subscribe them
/// all via <see cref="TransportSessionSubscriptions.On{TPacket}(ITransportSession, Action{TPacket}, bool)"/> before sending, apply one shared
/// timeout to every TCS, then await the header followed by each stream. Each copy risked a subtly
/// different mistake (a TCS built without
/// <see cref="TaskCreationOptions.RunContinuationsAsynchronously"/>, a timeout that only covered some
/// of the TCS's, a missed disposal of the subscription). This type is that boilerplate written once,
/// per arity — deliberately NOT collapsed into one reflection-driven core, since that would defeat
/// AOT/trimming on the WASM targets this SDK ships to.
/// </remarks>
public static class HeaderStreamExtensions
{
    /// <summary>
    /// Sends <paramref name="request"/> and awaits a header packet plus one correlated item stream.
    /// </summary>
    /// <typeparam name="THeader">The header/summary response type.</typeparam>
    /// <typeparam name="T1">The stream item type.</typeparam>
    /// <param name="client">The connected client session.</param>
    /// <param name="request">
    /// The request packet. Its <c>SequenceId</c> is stamped here if left at <c>0</c> — the caller
    /// never needs to mint one itself.
    /// </param>
    /// <param name="isItem1Valid">
    /// Returns <see langword="false"/> for a sentinel/empty item that must not be added to the
    /// result list (the shape servers use to signal "the stream had zero real rows" while still
    /// sending a terminator).
    /// </param>
    /// <param name="timeoutMs">
    /// How long the send may take, how long to wait for the header, and separately how long to wait for the
    /// stream to complete once it starts being awaited.
    /// </param>
    /// <param name="encrypt">Per-send encryption override, or <see langword="null"/> for the session default.</param>
    /// <param name="ct">Cancels the exchange.</param>
    /// <returns>The header packet and the accumulated, filtered stream items.</returns>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="client"/>, <paramref name="request"/>, or
    /// <paramref name="isItem1Valid"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="NetworkException">
    /// Thrown when the client is not connected, the send fails, or the session disconnects before the
    /// header and every stream have completed.
    /// </exception>
    /// <exception cref="TimeoutException">Thrown when the header or the stream does not complete in time.</exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="ct"/> is cancelled.</exception>
    public static async Task<(THeader Header, List<T1> Items1)> RequestWithStreamAsync<THeader, T1>(
        this ITransportSession client,
        IPacket request,
        Func<T1, bool> isItem1Valid,
        int timeoutMs = 15_000,
        bool? encrypt = null,
        CancellationToken ct = default)
        where THeader : class, IPacket, IPacketStaticOpcode
        where T1 : class, IPacket, IPacketStaticOpcode, IPacketStreamable
    {
        ArgumentNullException.ThrowIfNull(isItem1Valid);
        ushort seq = StampAndValidate(client, request, timeoutMs);

        TaskCompletionSource<THeader> headerTcs = NewTcs<THeader>();
        (TaskCompletionSource<List<T1>> tcs1, List<T1> buf1) = NewStreamTcs<T1>();

        using CompositeSubscription subs = client.Subscribe(
            client.On(MakeHeaderHandler(headerTcs, seq), disposeAfter: false),
            client.On(MakeItemHandler(buf1, tcs1, seq, isItem1Valid), disposeAfter: false));

        // A dropped session cannot deliver the rest of the reply: fail now, as RequestAsync and StreamAsync do,
        // instead of waiting out the timeout. The catch below then releases whatever already arrived.
        void OnDisconnected(object? sender, Exception ex)
        {
            NetworkException error = WrapDisconnect<THeader>(ex);
            _ = headerTcs.TrySetException(error);
            _ = tcs1.TrySetException(error);
        }

        client.OnDisconnected += OnDisconnected;
        subs.Add(new DelegateDisposable(() => client.OnDisconnected -= OnDisconnected));

        await SendOrFailAsync(client, request, encrypt, timeoutMs, ct, headerTcs, tcs1).ConfigureAwait(false);

        try
        {
            using CancellationTokenSource timeoutCts = new(TimeSpan.FromMilliseconds(timeoutMs));
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            THeader header = await AwaitOrTimeout(headerTcs.Task, linked.Token, timeoutCts, timeoutMs, typeof(THeader)).ConfigureAwait(false);
            List<T1> items1 = await AwaitOrTimeout(tcs1.Task, linked.Token, timeoutCts, timeoutMs, typeof(T1)).ConfigureAwait(false);

            return (header, items1);
        }
        catch
        {
            // The caller gets nothing on failure, so release what already arrived: the header and any
            // buffered items are pooled packets nobody else will dispose.
            subs.Dispose();
            DisposeHeader(headerTcs);
            DisposeItems(buf1);
            throw;
        }
    }

    /// <summary>
    /// Sends <paramref name="request"/> and awaits a header packet plus two correlated item streams.
    /// </summary>
    /// <remarks>See <see cref="RequestWithStreamAsync{THeader, T1}"/> for the full parameter contract.</remarks>
    public static async Task<(THeader Header, List<T1> Items1, List<T2> Items2)> RequestWithStreamAsync<THeader, T1, T2>(
        this ITransportSession client,
        IPacket request,
        Func<T1, bool> isItem1Valid,
        Func<T2, bool> isItem2Valid,
        int timeoutMs = 15_000,
        bool? encrypt = null,
        CancellationToken ct = default)
        where THeader : class, IPacket, IPacketStaticOpcode
        where T1 : class, IPacket, IPacketStaticOpcode, IPacketStreamable
        where T2 : class, IPacket, IPacketStaticOpcode, IPacketStreamable
    {
        ArgumentNullException.ThrowIfNull(isItem1Valid);
        ArgumentNullException.ThrowIfNull(isItem2Valid);
        ushort seq = StampAndValidate(client, request, timeoutMs);

        TaskCompletionSource<THeader> headerTcs = NewTcs<THeader>();
        (TaskCompletionSource<List<T1>> tcs1, List<T1> buf1) = NewStreamTcs<T1>();
        (TaskCompletionSource<List<T2>> tcs2, List<T2> buf2) = NewStreamTcs<T2>();

        using CompositeSubscription subs = client.Subscribe(
            client.On(MakeHeaderHandler(headerTcs, seq), disposeAfter: false),
            client.On(MakeItemHandler(buf1, tcs1, seq, isItem1Valid), disposeAfter: false),
            client.On(MakeItemHandler(buf2, tcs2, seq, isItem2Valid), disposeAfter: false));

        // A dropped session cannot deliver the rest of the reply: fail now, as RequestAsync and StreamAsync do,
        // instead of waiting out the timeout. The catch below then releases whatever already arrived.
        void OnDisconnected(object? sender, Exception ex)
        {
            NetworkException error = WrapDisconnect<THeader>(ex);
            _ = headerTcs.TrySetException(error);
            _ = tcs1.TrySetException(error);
            _ = tcs2.TrySetException(error);
        }

        client.OnDisconnected += OnDisconnected;
        subs.Add(new DelegateDisposable(() => client.OnDisconnected -= OnDisconnected));

        await SendOrFailAsync(client, request, encrypt, timeoutMs, ct, headerTcs, tcs1, tcs2).ConfigureAwait(false);

        try
        {
            using CancellationTokenSource timeoutCts = new(TimeSpan.FromMilliseconds(timeoutMs));
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            THeader header = await AwaitOrTimeout(headerTcs.Task, linked.Token, timeoutCts, timeoutMs, typeof(THeader)).ConfigureAwait(false);
            List<T1> items1 = await AwaitOrTimeout(tcs1.Task, linked.Token, timeoutCts, timeoutMs, typeof(T1)).ConfigureAwait(false);
            List<T2> items2 = await AwaitOrTimeout(tcs2.Task, linked.Token, timeoutCts, timeoutMs, typeof(T2)).ConfigureAwait(false);

            return (header, items1, items2);
        }
        catch
        {
            // The caller gets nothing on failure, so release what already arrived: the header and any
            // buffered items are pooled packets nobody else will dispose.
            subs.Dispose();
            DisposeHeader(headerTcs);
            DisposeItems(buf1);
            DisposeItems(buf2);
            throw;
        }
    }

    /// <summary>
    /// Sends <paramref name="request"/> and awaits a header packet plus three correlated item streams.
    /// </summary>
    /// <remarks>See <see cref="RequestWithStreamAsync{THeader, T1}"/> for the full parameter contract.</remarks>
    public static async Task<(THeader Header, List<T1> Items1, List<T2> Items2, List<T3> Items3)> RequestWithStreamAsync<THeader, T1, T2, T3>(
        this ITransportSession client,
        IPacket request,
        Func<T1, bool> isItem1Valid,
        Func<T2, bool> isItem2Valid,
        Func<T3, bool> isItem3Valid,
        int timeoutMs = 15_000,
        bool? encrypt = null,
        CancellationToken ct = default)
        where THeader : class, IPacket, IPacketStaticOpcode
        where T1 : class, IPacket, IPacketStaticOpcode, IPacketStreamable
        where T2 : class, IPacket, IPacketStaticOpcode, IPacketStreamable
        where T3 : class, IPacket, IPacketStaticOpcode, IPacketStreamable
    {
        ArgumentNullException.ThrowIfNull(isItem1Valid);
        ArgumentNullException.ThrowIfNull(isItem2Valid);
        ArgumentNullException.ThrowIfNull(isItem3Valid);
        ushort seq = StampAndValidate(client, request, timeoutMs);

        TaskCompletionSource<THeader> headerTcs = NewTcs<THeader>();
        (TaskCompletionSource<List<T1>> tcs1, List<T1> buf1) = NewStreamTcs<T1>();
        (TaskCompletionSource<List<T2>> tcs2, List<T2> buf2) = NewStreamTcs<T2>();
        (TaskCompletionSource<List<T3>> tcs3, List<T3> buf3) = NewStreamTcs<T3>();

        using CompositeSubscription subs = client.Subscribe(
            client.On(MakeHeaderHandler(headerTcs, seq), disposeAfter: false),
            client.On(MakeItemHandler(buf1, tcs1, seq, isItem1Valid), disposeAfter: false),
            client.On(MakeItemHandler(buf2, tcs2, seq, isItem2Valid), disposeAfter: false),
            client.On(MakeItemHandler(buf3, tcs3, seq, isItem3Valid), disposeAfter: false));

        // A dropped session cannot deliver the rest of the reply: fail now, as RequestAsync and StreamAsync do,
        // instead of waiting out the timeout. The catch below then releases whatever already arrived.
        void OnDisconnected(object? sender, Exception ex)
        {
            NetworkException error = WrapDisconnect<THeader>(ex);
            _ = headerTcs.TrySetException(error);
            _ = tcs1.TrySetException(error);
            _ = tcs2.TrySetException(error);
            _ = tcs3.TrySetException(error);
        }

        client.OnDisconnected += OnDisconnected;
        subs.Add(new DelegateDisposable(() => client.OnDisconnected -= OnDisconnected));

        await SendOrFailAsync(client, request, encrypt, timeoutMs, ct, headerTcs, tcs1, tcs2, tcs3).ConfigureAwait(false);

        try
        {
            using CancellationTokenSource timeoutCts = new(TimeSpan.FromMilliseconds(timeoutMs));
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            THeader header = await AwaitOrTimeout(headerTcs.Task, linked.Token, timeoutCts, timeoutMs, typeof(THeader)).ConfigureAwait(false);
            List<T1> items1 = await AwaitOrTimeout(tcs1.Task, linked.Token, timeoutCts, timeoutMs, typeof(T1)).ConfigureAwait(false);
            List<T2> items2 = await AwaitOrTimeout(tcs2.Task, linked.Token, timeoutCts, timeoutMs, typeof(T2)).ConfigureAwait(false);
            List<T3> items3 = await AwaitOrTimeout(tcs3.Task, linked.Token, timeoutCts, timeoutMs, typeof(T3)).ConfigureAwait(false);

            return (header, items1, items2, items3);
        }
        catch
        {
            // The caller gets nothing on failure, so release what already arrived: the header and any
            // buffered items are pooled packets nobody else will dispose.
            subs.Dispose();
            DisposeHeader(headerTcs);
            DisposeItems(buf1);
            DisposeItems(buf2);
            DisposeItems(buf3);
            throw;
        }
    }

    private static ushort StampAndValidate(ITransportSession client, IPacket request, int timeoutMs)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(request);

        if (timeoutMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(timeoutMs), timeoutMs, $"{nameof(timeoutMs)} must be > 0.");
        }

        if (!client.IsConnected)
        {
            throw new NetworkException("Client not connected.");
        }

        // Same reasoning as StreamExtensions.StreamAsync: stamp before latching the id we correlate
        // replies on, so a caller who leaves SequenceId at 0 does not silently wait forever for
        // replies that went out stamped with a different id by SendAsync.
        if (client is TransportSession session)
        {
            _ = session.StampSequenceIdForOperation(request);
        }

        return request.Header.SequenceId;
    }

    private static void DisposeHeader<THeader>(TaskCompletionSource<THeader> tcs)
    {
        if (tcs.Task.IsCompletedSuccessfully && tcs.Task.Result is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }

    private static void DisposeItems<T>(List<T> buffer)
    {
        for (int i = buffer.Count - 1; i >= 0; i--)
        {
            if (buffer[i] is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }

        buffer.Clear();
    }

    private static TaskCompletionSource<T> NewTcs<T>() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static (TaskCompletionSource<List<T>> Tcs, List<T> Buffer) NewStreamTcs<T>()
        => (NewTcs<List<T>>(), []);

    private static Action<THeader> MakeHeaderHandler<THeader>(TaskCompletionSource<THeader> tcs, ushort seq)
        where THeader : class, IPacket
        => header =>
        {
            if (header.Header.SequenceId == seq && tcs.TrySetResult(header))
            {
                return;
            }

            if (header is IDisposable disposable)
            {
                disposable.Dispose();
            }
        };

    private static Action<T> MakeItemHandler<T>(
        List<T> buffer, TaskCompletionSource<List<T>> tcs, ushort seq, Func<T, bool> isValid)
        where T : class, IPacket, IPacketStreamable
        => item =>
        {
            // Once the end-of-stream item has completed the list, the caller owns it: a late or
            // repeated item must not be appended to it.
            if (item.Header.SequenceId != seq || tcs.Task.IsCompleted)
            {
                if (item is IDisposable mismatched)
                {
                    mismatched.Dispose();
                }

                return;
            }

            bool endOfStream = item.IsEndOfStream;
            bool keep;
            try
            {
                keep = isValid(item);
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                // Fail the call now, as a throwing predicate does for a single response, instead of leaving it
                // to time out. The item never reaches the buffer, so release it here.
                if (item is IDisposable rejected)
                {
                    rejected.Dispose();
                }

                _ = tcs.TrySetException(ex);
                return;
            }

            if (keep)
            {
                buffer.Add(item);
            }
            else if (item is IDisposable filtered)
            {
                filtered.Dispose();
            }

            if (endOfStream)
            {
                _ = tcs.TrySetResult(buffer);
            }
        };

    /// <summary>
    /// Sends the request and, if the send itself fails, faults the header TCS and the stream TCS
    /// with the same wrapped exception instead of leaving them to hang until the caller's timeout —
    /// mirroring how <see cref="Internal.PacketAwaiter"/> handles a failed send phase for a single-response
    /// request. One statically-typed overload per arity, deliberately not unified via <c>object</c>
    /// or <c>dynamic</c>, which would defeat AOT/trimming on the WASM targets this SDK ships to.
    /// </summary>
    private static async Task SendOrFailAsync<THeader, T1>(
        ITransportSession client, IPacket request, bool? encrypt, int timeoutMs, CancellationToken ct,
        TaskCompletionSource<THeader> headerTcs, TaskCompletionSource<List<T1>> tcs1)
    {
        bool sent;
        try
        {
            sent = await SendWithinAsync(client, request, encrypt, timeoutMs, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The caller cancelled: surface the cancellation as documented, not as a send failure.
            _ = headerTcs.TrySetCanceled(ct);
            _ = tcs1.TrySetCanceled(ct);
            throw;
        }
        catch (Exception sendEx) when (ExceptionClassifier.IsNonFatal(sendEx))
        {
            NetworkException wrapped = WrapSendFailure<THeader>(sendEx);
            _ = headerTcs.TrySetException(wrapped);
            _ = tcs1.TrySetException(wrapped);
            throw wrapped;
        }

        if (!sent)
        {
            TimeoutException timeout = new($"No {typeof(THeader).Name} received within {timeoutMs} ms (send phase).");
            _ = headerTcs.TrySetException(timeout);
            _ = tcs1.TrySetException(timeout);
            throw timeout;
        }
    }

    private static async Task SendOrFailAsync<THeader, T1, T2>(
        ITransportSession client, IPacket request, bool? encrypt, int timeoutMs, CancellationToken ct,
        TaskCompletionSource<THeader> headerTcs, TaskCompletionSource<List<T1>> tcs1, TaskCompletionSource<List<T2>> tcs2)
    {
        bool sent;
        try
        {
            sent = await SendWithinAsync(client, request, encrypt, timeoutMs, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The caller cancelled: surface the cancellation as documented, not as a send failure.
            _ = headerTcs.TrySetCanceled(ct);
            _ = tcs1.TrySetCanceled(ct);
            _ = tcs2.TrySetCanceled(ct);
            throw;
        }
        catch (Exception sendEx) when (ExceptionClassifier.IsNonFatal(sendEx))
        {
            NetworkException wrapped = WrapSendFailure<THeader>(sendEx);
            _ = headerTcs.TrySetException(wrapped);
            _ = tcs1.TrySetException(wrapped);
            _ = tcs2.TrySetException(wrapped);
            throw wrapped;
        }

        if (!sent)
        {
            TimeoutException timeout = new($"No {typeof(THeader).Name} received within {timeoutMs} ms (send phase).");
            _ = headerTcs.TrySetException(timeout);
            _ = tcs1.TrySetException(timeout);
            _ = tcs2.TrySetException(timeout);
            throw timeout;
        }
    }

    private static async Task SendOrFailAsync<THeader, T1, T2, T3>(
        ITransportSession client, IPacket request, bool? encrypt, int timeoutMs, CancellationToken ct,
        TaskCompletionSource<THeader> headerTcs, TaskCompletionSource<List<T1>> tcs1,
        TaskCompletionSource<List<T2>> tcs2, TaskCompletionSource<List<T3>> tcs3)
    {
        bool sent;
        try
        {
            sent = await SendWithinAsync(client, request, encrypt, timeoutMs, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The caller cancelled: surface the cancellation as documented, not as a send failure.
            _ = headerTcs.TrySetCanceled(ct);
            _ = tcs1.TrySetCanceled(ct);
            _ = tcs2.TrySetCanceled(ct);
            _ = tcs3.TrySetCanceled(ct);
            throw;
        }
        catch (Exception sendEx) when (ExceptionClassifier.IsNonFatal(sendEx))
        {
            NetworkException wrapped = WrapSendFailure<THeader>(sendEx);
            _ = headerTcs.TrySetException(wrapped);
            _ = tcs1.TrySetException(wrapped);
            _ = tcs2.TrySetException(wrapped);
            _ = tcs3.TrySetException(wrapped);
            throw wrapped;
        }

        if (!sent)
        {
            TimeoutException timeout = new($"No {typeof(THeader).Name} received within {timeoutMs} ms (send phase).");
            _ = headerTcs.TrySetException(timeout);
            _ = tcs1.TrySetException(timeout);
            _ = tcs2.TrySetException(timeout);
            _ = tcs3.TrySetException(timeout);
            throw timeout;
        }
    }

    /// <summary>
    /// Sends the request, giving the send itself at most <paramref name="timeoutMs"/>: a send stuck behind a full
    /// socket buffer (a peer that stopped reading) must not hang the exchange, which the header and stream timeouts
    /// only start counting once the send has finished. Mirrors the send phase of <see cref="Internal.PacketAwaiter"/>.
    /// </summary>
    /// <returns><see langword="false"/> when the send did not finish in time; it is then left running.</returns>
    private static async Task<bool> SendWithinAsync(ITransportSession client, IPacket request, bool? encrypt, int timeoutMs, CancellationToken ct)
    {
        Task send = client.SendAsync(request, encrypt, ct);
        try
        {
            await send.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), ct).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException) when (!send.IsCompleted)
        {
            // Observe the abandoned send's outcome so a later fault is not unobserved.
            _ = send.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return false;
        }
    }

    private static NetworkException WrapSendFailure<THeader>(Exception sendEx) => sendEx is InvalidOperationException
        ? new NetworkException($"Disconnected while sending {typeof(THeader).Name}.", sendEx)
        : new NetworkException($"Failed to send {typeof(THeader).Name} request.", sendEx);

    private static NetworkException WrapDisconnect<THeader>(Exception? error) => new(
        $"Disconnected while waiting for {typeof(THeader).Name}.",
        error ?? new InvalidOperationException("The transport session was disconnected."));

    private static async Task<T> AwaitOrTimeout<T>(
        Task<T> task, CancellationToken linked, CancellationTokenSource timeout, int timeoutMs, Type responseType)
    {
        // The header and each stream get their own timeoutMs budget, counted from the moment that response
        // starts being awaited: restart the timer instead of letting the header's wait eat into the stream's.
        timeout.CancelAfter(timeoutMs);

        try
        {
            return await task.WaitAsync(linked).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException($"No {responseType.Name} received within {timeoutMs} ms.");
        }
    }
}
