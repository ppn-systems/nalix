// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;

namespace Nalix.Database.Contracts.Messages;

/// <summary>
/// Streamable server packet delivering a chunk of initial table snapshot rows for a subscription.
/// </summary>
[Packet]
[GenerateFormatter]
[ExcludeFromCodeCoverage]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class ReplicationSnapshotChunk
    : PacketBase<ReplicationSnapshotChunk>,
      IPacketStreamable,
      IPacketStaticOpcode
{
    /// <inheritdoc/>
    public static ushort StaticOpCode => DatabaseOpCodes.ReplicationSnapshotChunk;

    /// <summary>
    /// Gets or sets the subscription identifier this snapshot chunk belongs to.
    /// </summary>
    [SerializeOrder(0)]
    public uint SubscriptionId { get; set; }

    /// <summary>
    /// Gets or sets the target table identifier.
    /// </summary>
    [SerializeOrder(1)]
    public uint TableId { get; set; }

    /// <summary>
    /// Gets or sets the consistent snapshot <c>LogSequenceNumber</c>.
    /// </summary>
    [SerializeOrder(2)]
    public ulong SnapshotLsn { get; set; }

    /// <summary>
    /// Gets or sets the number of encoded rows contained in <see cref="RowsPayload"/>.
    /// </summary>
    [SerializeOrder(3)]
    public uint RowCount { get; set; }

    /// <summary>
    /// Gets or sets the encoded row batch payload.
    /// </summary>
    [SerializeOrder(4)]
    public ReadOnlyMemory<byte> RowsPayload { get; set; } = ReadOnlyMemory<byte>.Empty;

    /// <inheritdoc/>
    [SerializeOrder(5)]
    public bool IsEndOfStream { get; set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="ReplicationSnapshotChunk"/> class.
    /// </summary>
    public ReplicationSnapshotChunk() => this.ResetForPool();

    /// <inheritdoc/>
    public override void ResetForPool()
    {
        base.ResetForPool();

        this.SubscriptionId = 0U;
        this.TableId = 0U;
        this.SnapshotLsn = 0UL;
        this.RowCount = 0U;
        this.RowsPayload = ReadOnlyMemory<byte>.Empty;
        this.IsEndOfStream = false;
    }
}
