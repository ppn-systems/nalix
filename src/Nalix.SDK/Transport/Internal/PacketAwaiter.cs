// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Packets;

namespace Nalix.SDK.Transport.Internal;

/// <summary>
/// Internal helper that encapsulates the recurring boilerplate shared by all
/// "subscribe -> await matching packet -> timeout -> unsubscribe" operations.
/// </summary>
internal static class PacketAwaiter
{
    /// <summary>
    /// Subscribes for a matching packet, invokes <paramref name="sendAsync"/>,
    /// and waits until the first packet of type <typeparamref name="TPkt"/> that
    /// satisfies <paramref name="predicate"/> arrives — or the operation times out / is canceled.
    /// </summary>
    /// <typeparam name="TPkt"></typeparam>
    /// <param name="client"></param>
    /// <param name="predicate"></param>
    /// <param name="timeoutMs"></param>
    /// <param name="sendAsync"></param>
    /// <param name="ct"></param>
    /// <param name="expectedSequenceId">When non-zero, frames whose header carries another SequenceId are skipped before deserialization.</param>
    /// <param name="failOnDirective">When <see langword="true"/>, a FAIL directive for the request's sequence id fails the wait with <see cref="Nalix.SDK.Options.RequestRejectedException"/>.</param>
    /// <param name="rejectSequenceId">The sequence id a rejecting directive must carry (delegate overload only; the request overload reads it from the stamped request).</param>
    /// <param name="requestOpCode">The opcode a rejecting directive may name in <c>Arg0</c> (delegate overload only).</param>
    /// <exception cref="ArgumentOutOfRangeException"></exception>
    /// <exception cref="TimeoutException"></exception>
    /// <exception cref="OperationCanceledException"></exception>
    public static ValueTask<TPkt> AwaitAsync<TPkt>(
        ITransportSession client, Func<TPkt, bool> predicate,
        int timeoutMs, Func<CancellationToken, Task> sendAsync, CancellationToken ct, ushort expectedSequenceId = 0, bool failOnDirective = false, ushort rejectSequenceId = 0, ushort requestOpCode = 0)
        where TPkt : class, IPacket, IPacketStaticOpcode
    {
        ArgumentNullException.ThrowIfNull(sendAsync);

        return CoreAsync(client, predicate, timeoutMs, request: null, encrypt: null, sendAsync, ct, expectedSequenceId, failOnDirective ? rejectSequenceId : (ushort)0, requestOpCode);
    }

    /// <summary>
    /// Subscribes for a matching packet, sends <paramref name="request"/>, and waits for the
    /// response — the same exchange as the delegate-based overload, without the caller having to
    /// build a send closure.
    /// </summary>
    /// <typeparam name="TPkt">The response packet type.</typeparam>
    /// <param name="client">The session to send on and listen to.</param>
    /// <param name="predicate">Decides whether an arriving packet is the response.</param>
    /// <param name="timeoutMs">How long to wait; 0 means forever.</param>
    /// <param name="request">The packet to send once the subscription is in place.</param>
    /// <param name="encrypt">Per-send encryption override, or <see langword="null"/> for the session default.</param>
    /// <param name="ct">Cancels the exchange.</param>
    /// <param name="expectedSequenceId">When non-zero, frames whose header carries another SequenceId are skipped before deserialization.</param>
    /// <param name="failOnDirective">When <see langword="true"/>, a FAIL directive for the request's sequence id fails the wait with <see cref="Nalix.SDK.Options.RequestRejectedException"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="timeoutMs"/> is negative.</exception>
    /// <exception cref="TimeoutException">Thrown when no matching packet arrives in time.</exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="ct"/> is cancelled.</exception>
    public static ValueTask<TPkt> AwaitAsync<TPkt>(
        ITransportSession client, Func<TPkt, bool> predicate,
        int timeoutMs, IPacket request, bool? encrypt, CancellationToken ct, ushort expectedSequenceId = 0, bool failOnDirective = false)
        where TPkt : class, IPacket, IPacketStaticOpcode
    {
        ArgumentNullException.ThrowIfNull(request);

        return CoreAsync(client, predicate, timeoutMs, request, encrypt, sendAsync: null, ct, expectedSequenceId,
            failOnDirective ? request.Header.SequenceId : (ushort)0, request.Header.OpCode);
    }

    [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))]
    private static async ValueTask<TPkt> CoreAsync<TPkt>(
        ITransportSession client, Func<TPkt, bool> predicate, int timeoutMs,
        IPacket? request, bool? encrypt, Func<CancellationToken, Task>? sendAsync, CancellationToken ct, ushort expectedSequenceId, ushort rejectSequenceId, ushort requestOpCode)
        where TPkt : class, IPacket, IPacketStaticOpcode
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(predicate);

        if (timeoutMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(timeoutMs), "timeoutMs must be >= 0 (0 = infinite)");
        }

        bool wasAwaited = false;
        PendingRequest<TPkt> pending = PendingRequest<TPkt>.Rent(client, predicate, expectedSequenceId, rejectSequenceId, requestOpCode);
        pending.Subscribe();

        long started = Stopwatch.GetTimestamp();

        try
        {
            try
            {
                Task send = sendAsync is not null
                    ? sendAsync(ct)
                    : request is not null
                        ? client.SendAsync(request, encrypt, ct)
                        : Task.CompletedTask;

                if (timeoutMs > 0 && !send.IsCompleted)
                {
                    // The timeout covers the whole exchange, sending included: a send stuck behind a full socket
                    // buffer (a peer that stopped reading) must not hang the request, a ping or the keep-alive.
                    try
                    {
                        await send.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), ct).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        ObserveAbandoned(send);
                        throw new TimeoutException($"No {typeof(TPkt).Name} received within {timeoutMs} ms (send phase).");
                    }
                }
                else
                {
                    await send.ConfigureAwait(false);
                }
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"No {typeof(TPkt).Name} received within {timeoutMs} ms (send phase).");
            }
            catch (TimeoutException)
            {
                throw;
            }
            catch (Exception sendEx) when (ExceptionClassifier.IsNonFatal(sendEx))
            {
                if (sendEx is InvalidOperationException)
                {
                    NetworkException wrapped = new(
                        $"Disconnected while sending {typeof(TPkt).Name}.", sendEx);

                    pending.TrySetException(wrapped);
                    throw wrapped;
                }

                pending.TrySetException(sendEx);
                throw;
            }

            // Wait only for the time the send left over, so the call as a whole stays within timeoutMs.
            int waitMs = timeoutMs;
            if (timeoutMs > 0)
            {
                long elapsedMs = (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (elapsedMs >= timeoutMs)
                {
                    throw new TimeoutException($"No {typeof(TPkt).Name} received within {timeoutMs} ms (send phase).");
                }

                waitMs = timeoutMs - (int)elapsedMs;
            }

            wasAwaited = true;
            return await pending.WaitAsync(waitMs, ct).ConfigureAwait(false);
        }
        finally
        {
            pending.Return(wasAwaited);
        }
    }

    /// <summary>Reads the outcome of a send that is left running, so that a later fault is not an unobserved one.</summary>
    internal static void ObserveAbandoned(Task send)
        => _ = send.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}
