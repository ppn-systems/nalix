// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;

namespace Nalix.Database.Contracts.Packets;

/// <summary>
/// Streams a chunk of initial table snapshot rows encoded via <c>ChangeBatchFormat</c>.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class ReplicationSnapshotChunk : PacketBase<ReplicationSnapshotChunk>, IPacketStaticOpcode, IPacketStreamable
{
    /// <inheritdoc/>
    [SerializeIgnore]
    public static ushort StaticOpCode => DatabasePacketOpCodes.ReplicationSnapshotChunk;

    /// <summary>
    /// Gets or sets the target table identifier.
    /// </summary>
    [SerializeOrder(0)]
    public uint TableId { get; set; }

    /// <summary>
    /// Gets or sets the snapshot <c>LogSequenceNumber</c>.
    /// </summary>
    [SerializeOrder(1)]
    public ulong SnapshotLsn { get; set; }

    /// <summary>
    /// Gets or sets the number of rows encoded in <see cref="RowsPayload"/>.
    /// </summary>
    [SerializeOrder(2)]
    public uint RowCount { get; set; }

    /// <summary>
    /// Gets or sets the length-prefixed snapshot rows encoded via <c>ChangeBatchFormat.WriteSnapshotRowHeader</c>.
    /// </summary>
    [SerializeOrder(3)]
    public ReadOnlyMemory<byte> RowsPayload { get; set; }

    /// <inheritdoc/>
    [SerializeOrder(4)]
    public bool IsEndOfStream { get; set; }

    /// <inheritdoc/>
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.TableId = 0U;
        this.SnapshotLsn = 0UL;
        this.RowCount = 0U;
        this.RowsPayload = ReadOnlyMemory<byte>.Empty;
        this.IsEndOfStream = false;
    }
}
