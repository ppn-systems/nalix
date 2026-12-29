// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Security;
using Nalix.Codec.Pooling;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Contracts.Messages;
using Nalix.Database.Contracts.Replication;
using Nalix.Database.Hosting.Replication;

namespace Nalix.Database.Hosting.Handlers;

/// <summary>
/// Handles logical replication subscription and unsubscription packets.
/// </summary>
[PacketHandler("Nalix.Database.Replication")]
public sealed class DatabaseReplicationHandlers
{
    private readonly ReplicationSlotManager _slotManager;
    private readonly PermissionLevel _minimumPermissionLevel;
    private readonly bool _requireEncryption;

    internal DatabaseReplicationHandlers(
        ReplicationSlotManager slotManager,
        PermissionLevel minimumPermissionLevel = PermissionLevel.NONE,
        bool requireEncryption = false)
    {
        ArgumentNullException.ThrowIfNull(slotManager);

        _slotManager = slotManager;
        _minimumPermissionLevel = minimumPermissionLevel;
        _requireEncryption = requireEncryption;
    }

    /// <summary>
    /// Streams an initial table snapshot (or WAL catch-up sentinel) and registers a live replication slot.
    /// </summary>
    /// <param name="context">The packet context.</param>
    /// <returns>An asynchronous stream of <see cref="ReplicationSnapshotChunk"/> frames.</returns>
    [PacketPermission(PermissionLevel.NONE)]
    [PacketEncryption(false)]
    [PacketOpcode(DatabaseOpCodes.ReplicationSubscribe)]
    public async IAsyncEnumerable<ReplicationSnapshotChunk> SubscribeAsync(
        IPacketContext<ReplicationSubscribe> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        IConnection connection = context.Connection;
        CancellationToken cancellationToken = context.CancellationToken;
        SubscriptionId subscriptionId = new(context.Packet.SubscriptionId);
        TableId tableId = new(context.Packet.TableId);
        LogSequenceNumber resumeFromLsn = new(context.Packet.ResumeFromLsn);

        if ((_requireEncryption && !context.EncryptedOnWire) ||
            connection.Level < _minimumPermissionLevel)
        {
            ReplicationSnapshotChunk deniedSentinel = PacketFactory<ReplicationSnapshotChunk>.Acquire().Value;
            deniedSentinel.SubscriptionId = subscriptionId.Value;
            deniedSentinel.TableId = tableId.Value;
            deniedSentinel.SnapshotLsn = 0UL;
            deniedSentinel.RowCount = 0U;
            deniedSentinel.RowsPayload = ReadOnlyMemory<byte>.Empty;
            deniedSentinel.IsEndOfStream = true;
            yield return deniedSentinel;
            yield break;
        }

        await foreach (ReplicationSnapshotChunk chunk in _slotManager
            .SubscribeAsync(connection, subscriptionId, tableId, resumeFromLsn, cancellationToken)
            .WithCancellation(cancellationToken)
            .ConfigureAwait(false))
        {
            yield return chunk;
        }
    }

    /// <summary>
    /// Removes an active logical replication subscription for the calling connection.
    /// </summary>
    /// <param name="context">The packet context.</param>
    /// <returns>A completed <see cref="ValueTask"/>.</returns>
    [PacketPermission(PermissionLevel.NONE)]
    [PacketEncryption(false)]
    [PacketOpcode(DatabaseOpCodes.ReplicationUnsubscribe)]
    public ValueTask UnsubscribeAsync(IPacketContext<ReplicationUnsubscribe> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        _slotManager.Unsubscribe(context.Connection, new SubscriptionId(context.Packet.SubscriptionId));
        return ValueTask.CompletedTask;
    }
}
