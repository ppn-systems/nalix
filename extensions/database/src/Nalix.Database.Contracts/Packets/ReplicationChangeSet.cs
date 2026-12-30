// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;

namespace Nalix.Database.Contracts.Packets;

/// <summary>
/// Carries an atomic transaction change batch encoded via <c>ChangeBatchFormat</c>.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class ReplicationChangeSet : PacketBase<ReplicationChangeSet>, IPacketStaticOpcode
{
    /// <inheritdoc/>
    [SerializeIgnore]
    public static ushort StaticOpCode => DatabasePacketOpCodes.ReplicationChangeSet;

    /// <summary>
    /// Gets or sets the committed <c>LogSequenceNumber</c>.
    /// </summary>
    [SerializeOrder(0)]
    public ulong CommittedLsn { get; set; }

    /// <summary>
    /// Gets or sets the encoded <c>ChangeBatchFormat</c> entries payload.
    /// </summary>
    [SerializeOrder(1)]
    public ReadOnlyMemory<byte> EntriesPayload { get; set; }

    /// <inheritdoc/>
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.CommittedLsn = 0UL;
        this.EntriesPayload = ReadOnlyMemory<byte>.Empty;
    }
}
