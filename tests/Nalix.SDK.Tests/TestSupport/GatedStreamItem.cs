// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;

namespace Nalix.SDK.Tests.TestSupport;

/// <summary>
/// A stream chunk whose end flag reads as <see langword="false"/> once the instance was disposed, the way a
/// pooled packet loses its fields when it is reset and rented again. While <see cref="HoldEndFlagReads"/> is set,
/// reading the end flag of an end-of-stream chunk first waits (briefly) for the consumer to dispose it, so a reader
/// that looks at the flag only after handing the chunk off deterministically sees the reset value.
/// </summary>
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class GatedStreamItem : PacketBase<GatedStreamItem>, IPacketStaticOpcode, IPacketStreamable
{
    private bool _isEndOfStream;
    private int _disposed;

    public static ushort StaticOpCode => 0x7A8D;

    public static bool HoldEndFlagReads { get; set; }

    [SerializeOrder(0)]
    public bool IsEndOfStream
    {
        get
        {
            if (HoldEndFlagReads && _isEndOfStream)
            {
                _ = SpinWait.SpinUntil(() => Volatile.Read(ref _disposed) != 0, TimeSpan.FromSeconds(1));
            }

            return Volatile.Read(ref _disposed) == 0 && _isEndOfStream;
        }
        set
        {
            // A rented instance is filled in again by the deserializer, so it starts out live.
            _ = Interlocked.Exchange(ref _disposed, 0);
            _isEndOfStream = value;
        }
    }

    protected override void Dispose(bool disposing)
    {
        _ = Interlocked.Exchange(ref _disposed, 1);
        base.Dispose(disposing);
    }
}
