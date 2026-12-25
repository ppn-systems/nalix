// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.SDK.Options;
using Nalix.SDK.Transport.Internal;

namespace Nalix.SDK.Transport.Extensions;

/// <summary>
/// Provides the client-side counterpart of a "header + N sub-streams" server response: one request
/// answered by a single header packet followed by one or more streams of item packets, all
/// correlated by the request's <c>SequenceId</c> — the shape a detail page uses when it needs one
/// summary object plus one or more related lists in a single round trip (an assessment with its
/// entries, an observation with its areas/next-steps/media, a support ticket with its messages).
/// </summary>
/// <remarks>
/// A frame may belong to more than one part: when the header and the items, or two streams, are of the same type, each
/// gets a packet of its own. A call that fails releases everything that had arrived.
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
    /// <exception cref="RequestRejectedException">
    /// Thrown when the server refuses the request with a <c>FAIL</c> or <c>TIMEOUT</c> directive, before its answer or in
    /// the middle of it. What had arrived by then is released, and the attempt is not repeated.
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

        HeaderPart<THeader> header = new();
        StreamPart<T1> stream1 = new(isItem1Valid);
        await ExchangeAsync(client, request, seq, timeoutMs, encrypt, ct, header, stream1).ConfigureAwait(false);
        return (header.Header, stream1.Items);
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

        HeaderPart<THeader> header = new();
        StreamPart<T1> stream1 = new(isItem1Valid);
        StreamPart<T2> stream2 = new(isItem2Valid);
        await ExchangeAsync(client, request, seq, timeoutMs, encrypt, ct, header, stream1, stream2).ConfigureAwait(false);
        return (header.Header, stream1.Items, stream2.Items);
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

        HeaderPart<THeader> header = new();
        StreamPart<T1> stream1 = new(isItem1Valid);
        StreamPart<T2> stream2 = new(isItem2Valid);
        StreamPart<T3> stream3 = new(isItem3Valid);
        await ExchangeAsync(client, request, seq, timeoutMs, encrypt, ct, header, stream1, stream2, stream3).ConfigureAwait(false);
        return (header.Header, stream1.Items, stream2.Items, stream3.Items);
    }

    /// <summary>Sends the request and waits until every part of the reply has arrived.</summary>
    /// <param name="client">The connected client session.</param>
    /// <param name="request">The request packet.</param>
    /// <param name="seq">The sequence id of the request.</param>
    /// <param name="timeoutMs">How long the send may take, and again how long each part may take once it is waited for.</param>
    /// <param name="encrypt">Per-send encryption override.</param>
    /// <param name="ct">Cancels the exchange.</param>
    /// <param name="parts">The parts, in the order they are waited for.</param>
    private static async Task ExchangeAsync(
        ITransportSession client, IPacket request, ushort seq, int timeoutMs, bool? encrypt, CancellationToken ct, params ReplyPart[] parts)
    {
        using ReplyReceiver receiver = new(client, seq, request.Header.OpCode, parts);
        try
        {
            await SendAsync(client, request, timeoutMs, encrypt, parts[0].Name, ct).ConfigureAwait(false);
            foreach (ReplyPart part in parts)
            {
                await WaitAsync(part, timeoutMs, ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // The caller gets nothing on failure, and nobody else would release the pooled packets that arrived.
            receiver.Release();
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
        return client.PrepareSequenceId(request);
    }

    /// <summary>
    /// Sends the request, giving the send itself at most <paramref name="timeoutMs"/>: a send stuck behind a full
    /// socket buffer (a peer that stopped reading) must not hang the exchange. Mirrors the send phase of
    /// <see cref="PacketAwaiter"/>.
    /// </summary>
    private static async Task SendAsync(
        ITransportSession client, IPacket request, int timeoutMs, bool? encrypt, string awaited, CancellationToken ct)
    {
        Task send = Task.CompletedTask;
        try
        {
            send = client.SendAsync(request, encrypt, ct);
            await send.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            bool abandoned = !send.IsCompleted;
            PacketAwaiter.ObserveAbandoned(send);
            if (ex is OperationCanceledException && ct.IsCancellationRequested)
            {
                throw; // The caller cancelled: surface the cancellation as documented, not as a send failure.
            }

            throw ex switch
            {
                TimeoutException when abandoned => new TimeoutException($"No {awaited} received within {timeoutMs} ms (send phase)."),
                InvalidOperationException => new NetworkException($"Disconnected while sending {awaited}.", ex),
                _ => new NetworkException($"Failed to send {awaited} request.", ex)
            };
        }
    }

    /// <summary>Waits for the end of <paramref name="part"/>, which has the whole of <paramref name="timeoutMs"/> to itself.</summary>
    private static async Task WaitAsync(ReplyPart part, int timeoutMs, CancellationToken ct)
    {
        try
        {
            await part.End.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs), ct).ConfigureAwait(false);
        }
        catch (TimeoutException ex) when (!ReferenceEquals(ex, part.End.Exception?.InnerException))
        {
            throw new TimeoutException($"No {part.Name} received within {timeoutMs} ms.");
        }
    }
}
