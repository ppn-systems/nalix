// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Packets;

namespace Nalix.SDK.Transport.Internal;

/// <summary>
/// One part of a reply that comes in several: it holds the packets that arrived for it until the caller gets them.
/// The <see cref="ReplyReceiver"/> it belongs to hands it every packet of its opcode for as long as it has not ended.
/// </summary>
internal abstract class ReplyPart(string name, ushort opCode)
{
    private readonly TaskCompletionSource _end = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Gets the name of the packet type, for messages.</summary>
    internal string Name => name;

    internal ushort OpCode => opCode;

    /// <summary>Gets a task that completes with the last packet of the part, or fails with what ended it earlier.</summary>
    internal Task End => _end.Task;

    internal bool HasEnded => _end.Task.IsCompleted;

    /// <summary>
    /// Takes ownership of <paramref name="packet"/>. Whether the part still keeps it is decided under
    /// <paramref name="gate"/>, the lock of the call.
    /// </summary>
    internal abstract void Take(IPacket packet, Lock gate);

    /// <summary>Ends the part with <paramref name="error"/>, unless it has ended.</summary>
    internal void Fail(Exception error)
    {
        if (_end.TrySetException(error))
        {
            // The call fails with the first part it waits for, so nobody may ever read the exception of this one.
            _ = _end.Task.Exception;
        }
    }

    /// <summary>Gives up the part: it takes nothing more, and what it holds is released. Called under the lock of the call.</summary>
    internal void Release()
    {
        _ = _end.TrySetCanceled();
        this.ReleaseHeld();
    }

    protected abstract void ReleaseHeld();

    protected void Complete() => _end.TrySetResult();

    protected static void Release(IPacket? packet) => (packet as IDisposable)?.Dispose();
}

/// <summary>The part that is a single packet: the header of the reply.</summary>
internal sealed class HeaderPart<THeader>() : ReplyPart(typeof(THeader).Name, THeader.StaticOpCode)
    where THeader : class, IPacket, IPacketStaticOpcode
{
    private THeader? _header;

    /// <summary>Gets the packet, once <see cref="ReplyPart.End"/> has completed.</summary>
    internal THeader Header => _header!;

    internal override void Take(IPacket packet, Lock gate)
    {
        if (packet is THeader header)
        {
            lock (gate)
            {
                if (!this.HasEnded)
                {
                    _header = header;
                    this.Complete();
                    return;
                }
            }
        }

        Release(packet);
    }

    protected override void ReleaseHeld()
    {
        Release(_header);
        _header = null;
    }
}

/// <summary>
/// The part that is a stream: every packet up to the one marked as the end, without those
/// <paramref name="isValid"/> refuses.
/// </summary>
internal sealed class StreamPart<TItem>(Func<TItem, bool> isValid) : ReplyPart(typeof(TItem).Name, TItem.StaticOpCode)
    where TItem : class, IPacket, IPacketStaticOpcode, IPacketStreamable
{
    /// <summary>Gets the packets, once <see cref="ReplyPart.End"/> has completed.</summary>
    internal List<TItem> Items { get; } = [];

    internal override void Take(IPacket packet, Lock gate)
    {
        bool keep = false;
        if (packet is TItem item)
        {
            // The filter is the caller's code, so it runs outside the lock.
            bool last = item.IsEndOfStream;
            try
            {
                keep = isValid(item);
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                this.Fail(ex);
            }

            if (keep || last)
            {
                lock (gate)
                {
                    if (this.HasEnded)
                    {
                        keep = false;
                    }
                    else
                    {
                        if (keep)
                        {
                            this.Items.Add(item);
                        }

                        if (last)
                        {
                            this.Complete();
                        }
                    }
                }
            }
        }

        if (!keep)
        {
            Release(packet);
        }
    }

    protected override void ReleaseHeld()
    {
        this.Items.ForEach(Release);
        this.Items.Clear();
    }
}
