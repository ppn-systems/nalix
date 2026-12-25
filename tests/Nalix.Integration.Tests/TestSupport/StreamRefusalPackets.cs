// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;

namespace Nalix.Integration.Tests.TestSupport;

/// <summary>Opens the stream that needs a permission the test client does not have.</summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class ForbiddenStreamRequest : PacketBase<ForbiddenStreamRequest>, IPacketStaticOpcode
{
    public new const ushort OpCode = 0x7E20;

    public static ushort StaticOpCode => OpCode;
}

/// <summary>Opens the stream whose handler throws after <see cref="Items"/> items.</summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class FaultingStreamRequest : PacketBase<FaultingStreamRequest>, IPacketStaticOpcode
{
    public new const ushort OpCode = 0x7E21;

    public static ushort StaticOpCode => OpCode;

    [SerializeOrder(0)]
    public int Items { get; set; }
}

/// <summary>Opens the stream whose handler runs into its time limit.</summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class SlowStreamRequest : PacketBase<SlowStreamRequest>, IPacketStaticOpcode
{
    public new const ushort OpCode = 0x7E22;

    public static ushort StaticOpCode => OpCode;
}

/// <summary>Opens the stream that may be opened once a second.</summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class LimitedStreamRequest : PacketBase<LimitedStreamRequest>, IPacketStaticOpcode
{
    public new const ushort OpCode = 0x7E23;

    public static ushort StaticOpCode => OpCode;
}

/// <summary>One item of the streams above.</summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class RefusalStreamItem : PacketBase<RefusalStreamItem>, IPacketStaticOpcode, IPacketStreamable
{
    public new const ushort OpCode = 0x7E24;

    public static ushort StaticOpCode => OpCode;

    [SerializeOrder(0)]
    public bool IsEndOfStream { get; set; }

    [SerializeOrder(1)]
    public int Index { get; set; }
}
