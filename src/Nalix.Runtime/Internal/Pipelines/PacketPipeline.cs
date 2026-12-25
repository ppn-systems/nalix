// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Codec.Transforms;
using Nalix.Environment.Memory;

namespace Nalix.Runtime.Internal.Pipelines;

/// <summary>
/// Shared zero-allocation helpers for serializing and framing packets.
/// Used by both PacketSender (unicast) and ConnectionHubExtensions (broadcast/multicast).
/// </summary>
internal static class PacketPipeline
{
    /// <summary>
    /// Serializes a packet into a pooled BufferLease.
    /// The caller owns the returned lease and must dispose it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static BufferLease Serialize(IPacket packet, bool zeroOnDispose = false)
    {
        int packetLength = packet.Length;
        // Reserve transport headroom so the stream transport can prepend its length header in place.
        // [SECURITY] Callers pass zeroOnDispose when the frame will be encrypted: the pool does not
        // clear arrays on return, so the plaintext must be scrubbed by its owner even if the send
        // bails out before FramePipeline.ProcessOutbound runs (cancellation, sequence overflow).
        BufferLease lease = BufferLease.Rent(packetLength, zeroOnDispose, BufferLease.TransportHeadroom);
        try
        {
            int written = packet.Serialize(lease.SpanFull);
            lease.CommitLength(written);
            return lease;
        }
        catch
        {
            // The caller never receives a lease that failed to serialize, so release it here: otherwise its array
            // never goes back to the pool, and a zeroOnDispose lease keeps the bytes written before the failure.
            lease.Dispose();
            throw;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static BufferLease CloneWithHeadroom(ReadOnlySpan<byte> source, bool zeroOnDispose)
    {
        BufferLease lease = BufferLease.Rent(source.Length, zeroOnDispose, BufferLease.TransportHeadroom);
        source.CopyTo(lease.SpanFull);
        lease.CommitLength(source.Length);
        return lease;
    }

    /// <summary>
    /// [SECURITY] Refuses to encrypt for a connection that has no session key (it has not finished the handshake, or
    /// it was disposed): the frame would be sealed under the all-zero key, which anyone can open.
    /// </summary>
    /// <exception cref="CipherException">The frame must be encrypted and the open connection has no session key.</exception>
    /// <exception cref="ObjectDisposedException">The key is missing because the connection has closed.</exception>
    private static void ThrowIfNoSessionKey(IConnection connection, bool needEncrypt)
    {
        if (needEncrypt && connection.Secret.IsZero)
        {
            // Closing clears the key: that send ends like one without encryption on a closed connection.
            ObjectDisposedException.ThrowIf(connection.IsDisposed, connection);
            throw new CipherException("The connection has no session key; complete the handshake before sending encrypted frames.");
        }
    }

    /// <summary>
    /// Applies FramePipeline.ProcessOutbound + UDP signing (if applicable) per-connection,
    /// then sends via the specified transport.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ValueTask ProcessAndSendAsync(
        IConnection connection, IConnection.ITransport transport, [Borrowed] IBufferLease rawLease,
        bool needEncrypt, bool enableCompress, int minSizeToCompress, CancellationToken ct, bool cloneLease = true)
    {
        ValueTask<IAsyncDisposable> lockVt = transport.AcquireSendLockAsync(ct);
        if (lockVt.IsCompletedSuccessfully)
        {
            return EXECUTE_WITH_LOCK(connection, transport, rawLease, lockVt.Result, needEncrypt, enableCompress, minSizeToCompress, ct, cloneLease);
        }

        return AWAIT_LOCK_AND_SEND_ASYNC(lockVt, connection, transport, rawLease, needEncrypt, enableCompress, minSizeToCompress, ct, cloneLease);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ValueTask EXECUTE_WITH_LOCK(
        IConnection connection, IConnection.ITransport transport, [Borrowed] IBufferLease rawLease,
        IAsyncDisposable sendScope, bool needEncrypt, bool enableCompress, int minSizeToCompress, CancellationToken ct, bool cloneLease)
    {
        BufferLease workingLease = cloneLease ? CloneWithHeadroom(rawLease.Span, needEncrypt) : (BufferLease)rawLease;
        IBufferLease current = workingLease;
        bool completed = false;

        try
        {
            ThrowIfNoSessionKey(connection, needEncrypt);

            if (needEncrypt && transport.SendSequence.IsApproachingOverflow())
            {
                connection.Disconnect("Send sequence counter approaching overflow; reconnect required.");
                completed = true;
                return DISPOSE_AND_RETURN(sendScope, current, workingLease, cloneLease);
            }

            uint? sequenceToUse = needEncrypt ? transport.NextSendSequence() : null;

            FramePipeline.ProcessOutbound(
                ref current,
                enableCompress,
                minSizeToCompress,
                needEncrypt,
                connection.Secret.AsSpan(),
                sequenceToUse,
                connection.Algorithm);

            ValueTask sendVt = transport.SendAsyncCore(current, ct);

            if (sendVt.IsCompletedSuccessfully)
            {
                completed = true;
                return DISPOSE_AND_RETURN(sendScope, current, workingLease, cloneLease);
            }

            completed = true;
            return AWAIT_SEND_AND_CLEANUP_ASYNC(sendVt, sendScope, current, workingLease, cloneLease);
        }
        finally
        {
            if (!completed)
            {
                if (current != workingLease)
                {
                    current.Dispose();
                }
                if (cloneLease)
                {
                    workingLease.Dispose();
                }

                ValueTask disp = sendScope.DisposeAsync();
#pragma warning disable CA1849 // Synchronous rollback path
                if (disp.IsCompletedSuccessfully)
                {
                    disp.GetAwaiter().GetResult();
                }
                else
                {
                    disp.AsTask().GetAwaiter().GetResult();
                }
#pragma warning restore CA1849
            }
        }

        static ValueTask DISPOSE_AND_RETURN(IAsyncDisposable scope, IBufferLease cur, BufferLease work, bool clone)
        {
            if (cur != work)
            {
                cur.Dispose();
            }
            if (clone)
            {
                work.Dispose();
            }

            ValueTask disp = scope.DisposeAsync();
            if (disp.IsCompletedSuccessfully)
            {
                return default;
            }

            return AWAIT_DISPOSE_ASYNC(disp);
        }

        static async ValueTask AWAIT_DISPOSE_ASYNC(ValueTask disp) => await disp.ConfigureAwait(false);
    }

    private static async ValueTask AWAIT_LOCK_AND_SEND_ASYNC(
        ValueTask<IAsyncDisposable> lockVt,
        IConnection connection, IConnection.ITransport transport, [Borrowed] IBufferLease rawLease,
        bool needEncrypt, bool enableCompress, int minSizeToCompress, CancellationToken ct, bool cloneLease)
    {
        IAsyncDisposable sendScope = await lockVt.ConfigureAwait(false);
        await EXECUTE_WITH_LOCK(connection, transport, rawLease, sendScope, needEncrypt, enableCompress, minSizeToCompress, ct, cloneLease).ConfigureAwait(false);
    }

    private static async ValueTask AWAIT_SEND_AND_CLEANUP_ASYNC(
        ValueTask sendVt, IAsyncDisposable sendScope, IBufferLease current, BufferLease workingLease, bool cloneLease)
    {
        try
        {
            await sendVt.ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await sendScope.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                if (current != workingLease)
                {
                    current.Dispose();
                }
                if (cloneLease)
                {
                    workingLease.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// Batch form of <see cref="ProcessAndSendAsync"/>: holds the send lock once, reserves a sequence and
    /// transforms every frame in order, then hands the whole batch to the transport so it can coalesce the writes.
    /// Takes ownership of <paramref name="frames"/> (rented from <see cref="ArrayPool{T}.Shared"/>) and of the
    /// first <paramref name="count"/> leases in it.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal static async ValueTask ProcessAndSendBatchAsync(
        IConnection connection, IConnection.ITransport transport, IBufferLease[] frames, int count,
        bool needEncrypt, bool enableCompress, int minSizeToCompress, CancellationToken ct)
    {
        try
        {
            IAsyncDisposable sendScope = await transport.AcquireSendLockAsync(ct).ConfigureAwait(false);
            try
            {
                await TransformAndSendLockedAsync(
                    connection, transport, frames, count, needEncrypt, enableCompress, minSizeToCompress, ct).ConfigureAwait(false);
            }
            finally
            {
                await sendScope.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            for (int i = 0; i < count; i++)
            {
                frames[i].Dispose();
            }

            ArrayPool<IBufferLease>.Shared.Return(frames, clearArray: true);
        }
    }

    /// <summary>
    /// Reserves a sequence for each of the first <paramref name="count"/> leases, transforms them in order and hands them
    /// to the transport as one batch. The caller holds the send lock and keeps ownership of <paramref name="frames"/>;
    /// a transformed frame takes the place of its original, which is released.
    /// </summary>
    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder))]
    internal static async ValueTask TransformAndSendLockedAsync(
        IConnection connection, IConnection.ITransport transport, IBufferLease[] frames, int count,
        bool needEncrypt, bool enableCompress, int minSizeToCompress, CancellationToken ct)
    {
        int prepared = 0;
        ExceptionDispatchInfo? failure = null;

        try
        {
            for (; prepared < count; prepared++)
            {
                ThrowIfNoSessionKey(connection, needEncrypt);

                if (needEncrypt && transport.SendSequence.IsApproachingOverflow())
                {
                    connection.Disconnect("Send sequence counter approaching overflow; reconnect required.");
                    break;
                }

                uint? sequenceToUse = needEncrypt ? transport.NextSendSequence() : null;

                IBufferLease original = frames[prepared];
                IBufferLease current = original;

                FramePipeline.ProcessOutbound(
                    ref current,
                    enableCompress,
                    minSizeToCompress,
                    needEncrypt,
                    connection.Secret.AsSpan(),
                    sequenceToUse,
                    connection.Algorithm);

                if (!ReferenceEquals(current, original))
                {
                    frames[prepared] = current;
                    original.Dispose();
                }
            }
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            // Frames before the failing one already hold reserved sequences: send them, as a
            // loop of single sends would have, then surface the failure.
            failure = ExceptionDispatchInfo.Capture(ex);
        }

        if (prepared > 0)
        {
            await transport.SendAsyncCore(new ReadOnlyMemory<IBufferLease>(frames, 0, prepared), ct).ConfigureAwait(false);
        }

        failure?.Throw();
    }
}
