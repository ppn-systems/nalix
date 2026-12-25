// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;

namespace Nalix.SDK.Tests.TestSupport;

/// <summary>Counts the packets of this file: those that carry a tag and were not released, and those released twice.</summary>
internal static class PartLedger
{
    private static int s_made;
    private static int s_live;
    private static int s_twice;

    /// <summary>Gets how many packets were given a tag.</summary>
    public static int Made => Volatile.Read(ref s_made);

    public static int Live => Volatile.Read(ref s_live);

    public static int ReleasedTwice => Volatile.Read(ref s_twice);

    public static void Reset() => s_made = s_live = s_twice = 0;

    public static void Tag(ref int tag, int value)
    {
        if (tag == 0 && value != 0)
        {
            _ = Interlocked.Increment(ref s_made);
            _ = Interlocked.Increment(ref s_live);
        }

        tag = value;
    }

    public static void Release(ref int tag)
        => _ = Interlocked.Exchange(ref tag, 0) != 0 ? Interlocked.Decrement(ref s_live) : Interlocked.Increment(ref s_twice);
}

/// <summary>A request that is answered in parts.</summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class PartRequest : PacketBase<PartRequest>, IPacketStaticOpcode
{
    public static ushort StaticOpCode => 0x7EC0;
}

/// <summary>The header of the reply. <see cref="Tag"/> is never 0 on the wire.</summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class PartHeader : PacketBase<PartHeader>, IPacketStaticOpcode
{
    private int _tag;

    public static ushort StaticOpCode => 0x7EC1;

    [SerializeOrder(0)]
    public int Tag
    {
        get => _tag;
        set => PartLedger.Tag(ref _tag, value);
    }

    protected override void Dispose(bool disposing)
    {
        PartLedger.Release(ref _tag);
        base.Dispose(disposing);
    }
}

/// <summary>An item of the first stream.</summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class PartItem : PacketBase<PartItem>, IPacketStaticOpcode, IPacketStreamable
{
    private int _tag;

    public static ushort StaticOpCode => 0x7EC2;

    [SerializeOrder(0)]
    public int Tag
    {
        get => _tag;
        set => PartLedger.Tag(ref _tag, value);
    }

    [SerializeOrder(1)]
    public bool IsEndOfStream { get; set; }

    protected override void Dispose(bool disposing)
    {
        PartLedger.Release(ref _tag);
        base.Dispose(disposing);
    }
}

/// <summary>An item of the second stream.</summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class PartOther : PacketBase<PartOther>, IPacketStaticOpcode, IPacketStreamable
{
    private int _tag;

    public static ushort StaticOpCode => 0x7EC3;

    [SerializeOrder(0)]
    public int Tag
    {
        get => _tag;
        set => PartLedger.Tag(ref _tag, value);
    }

    [SerializeOrder(1)]
    public bool IsEndOfStream { get; set; }

    protected override void Dispose(bool disposing)
    {
        PartLedger.Release(ref _tag);
        base.Dispose(disposing);
    }
}
