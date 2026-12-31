// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking;
using Nalix.Environment.Configuration;
using Nalix.Runtime.Options;

namespace Nalix.Runtime.Internal.Pipelines;

/// <summary>
/// The broadcast packets waiting to be sent to one stream connection. A broadcast only hands its frame over here, so
/// a peer that stops reading delays its own packets and not those of the other receivers.
/// </summary>
/// <remarks>
/// At most one drain runs per connection. It takes the send lock on the caller's thread and keeps it until the queue is
/// empty: a unicast send issued after a broadcast still reaches the peer after it. The frame is written on that thread
/// too, before the broadcast returns, unless broadcasts to this connection overlapped just before: then the write is
/// left to the thread pool, so that the frames of the others join it in one socket write.
/// </remarks>
internal sealed class BroadcastOutbox(IConnection connection, BroadcastOptions options)
{
    private const int MaxBatchFrames = 64;

    /// <summary>Every frame of a batch is copied or encrypted for its connection, so a batch is bounded in bytes too.</summary>
    private const int MaxBatchBytes = 64 * 1024;

    private static readonly BroadcastOptions s_options = ConfigurationManager.Instance.Get<BroadcastOptions>();

    /// <summary>
    /// Keyed by the connection object, not kept in its attributes: the attribute map is pooled, so a broadcast racing
    /// with a close could find the outbox of the connection that rented the map next.
    /// </summary>
    private static readonly ConditionalWeakTable<IConnection, BroadcastOutbox> s_outboxes = new();

    private readonly IConnection _connection = connection;
    private readonly BroadcastOptions _options = options;
    private readonly Lock _sync = new();
    private readonly Queue<Entry> _pending = new();

    private TaskCompletionSource? _room;

    /// <summary>When the queue last became full. Only read while it is full, so it needs no reset once there is room.</summary>
    private long _fullSinceTimestamp;
    private long _overlapTimestamp;
    private bool _draining;
    private bool _closed;

    static BroadcastOutbox() => s_options.Validate();

    /// <summary>Gets the outbox of a connection, creating it on first use.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static BroadcastOutbox For(IConnection connection)
        => s_outboxes.GetValue(connection, static key => new BroadcastOutbox(key, s_options));

