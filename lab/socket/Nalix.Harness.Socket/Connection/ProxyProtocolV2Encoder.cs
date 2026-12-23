// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Nalix.Harness.Socket.Connection;

/// <summary>
/// Builds HAProxy Proxy Protocol v2 binary headers for TCP multi-IP simulation.
/// </summary>
public static class ProxyProtocolV2Encoder
{
    private static ReadOnlySpan<byte> V2Signature => "\r\n\r\n\0\r\nQUIT\n"u8;

    /// <summary>
    /// Builds a 28-byte Proxy Protocol v2 IPv4 TCP header asserting <paramref name="sourceIp"/>.
    /// </summary>
    public static byte[] BuildIpv4Header(
        IPAddress sourceIp,
        ushort sourcePort,
        IPAddress destinationIp,
        ushort destinationPort)
    {
        ArgumentNullException.ThrowIfNull(sourceIp);
        ArgumentNullException.ThrowIfNull(destinationIp);

        if (sourceIp.AddressFamily != AddressFamily.InterNetwork || destinationIp.AddressFamily != AddressFamily.InterNetwork)
        {
            throw new ArgumentException("Only IPv4 addresses are supported by BuildIpv4Header.");
        }

        byte[] header = new byte[28];
        V2Signature.CopyTo(header);
        header[12] = 0x21; // Version 2, PROXY command
        header[13] = 0x11; // AF_INET, STREAM (TCP)
        header[14] = 0x00;
        header[15] = 0x0C; // 12 bytes of IPv4 addresses + ports

        _ = sourceIp.TryWriteBytes(header.AsSpan(16, 4), out _);
        _ = destinationIp.TryWriteBytes(header.AsSpan(20, 4), out _);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(24, 2), sourcePort);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(26, 2), destinationPort);
        return header;
    }

    /// <summary>
    /// Builds a 16-byte Proxy Protocol v2 LOCAL pass-through header.
    /// </summary>
    public static byte[] BuildLocalPassThroughHeader()
    {
        byte[] header = new byte[16];
        V2Signature.CopyTo(header);
        header[12] = 0x20; // Version 2, LOCAL command
        header[13] = 0x00; // AF_UNSPEC
        header[14] = 0x00;
        header[15] = 0x00;
        return header;
    }
}
