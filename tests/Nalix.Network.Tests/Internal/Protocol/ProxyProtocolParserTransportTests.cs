// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Net;
using FluentAssertions;
using Nalix.Network.Internal.Protocol;
using Nalix.Network.Internal.Transport;
using Xunit;

namespace Nalix.Network.Tests.Internal.Protocol;

/// <summary>
/// Checks the transport protocol nibble of a PROXY protocol v2 header: STREAM (1) and DGRAM (2) are the only
/// values the specification assigns, and receivers must reject any other.
/// </summary>
public sealed class ProxyProtocolParserTransportTests
{
    private static readonly byte[] V2Signature = [0x0D, 0x0A, 0x0D, 0x0A, 0x00, 0x0D, 0x0A, 0x51, 0x55, 0x49, 0x54, 0x0A];

    [Theory]
    [InlineData(0x11)] // TCP over IPv4
    [InlineData(0x12)] // UDP over IPv4
    public void TryParse_WithIPv4AndAssignedTransport_ReturnsSourceEndpoint(byte family)
    {
        byte[] header = BuildIPv4Header(family);

        bool parsed = ProxyProtocolParser.TryParse(header, out SocketEndpoint endpoint, out int consumed);

        parsed.Should().BeTrue();
        consumed.Should().Be(header.Length);
        endpoint.ToIPAddress().Should().Be(IPAddress.Parse("203.0.113.7"));
        endpoint.Port.Should().Be(51234);
    }

    [Theory]
    [InlineData(0x10)] // IPv4 with an unspecified transport
    [InlineData(0x13)]
    [InlineData(0x1F)]
    public void TryParse_WithIPv4AndUnassignedTransport_ReturnsFalse(byte family)
    {
        byte[] header = BuildIPv4Header(family);

        bool parsed = ProxyProtocolParser.TryParse(header, out SocketEndpoint endpoint, out _);

        parsed.Should().BeFalse();
        endpoint.Should().Be(SocketEndpoint.Empty);
    }

    [Theory]
    [InlineData(0x20)] // IPv6 with an unspecified transport
    [InlineData(0x23)]
    public void TryParse_WithIPv6AndUnassignedTransport_ReturnsFalse(byte family)
    {
        byte[] header = new byte[16 + 36];
        V2Signature.CopyTo(header, 0);
        header[12] = 0x21; // version 2, PROXY command
        header[13] = family;
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(14, 2), 36);
        IPAddress.Parse("2001:db8::7").GetAddressBytes().CopyTo(header, 16);
        IPAddress.Parse("2001:db8::1").GetAddressBytes().CopyTo(header, 32);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(48, 2), 51234);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(50, 2), 443);

        bool parsed = ProxyProtocolParser.TryParse(header, out SocketEndpoint endpoint, out _);

        parsed.Should().BeFalse();
        endpoint.Should().Be(SocketEndpoint.Empty);
    }

    [Theory]
    [InlineData(0x30)] // AF_UNIX with an unspecified transport
    [InlineData(0x34)]
    public void TryParse_WithUnixAndUnassignedTransport_ReturnsFalse(byte family)
    {
        byte[] header = new byte[16 + 216];
        V2Signature.CopyTo(header, 0);
        header[12] = 0x21; // version 2, PROXY command
        header[13] = family;
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(14, 2), 216);

        bool parsed = ProxyProtocolParser.TryParse(header, out _, out _);

        parsed.Should().BeFalse();
    }

    private static byte[] BuildIPv4Header(byte family)
    {
        byte[] header = new byte[16 + 12];
        V2Signature.CopyTo(header, 0);
        header[12] = 0x21; // version 2, PROXY command
        header[13] = family;
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(14, 2), 12);
        header[16] = 203;
        header[17] = 0;
        header[18] = 113;
        header[19] = 7;
        header[20] = 192;
        header[21] = 0;
        header[22] = 2;
        header[23] = 1;
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(24, 2), 51234);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(26, 2), 443);
        return header;
    }
}
