// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Environment.Fragments;
using Nalix.Environment.Memory;

namespace Nalix.Integration.Tests.TestSupport;

/// <summary>The bytes of stream frames as a raw peer writes them.</summary>
internal static class FrameBytes
{
    /// <summary>A frame of <paramref name="payload"/> in the given framing.</summary>
    public static byte[] Frame(ReadOnlySpan<byte> payload, TransportFraming framing = TransportFraming.UInt16LengthPrefixed)
    {
        Span<byte> prefix = stackalloc byte[5];
        int prefixLength;
        if (framing == TransportFraming.VarIntLengthPrefixed)
        {
            prefixLength = Leb128.Write(prefix, payload.Length);
        }
        else
        {
            prefixLength = sizeof(ushort);
            BinaryPrimitives.WriteUInt16LittleEndian(prefix, (ushort)(payload.Length + sizeof(ushort)));
        }

        return [.. prefix[..prefixLength], .. payload];
    }

    /// <summary>A payload with an empty packet header and <paramref name="bodyLength"/> bytes of <paramref name="fill"/>.</summary>
    public static byte[] Payload(int bodyLength, byte fill = 0x11)
    {
        byte[] payload = new byte[PacketConstants.HeaderSize + bodyLength];
        payload.AsSpan(PacketConstants.HeaderSize).Fill(fill);
        return payload;
    }

    /// <summary>One chunk of a fragment stream, as a frame with a fixed length prefix.</summary>
    public static byte[] Chunk(ushort streamId, int index, int total, ReadOnlySpan<byte> body)
    {
        byte[] payload = new byte[FragmentHeader.WireSize + body.Length];
        new FragmentHeader(streamId, (ushort)index, (ushort)total, index == total - 1).WriteTo(payload);
        body.CopyTo(payload.AsSpan(FragmentHeader.WireSize));
        return Frame(payload);
    }
}
