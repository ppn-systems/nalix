// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;

namespace Nalix.Database.Contracts.Messages;

/// <summary>
/// Server push packet delivering an atomic committed transaction change batch.
/// </summary>
[Packet]
[GenerateFormatter]
[ExcludeFromCodeCoverage]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class ReplicationChangeSet : PacketBase<ReplicationChangeSet>, IPacketStaticOpcode
{
    /// <inheritdoc/>
    public static ushort StaticOpCode => DatabaseOpCodes.ReplicationChangeSet;

    /// <summary>
    /// Gets or sets the committed WAL <c>LogSequenceNumber</c> for this transaction.
    /// </summary>
    [SerializeOrder(0)]
    public ulong CommittedLsn { get; set; }

    /// <summary>
    /// Gets or sets the number of change entries encoded in <see cref="EntriesPayload"/>.
    /// </summary>
    [SerializeOrder(1)]
    public uint EntryCount { get; set; }

    /// <summary>
    /// Gets or sets the encoded change entries payload.
    /// </summary>
    [SerializeOrder(2)]
    public ReadOnlyMemory<byte> EntriesPayload { get; set; } = ReadOnlyMemory<byte>.Empty;

    /// <summary>
    /// Initializes a new instance of the <see cref="ReplicationChangeSet"/> class.
    /// </summary>
    public ReplicationChangeSet() => this.ResetForPool();

    /// <inheritdoc/>
    public override void ResetForPool()
    {
        base.ResetForPool();

        this.CommittedLsn = 0UL;
        this.EntryCount = 0U;
        this.EntriesPayload = ReadOnlyMemory<byte>.Empty;
    }
}