    /// <summary>Gets how long after two broadcasts overlapped the next ones are expected to overlap as well.</summary>
    internal TimeSpan OverlapWindow { get; init; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Gets the clock that <see cref="BroadcastOptions.SlowConsumerGraceMs"/> is measured with.</summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    /// <summary>Gets the number of packets waiting, without the batch being written.</summary>
    internal int PendingCount
    {
        get
        {
            lock (_sync)
            {
                return _pending.Count;
            }
        }
    }

    /// <summary>
    /// Queues a frame for the connection. Completes at once unless the queue is full; then it waits for room, and
    /// disconnects the connection when it does not catch up within <see cref="BroadcastOptions.SlowConsumerGraceMs"/>.
    /// </summary>
    /// <param name="rawLease">The frame shared by every receiver; retained here until it was sent.</param>
    /// <param name="needEncrypt">Whether the frame is sealed with the key of the connection.</param>
    /// <param name="enableCompress">Whether the frame may still be compressed.</param>
    /// <param name="minSizeToCompress">The smallest payload worth compressing.</param>
    /// <param name="cancellationToken">Cancels the wait for room. A queued frame is sent regardless.</param>
    internal ValueTask EnqueueAsync([Borrowed] IBufferLease rawLease, bool needEncrypt, bool enableCompress, int minSizeToCompress, CancellationToken cancellationToken)
    {
        Entry entry = new(rawLease, needEncrypt, enableCompress, minSizeToCompress);
        return this.TryEnqueue(entry, out Task? room, out int remainingMs)
            ? default
            : this.EnqueueWhenRoomAsync(entry, room, remainingMs, cancellationToken);
    }

    /// <summary>Continues after a first <see cref="TryEnqueue"/> was refused, with what that attempt returned.</summary>
    private async ValueTask EnqueueWhenRoomAsync(Entry entry, Task? room, int remainingMs, CancellationToken cancellationToken)
    {
        do
        {
            if (room is null)
            {
                this.DisconnectSlowConsumer();
                return;
            }

            try
            {
                await room.WaitAsync(TimeSpan.FromMilliseconds(remainingMs), cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // The next attempt sees that the grace period is over, unless the connection caught up meanwhile.
            }
        }
        while (!this.TryEnqueue(entry, out room, out remainingMs));
    }

    /// <summary>
    /// Queues the entry, or tells how long to wait for room. Returns <see langword="false"/> without a
    /// <paramref name="room"/> to wait for when the grace period is over: this caller then has to disconnect.
    /// </summary>
    private bool TryEnqueue(Entry entry, out Task? room, out int remainingMs)
    {
        bool startDrain;
        bool deferred = false;
        room = null;
        remainingMs = 0;

        lock (_sync)
        {
            if (_closed)
            {
                // Being disconnected: nothing more is sent to it.
                return true;
            }

            if (_pending.Count >= _options.MaxPendingPackets)
            {
                long fullMs = (long)this.Clock.GetElapsedTime(_fullSinceTimestamp).TotalMilliseconds;
                if (fullMs >= _options.SlowConsumerGraceMs)
                {
                    _closed = true;
                    return false;
                }

                _room ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                room = _room.Task;
                remainingMs = (int)(_options.SlowConsumerGraceMs - fullMs);
                return false;
            }

            entry.Lease.Retain();
            _pending.Enqueue(entry);
            if (_pending.Count >= _options.MaxPendingPackets)
            {
                // The grace period starts here, not when the connection last had an empty queue: one that is never
                // quite empty but keeps reading is not behind.
                _fullSinceTimestamp = this.Clock.GetTimestamp();
            }

            startDrain = !_draining;
            if (startDrain)
            {
                _draining = true;
                deferred = _overlapTimestamp != 0 && Stopwatch.GetElapsedTime(_overlapTimestamp) < this.OverlapWindow;
            }
            else
            {
                _overlapTimestamp = Stopwatch.GetTimestamp();
            }
        }

        if (startDrain)
        {
            // Never faults: every failure is handled inside.
            _ = this.DrainAsync(deferred);
        }

        return true;
    }

    private async Task DrainAsync(bool deferred)
    {
        IBufferLease[] frames = ArrayPool<IBufferLease>.Shared.Rent(MaxBatchFrames);
        try
        {
            IConnection.ITransport transport = _connection.Transport;
            IAsyncDisposable sendScope = await transport.AcquireSendLockAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                bool first = true;
                bool yielded = deferred;
                if (deferred)
                {
                    // Before the first batch is taken, so that the frames of the other broadcasts join it.
                    await Task.Yield();
                }

                while (this.TryTakeBatch(frames, out int count, out Entry batch))
                {
                    try
                    {
                        if (!first && !yielded)
                        {
                            // Other broadcasts keep this queue filled: do not hold up the one that started the drain.
                            yielded = true;
                            await Task.Yield();
                        }

                        first = false;
                        await this.SendBatchAsync(transport, frames, count, batch).ConfigureAwait(false);
                    }
                    finally
                    {
                        for (int i = 0; i < count; i++)
                        {
                            frames[i].Dispose();
                        }

                        Array.Clear(frames, 0, count);
                    }
                }
            }
            finally
            {
                await sendScope.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            // The transport could not hand out or release its send lock: what is queued cannot be sent.
            this.LogFailure(ex);
            this.DiscardPending(close: false);
        }
        finally
        {
            ArrayPool<IBufferLease>.Shared.Return(frames, clearArray: true);
        }
    }

    /// <summary>
    /// Takes the next frames that are sent the same way. When none is left the drain is over, decided under the same
    /// lock as an enqueue so that a frame queued right after starts a new one.
    /// </summary>
    private bool TryTakeBatch(IBufferLease[] frames, out int count, out Entry batch)
    {
        TaskCompletionSource? room;
        count = 0;

        lock (_sync)
        {
            if (!_pending.TryPeek(out batch))
            {
                _draining = false;
                return false;
            }

            int bytes = 0;
            while (count < MaxBatchFrames && _pending.TryPeek(out Entry next) && next.HasSameTransform(batch)
                && (count == 0 || bytes + next.Lease.Length <= MaxBatchBytes))
            {
                _ = _pending.Dequeue();
                bytes += next.Lease.Length;
                frames[count++] = next.Lease;
            }

            room = _room;
            _room = null;
        }

        _ = room?.TrySetResult();
        return true;
    }

    private async ValueTask SendBatchAsync(IConnection.ITransport transport, IBufferLease[] frames, int count, Entry batch)
    {
        if (_connection.IsDisposed)
        {
            return;
        }

        try
        {
            if (!batch.NeedEncrypt)
            {
                // A frame that is not encrypted may be sent as it is, and the transport writes its header in front of
                // the payload, so each receiver needs its own copy. Encrypting only reads the shared frame.
                for (int i = 0; i < count; i++)
                {
                    IBufferLease shared = frames[i];
                    frames[i] = PacketPipeline.CloneWithHeadroom(shared.Span, zeroOnDispose: false);
                    shared.Dispose();
                }
            }

            await PacketPipeline.TransformAndSendLockedAsync(
                _connection, transport, frames, count,
                batch.NeedEncrypt, batch.EnableCompress, batch.MinSizeToCompress, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            this.LogFailure(ex);
        }
    }

    private void DisconnectSlowConsumer()
    {
        this.DiscardPending(close: true);

        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Warning))
        {
            DiagnosticsEvents.Write(
                DiagnosticsEvents.Internal.Warning,
                new DiagnosticLog(
                    "RT.BroadcastOutbox:Enqueue",
                    $"slow-consumer-disconnect id={_connection.ConnectionId:X16} pending={_options.MaxPendingPackets} grace={_options.SlowConsumerGraceMs}ms"));
        }

        _connection.Disconnect("Broadcast queue is full: the connection reads too slowly.");
    }

    /// <summary>Releases every queued frame and wakes the broadcasts waiting for room.</summary>
    private void DiscardPending(bool close)
    {
        TaskCompletionSource? room;

        lock (_sync)
        {
            while (_pending.TryDequeue(out Entry entry))
            {
                entry.Lease.Dispose();
            }

            // A disconnected connection may still have a drain blocked in a write; that one ends by itself.
            _draining = close && _draining;
            room = _room;
            _room = null;
        }

        _ = room?.TrySetResult();
    }

    private void LogFailure(Exception exception)
    {
        // A connection that closed while a broadcast was sent to it is normal churn, not a failure.
        if (exception is ObjectDisposedException || _connection.IsDisposed)
        {
            return;
        }

        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Error))
        {
            DiagnosticsEvents.Write(
                DiagnosticsEvents.Internal.Error,
                new DiagnosticLog("RT.BroadcastOutbox:Drain", $"send-failure id={_connection.ConnectionId:X16}", exception));
        }
    }

    /// <summary>A frame and how to send it. The lease is borrowed until <see cref="TryEnqueue"/> retains it for the queue.</summary>
    private readonly record struct Entry([Borrowed] IBufferLease Lease, bool NeedEncrypt, bool EnableCompress, int MinSizeToCompress)
    {
        public bool HasSameTransform(Entry other)
            => this.NeedEncrypt == other.NeedEncrypt
            && this.EnableCompress == other.EnableCompress
            && this.MinSizeToCompress == other.MinSizeToCompress;
    }
}
