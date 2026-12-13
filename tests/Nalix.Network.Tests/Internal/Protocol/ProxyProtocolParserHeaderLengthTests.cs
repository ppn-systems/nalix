// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Text;
using FluentAssertions;
using Nalix.Network.Internal.Protocol;
using Xunit;

namespace Nalix.Network.Tests.Internal.Protocol;

public sealed class ProxyProtocolParserHeaderLengthTests
{
    private static readonly byte[] V2Signature = [0x0D, 0x0A, 0x0D, 0x0A, 0x00, 0x0D, 0x0A, 0x51, 0x55, 0x49, 0x54, 0x0A];

    [Fact]
    public void TryGetV2HeaderLength_WithFixedPart_ReturnsSixteenPlusDeclaredLength()
    {
        byte[] header = new byte[16];
        V2Signature.CopyTo(header, 0);
        header[12] = 0x21; // version 2, PROXY command
        header[13] = 0x11; // TCP over IPv4
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(14, 2), 300);

        bool found = ProxyProtocolParser.TryGetV2HeaderLength(header, out int length);

        found.Should().BeTrue();
        length.Should().Be(316);
    }

    [Fact]
    public void TryGetV2HeaderLength_WithShorterThanFixedPart_ReturnsFalse()
    {
        byte[] partial = new byte[15];
        V2Signature.CopyTo(partial, 0);

        bool found = ProxyProtocolParser.TryGetV2HeaderLength(partial, out int length);

        found.Should().BeFalse();
        length.Should().Be(0);
    }

    [Fact]
    public void TryGetV2HeaderLength_WithV1Header_ReturnsFalse()
    {
        byte[] v1 = Encoding.ASCII.GetBytes("PROXY TCP4 192.0.2.1 192.0.2.2 5000 80");

        bool found = ProxyProtocolParser.TryGetV2HeaderLength(v1, out int length);

        found.Should().BeFalse();
        length.Should().Be(0);
    }
}
