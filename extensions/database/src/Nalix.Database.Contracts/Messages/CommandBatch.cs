// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;

namespace Nalix.Database.Contracts.Messages;

/// <summary>
/// Client request packet invoking a named database command or procedure.
/// </summary>
[Packet]
[GenerateFormatter]
[ExcludeFromCodeCoverage]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class CommandBatch : PacketBase<CommandBatch>, IPacketStaticOpcode
{
    /// <inheritdoc/>
    public static ushort StaticOpCode => DatabaseOpCodes.CommandBatch;

    /// <summary>
    /// Gets or sets the registered command or procedure name.
    /// </summary>
    [SerializeOrder(0)]
    public string CommandName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the serialized command arguments payload.
    /// </summary>
    [SerializeOrder(1)]
    public ReadOnlyMemory<byte> ArgumentsPayload { get; set; } = ReadOnlyMemory<byte>.Empty;

    /// <summary>
    /// Initializes a new instance of the <see cref="CommandBatch"/> class.
    /// </summary>
    public CommandBatch() => this.ResetForPool();

    /// <inheritdoc/>
    public override void ResetForPool()
    {
        base.ResetForPool();

        this.CommandName = string.Empty;
        this.ArgumentsPayload = ReadOnlyMemory<byte>.Empty;
    }
}
