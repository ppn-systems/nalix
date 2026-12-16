// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Text;
using FluentAssertions;
using Nalix.Network.Internal.Protocol;
using Xunit;

namespace Nalix.Network.Tests.Internal.Protocol;

public sealed class ProxyProtocolParserIncompleteHeaderTests
{
    private static readonly byte[] V2Signature = [0x0D, 0x0A, 0x0D, 0x0A, 0x00, 0x0D, 0x0A, 0x51, 0x55, 0x49, 0x54, 0x0A];

    private static byte[] BuildV2Header(byte versionCommand, byte familyTransport, int addressLength)
    {
        byte[] header = new byte[16 + addressLength];
        V2Signature.CopyTo(header, 0);
        header[12] = versionCommand;
        header[13] = familyTransport;
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(14, 2), (ushort)addressLength);
        return header;
    }

    [Theory]
    [InlineData(0x22, 0x11)] // undefined command
    [InlineData(0x21, 0x41)] // undefined address family
    public void IsHeaderIncomplete_CompleteInvalidV2Header_ReturnsFalse(byte versionCommand, byte familyTransport)
    {
        byte[] header = BuildV2Header(versionCommand, familyTransport, addressLength: 12);

        ProxyProtocolParser.TryParse(header, out _, out _).Should().BeFalse();
        ProxyProtocolParser.IsHeaderIncomplete(header).Should().BeFalse();
    }

    [Theory]
    [InlineData(4)]  // part of the signature
    [InlineData(15)] // signature without the full fixed part
    [InlineData(20)] // fixed part, addresses still missing
    public void IsHeaderIncomplete_PartialV2Header_ReturnsTrue(int received)
    {
        byte[] header = BuildV2Header(0x21, 0x11, addressLength: 12);

        ProxyProtocolParser.IsHeaderIncomplete(header.AsSpan(0, received)).Should().BeTrue();
    }

    [Theory]
    [InlineData("PROXY TCP4 203.0.113.256 198.51.100.1 40000 443\r\n")]
    [InlineData("PROXY \r\n")]
    public void IsHeaderIncomplete_CompleteInvalidV1Line_ReturnsFalse(string line)
    {
        byte[] header = Encoding.ASCII.GetBytes(line);

        ProxyProtocolParser.TryParse(header, out _, out _).Should().BeFalse();
        ProxyProtocolParser.IsHeaderIncomplete(header).Should().BeFalse();
    }

    [Theory]
    [InlineData("PRO")]
    [InlineData("PROXY TCP4 203.0.113.7 198.51.100.1 40000 443\r")]
    public void IsHeaderIncomplete_PartialV1Line_ReturnsTrue(string line)
    {
        ProxyProtocolParser.IsHeaderIncomplete(Encoding.ASCII.GetBytes(line)).Should().BeTrue();
    }

    [Fact]
    public void IsHeaderIncomplete_V1LineWithoutEndWithinMaximumLength_ReturnsFalse()
    {
        byte[] header = Encoding.ASCII.GetBytes("PROXY TCP4 " + new string('1', 120));

        ProxyProtocolParser.IsHeaderIncomplete(header).Should().BeFalse();
    }

    [Fact]
    public void IsHeaderIncomplete_BytesThatStartNoHeader_ReturnsFalse()
    {
        byte[] request = Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\n");

        ProxyProtocolParser.IsHeaderIncomplete(request).Should().BeFalse();
    }
}
