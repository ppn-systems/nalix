// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;

namespace Nalix.Database.Contracts.Messages;

/// <summary>
/// Client request packet subscribing to logical replication for a table.
/// </summary>
[Packet]
[GenerateFormatter]
[ExcludeFromCodeCoverage]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class ReplicationSubscribe
    : PacketBase<ReplicationSubscribe>,
      IFixedSizeSerializable,
      IPacketStaticOpcode
{
    /// <inheritdoc/>
    public static ushort StaticOpCode => DatabaseOpCodes.ReplicationSubscribe;

    /// <summary>
    /// Gets or sets the client-assigned subscription identifier.
    /// </summary>
    [SerializeOrder(0)]
    public uint SubscriptionId { get; set; }

    /// <summary>
    /// Gets or sets the target table identifier.
    /// </summary>
    [SerializeOrder(1)]
    public uint TableId { get; set; }

    /// <summary>
    /// Gets or sets the last applied <c>LogSequenceNumber</c> when resuming, or <c>0</c> for a full snapshot.
    /// </summary>
    [SerializeOrder(2)]
    public ulong ResumeFromLsn { get; set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="ReplicationSubscribe"/> class.
    /// </summary>
    public ReplicationSubscribe() => this.ResetForPool();

    /// <inheritdoc/>
    public override void ResetForPool()
    {
        base.ResetForPool();

        this.SubscriptionId = 0U;
        this.TableId = 0U;
        this.ResumeFromLsn = 0UL;
    }
}
