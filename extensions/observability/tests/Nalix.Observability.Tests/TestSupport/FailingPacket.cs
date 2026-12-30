// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;

namespace Nalix.Observability.Tests.TestSupport;

/// <summary>A request whose handler throws.</summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class FailingPacket : PacketBase<FailingPacket>, IPacketStaticOpcode
{
    public new const ushort OpCode = 0x7E0F;

    public static ushort StaticOpCode => OpCode;

    [SerializeOrder(0)]
    public int Sequence { get; set; }
}
