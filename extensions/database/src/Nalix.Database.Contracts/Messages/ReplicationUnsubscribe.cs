// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;

namespace Nalix.Database.Contracts.Messages;

/// <summary>
/// Client request packet cancelling an active logical replication subscription.
/// </summary>
[Packet]
[GenerateFormatter]
[ExcludeFromCodeCoverage]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class ReplicationUnsubscribe
    : PacketBase<ReplicationUnsubscribe>,
      IFixedSizeSerializable,
      IPacketStaticOpcode
{
    /// <inheritdoc/>
    public static ushort StaticOpCode => DatabaseOpCodes.ReplicationUnsubscribe;

    /// <summary>
    /// Gets or sets the client-assigned subscription identifier to remove.
    /// </summary>
    [SerializeOrder(0)]
    public uint SubscriptionId { get; set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="ReplicationUnsubscribe"/> class.
    /// </summary>
    public ReplicationUnsubscribe() => this.ResetForPool();

    /// <inheritdoc/>
    public override void ResetForPool()
    {
        base.ResetForPool();

        this.SubscriptionId = 0U;
    }
}
