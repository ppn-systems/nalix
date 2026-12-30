// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;

namespace Nalix.Codec.Tests.TestSupport;

[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class VariablePayloadProbePacket : PacketBase<VariablePayloadProbePacket>, IPacketStaticOpcode
{
    public new const ushort OpCode = 0x7E10;

    public static ushort StaticOpCode => OpCode;

    [SerializeOrder(0)]
    public byte Stage { get; set; }

    [SerializeOrder(1)]
    public ReadOnlyMemory<byte> Payload { get; set; } = ReadOnlyMemory<byte>.Empty;
}
