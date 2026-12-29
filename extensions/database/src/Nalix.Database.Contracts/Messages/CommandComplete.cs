// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;

namespace Nalix.Database.Contracts.Messages;

/// <summary>
/// Server reply packet reporting the outcome of a <see cref="CommandBatch"/> invocation.
/// </summary>
[Packet]
[GenerateFormatter]
[ExcludeFromCodeCoverage]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class CommandComplete : PacketBase<CommandComplete>, IPacketStaticOpcode
{
    /// <inheritdoc/>
    public static ushort StaticOpCode => DatabaseOpCodes.CommandComplete;

    /// <summary>
    /// Gets or sets a value indicating whether the command succeeded.
    /// </summary>
    [SerializeOrder(0)]
    public bool Succeeded { get; set; }

    /// <summary>
    /// Gets or sets the committed WAL <c>LogSequenceNumber</c> value.
    /// </summary>
    [SerializeOrder(1)]
    public ulong CommittedLsn { get; set; }

    /// <summary>
    /// Gets or sets the error message when <see cref="Succeeded"/> is <see langword="false"/>.
    /// </summary>
    [SerializeOrder(2)]
    public string ErrorMessage { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the optional serialized command result payload.
    /// </summary>
    [SerializeOrder(3)]
    public ReadOnlyMemory<byte> ResultPayload { get; set; } = ReadOnlyMemory<byte>.Empty;

    /// <summary>
    /// Initializes a new instance of the <see cref="CommandComplete"/> class.
    /// </summary>
    public CommandComplete() => this.ResetForPool();

    /// <inheritdoc/>
    public override void ResetForPool()
    {
        base.ResetForPool();

        this.Succeeded = false;
        this.CommittedLsn = 0UL;
        this.ErrorMessage = string.Empty;
        this.ResultPayload = ReadOnlyMemory<byte>.Empty;
    }
}
