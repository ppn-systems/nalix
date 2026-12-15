// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Abstractions.Networking.Packets;
using Xunit;

namespace Nalix.Abstractions.Tests.Networking;

/// <summary>
/// Verifies how <see cref="PacketOpcodeAttribute"/> converts enum opcodes.
/// </summary>
public sealed class PacketOpcodeAttributeTests
{
    private enum SignedOpCode : short
    {
        Negative = -1,
        Max = short.MaxValue,
    }

    private enum WideOpCode : uint
    {
        TooLarge = 70_000,
    }

    [Fact]
    public void Constructor_WhenEnumValueIsNegative_ThrowsArgumentOutOfRangeException()
    {
        ArgumentOutOfRangeException ex = Assert.Throws<ArgumentOutOfRangeException>(
            () => new PacketOpcodeAttribute(SignedOpCode.Negative));

        Assert.Equal("opcode", ex.ParamName);
    }

    [Fact]
    public void Constructor_WhenEnumValueIsTooLarge_ThrowsArgumentOutOfRangeException()
    {
        _ = Assert.Throws<ArgumentOutOfRangeException>(() => new PacketOpcodeAttribute(WideOpCode.TooLarge));
    }

    [Fact]
    public void Constructor_WhenSignedEnumValueFits_UsesIt()
    {
        PacketOpcodeAttribute attribute = new(SignedOpCode.Max);

        Assert.Equal((ushort)short.MaxValue, attribute.OpCode);
    }
}
