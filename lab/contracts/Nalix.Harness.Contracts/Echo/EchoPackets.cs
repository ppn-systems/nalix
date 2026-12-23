// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;
using Nalix.Environment.Memory;
using Nalix.Harness.Contracts.Wire;

namespace Nalix.Harness.Contracts.Echo;

/// <summary>
/// 16-byte fixed-size plaintext ping request.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class PingFixed : PacketBase<PingFixed>, IFixedSizeSerializable, IPacketStaticOpcode
{
    /// <inheritdoc />
    public static ushort StaticOpCode => HarnessOpCodes.PingFixed;

    /// <summary>Gets or sets the monotonic sequence number.</summary>
    [SerializeOrder(0)]
    public ulong Sequence { get; set; }

    /// <summary>Gets or sets the client stopwatch timestamp ticks.</summary>
    [SerializeOrder(1)]
    public long TimestampTicks { get; set; }

    /// <inheritdoc />
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.Sequence = 0;
        this.TimestampTicks = 0;
    }
}

/// <summary>
/// 16-byte fixed-size AEAD-encrypted ping request.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class PingFixedEncrypted : PacketBase<PingFixedEncrypted>, IFixedSizeSerializable, IPacketStaticOpcode
{
    /// <inheritdoc />
    public static ushort StaticOpCode => HarnessOpCodes.PingFixedEncrypted;

    /// <summary>Gets or sets the monotonic sequence number.</summary>
    [SerializeOrder(0)]
    public ulong Sequence { get; set; }

    /// <summary>Gets or sets the client stopwatch timestamp ticks.</summary>
    [SerializeOrder(1)]
    public long TimestampTicks { get; set; }

    /// <inheritdoc />
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.Sequence = 0;
        this.TimestampTicks = 0;
    }
}

/// <summary>
/// 16-byte fixed-size ping reply echoed by the server.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class PingFixedReply : PacketBase<PingFixedReply>, IFixedSizeSerializable, IPacketStaticOpcode
{
    /// <inheritdoc />
    public static ushort StaticOpCode => HarnessOpCodes.PingFixedReply;

    /// <summary>Gets or sets the echoed sequence number.</summary>
    [SerializeOrder(0)]
    public ulong Sequence { get; set; }

    /// <summary>Gets or sets the echoed client stopwatch timestamp ticks.</summary>
    [SerializeOrder(1)]
    public long TimestampTicks { get; set; }

    /// <inheritdoc />
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.Sequence = 0;
        this.TimestampTicks = 0;
    }
}

/// <summary>
/// Variable-length pooled-buffer plaintext echo request.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class EchoPayload : PacketBase<EchoPayload>, IPacketStaticOpcode
{
    /// <inheritdoc />
    public static ushort StaticOpCode => HarnessOpCodes.EchoPayload;

    /// <summary>Gets or sets the monotonic sequence number.</summary>
    [SerializeOrder(0)]
    public ulong Sequence { get; set; }

    /// <summary>Gets or sets the pooled payload buffer.</summary>
    [SerializeOrder(1)]
    public BufferLease? Data { get; set; }

    /// <inheritdoc />
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.Sequence = 0;
        this.Data?.Dispose();
        this.Data = null;
    }
}

/// <summary>
/// Variable-length pooled-buffer AEAD-encrypted echo request.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class EchoPayloadEncrypted : PacketBase<EchoPayloadEncrypted>, IPacketStaticOpcode
{
    /// <inheritdoc />
    public static ushort StaticOpCode => HarnessOpCodes.EchoPayloadEncrypted;

    /// <summary>Gets or sets the monotonic sequence number.</summary>
    [SerializeOrder(0)]
    public ulong Sequence { get; set; }

    /// <summary>Gets or sets the pooled payload buffer.</summary>
    [SerializeOrder(1)]
    public BufferLease? Data { get; set; }

    /// <inheritdoc />
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.Sequence = 0;
        this.Data?.Dispose();
        this.Data = null;
    }
}

/// <summary>
/// Variable-length pooled-buffer echo reply.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class EchoPayloadReply : PacketBase<EchoPayloadReply>, IPacketStaticOpcode
{
    /// <inheritdoc />
    public static ushort StaticOpCode => HarnessOpCodes.EchoPayloadReply;

    /// <summary>Gets or sets the echoed sequence number.</summary>
    [SerializeOrder(0)]
    public ulong Sequence { get; set; }

    /// <summary>Gets or sets the pooled payload buffer.</summary>
    [SerializeOrder(1)]
    public BufferLease? Data { get; set; }

    /// <inheritdoc />
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.Sequence = 0;
        this.Data?.Dispose();
        this.Data = null;
    }
}
