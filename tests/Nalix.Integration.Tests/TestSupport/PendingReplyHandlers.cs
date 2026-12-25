// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Security;
using Nalix.Codec.Pooling;

namespace Nalix.Integration.Tests.TestSupport;

/// <summary>Counts the replies that are being sent at one time, and hands out the server's connection.</summary>
internal sealed class PendingReplyProbe
{
    private readonly TaskCompletionSource<IConnection> _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _pending;
    private int _most;

    /// <summary>The text of every reply.</summary>
    public string ReplyText { get; init; } = "reply";

    /// <summary>Completes with the connection of the first request.</summary>
    public Task<IConnection> Connected => _connected.Task;

    /// <summary>Completes when that connection raised <see cref="IConnection.ConnectionClosed"/>.</summary>
    public Task Closed => _closed.Task;

    /// <summary>Replies whose send has not ended.</summary>
    public int Pending => Volatile.Read(ref _pending);

    /// <summary>The highest value <see cref="Pending"/> reached.</summary>
    public int Most => Volatile.Read(ref _most);

    public async ValueTask ReplyAsync(IPacketContext<EchoPacket> context)
    {
        IConnection connection = context.Connection;
        if (_connected.TrySetResult(connection))
        {
            connection.ConnectionClosed += (_, _) => _closed.TrySetResult();
        }

        int pending = Interlocked.Increment(ref _pending);
        for (int most = this.Most; pending > most; most = this.Most)
        {
            _ = Interlocked.CompareExchange(ref _most, pending, most);
        }

        try
        {
            using PacketScope<EchoPacket> lease = PacketFactory<EchoPacket>.Acquire();
            EchoPacket response = lease.Value;
            response.Sequence = context.Packet.Sequence;
            response.Text = this.ReplyText;

            await context.Sender.ReplyAsync(response).ConfigureAwait(false);
        }
        finally
        {
            _ = Interlocked.Decrement(ref _pending);
        }
    }
}

/// <summary>Answers <see cref="EchoPacket"/> in the clear.</summary>
[PacketHandler("Integration.EndToEnd.PendingReply")]
public static class PendingReplyHandlers
{
    internal static PendingReplyProbe Probe { get; set; } = new();

    [PacketPermission(PermissionLevel.NONE)]
    [PacketOpcode(EchoPacket.OpCode)]
    public static ValueTask HandleAsync(IPacketContext<EchoPacket> context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Probe.ReplyAsync(context);
    }
}

/// <summary>Answers <see cref="EchoPacket"/> encrypted.</summary>
[PacketHandler("Integration.EndToEnd.SealedPendingReply")]
public static class SealedPendingReplyHandlers
{
    [PacketEncryption]
    [PacketPermission(PermissionLevel.NONE)]
    [PacketOpcode(EchoPacket.OpCode)]
    public static ValueTask HandleAsync(IPacketContext<EchoPacket> context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return PendingReplyHandlers.Probe.ReplyAsync(context);
    }
}
