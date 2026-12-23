// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;
using Nalix.Environment.Memory;
using Nalix.Harness.Contracts.Wire;

namespace Nalix.Harness.Contracts.Streaming;

/// <summary>
/// Requests a plaintext burst stream of <see cref="FrameCount"/> frames from the server.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class BurstStreamRequest : PacketBase<BurstStreamRequest>, IFixedSizeSerializable, IPacketValidatable, IPacketStaticOpcode
{
    /// <summary>Maximum allowed frames per burst request.</summary>
    public const int MaxFrameCount = 100_000;

    /// <summary>Maximum allowed payload bytes per frame.</summary>
    public const int MaxPayloadSize = 65_536;

    /// <inheritdoc />
    public static ushort StaticOpCode => HarnessOpCodes.BurstStreamRequest;

    /// <summary>Gets or sets the number of frames to stream.</summary>
    [SerializeOrder(0)]
    public int FrameCount { get; set; }

    /// <summary>Gets or sets the payload size in bytes per frame.</summary>
    [SerializeOrder(1)]
    public int PayloadSize { get; set; }

    /// <inheritdoc />
    public bool Validate([NotNullWhen(false)] out string? failureReason)
    {
        if (this.FrameCount < 0 || this.FrameCount > MaxFrameCount)
        {
            failureReason = $"{nameof(this.FrameCount)} must be between 0 and {MaxFrameCount}.";
            return false;
        }

        if (this.PayloadSize < 0 || this.PayloadSize > MaxPayloadSize)
        {
            failureReason = $"{nameof(this.PayloadSize)} must be between 0 and {MaxPayloadSize}.";
            return false;
        }

        failureReason = null;
        return true;
    }

    /// <inheritdoc />
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.FrameCount = 0;
        this.PayloadSize = 0;
    }
}

/// <summary>
/// Requests an AEAD-encrypted burst stream of <see cref="FrameCount"/> frames from the server.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class BurstStreamEncryptedRequest : PacketBase<BurstStreamEncryptedRequest>, IFixedSizeSerializable, IPacketValidatable, IPacketStaticOpcode
{
    /// <inheritdoc />
    public static ushort StaticOpCode => HarnessOpCodes.BurstStreamEncryptedRequest;

    /// <summary>Gets or sets the number of frames to stream.</summary>
    [SerializeOrder(0)]
    public int FrameCount { get; set; }

    /// <summary>Gets or sets the payload size in bytes per frame.</summary>
    [SerializeOrder(1)]
    public int PayloadSize { get; set; }

    /// <inheritdoc />
    public bool Validate([NotNullWhen(false)] out string? failureReason)
    {
        if (this.FrameCount < 0 || this.FrameCount > BurstStreamRequest.MaxFrameCount)
        {
            failureReason = $"{nameof(this.FrameCount)} must be between 0 and {BurstStreamRequest.MaxFrameCount}.";
            return false;
        }

        if (this.PayloadSize < 0 || this.PayloadSize > BurstStreamRequest.MaxPayloadSize)
        {
            failureReason = $"{nameof(this.PayloadSize)} must be between 0 and {BurstStreamRequest.MaxPayloadSize}.";
            return false;
        }

        failureReason = null;
        return true;
    }

    /// <inheritdoc />
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.FrameCount = 0;
        this.PayloadSize = 0;
    }
}

/// <summary>
/// Single frame in a server burst stream response.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class BurstStreamFrame
    : PacketBase<BurstStreamFrame>,
      IPacketStaticOpcode,
      IPacketStreamable,
      IPacketStreamTerminator
{
    /// <inheritdoc />
    public static ushort StaticOpCode => HarnessOpCodes.BurstStreamFrame;

    /// <summary>Gets or sets the zero-based frame index.</summary>
    [SerializeOrder(0)]
    public int Index { get; set; }

    /// <inheritdoc />
    [SerializeOrder(1)]
    public bool IsEndOfStream { get; set; }

    /// <summary>Gets or sets a value indicating whether this frame is a metadata-only terminator.</summary>
    [SerializeOrder(2)]
    public bool IsTerminatorFlag { get; set; }

    /// <summary>Gets or sets the pooled frame payload.</summary>
    [SerializeOrder(3)]
    public BufferLease? Data { get; set; }

    /// <inheritdoc />
    [SerializeIgnore]
    public bool IsTerminator => this.IsTerminatorFlag;

    /// <inheritdoc />
    public override void ResetForPool()
    {
        base.ResetForPool();
        this.Index = 0;
        this.IsEndOfStream = false;
        this.IsTerminatorFlag = false;
        this.Data?.Dispose();
        this.Data = null;
    }
}
