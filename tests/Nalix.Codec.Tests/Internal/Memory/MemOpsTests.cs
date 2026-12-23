// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Codec.Internal.Memory;

namespace Nalix.Codec.Tests.Internal.Memory;

public sealed class MemOpsTests
{
    private const int SourceOffset = 300;
    private const int BufferSize = 2048;

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(64)]
    [InlineData(255)]
    [InlineData(256)]
    public unsafe void Copy_WhenDestinationOverlapsAhead_RepeatsTheBytesInBetween(int distance)
    {
        for (int length = 0; length <= 1100; length++)
        {
            byte[] expected = CreatePattern();
            for (int i = 0; i < length; i++)
            {
                expected[SourceOffset + distance + i] = expected[SourceOffset + i];
            }

            byte[] actual = CreatePattern();
            fixed (byte* buffer = actual)
            {
                MemOps.Copy(buffer + SourceOffset, buffer + SourceOffset + distance, length);
            }

            Assert.True(expected.AsSpan().SequenceEqual(actual), $"distance={distance} length={length}");
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    [InlineData(255)]
    public unsafe void Copy_WhenDestinationOverlapsBehind_MovesTheOriginalBytes(int distance)
    {
        const int length = 1000;
        byte[] original = CreatePattern();
        byte[] actual = CreatePattern();

        fixed (byte* buffer = actual)
        {
            MemOps.Copy(buffer + SourceOffset, buffer + SourceOffset - distance, length);
        }

        Assert.Equal(original.AsSpan(SourceOffset, length).ToArray(), actual.AsSpan(SourceOffset - distance, length).ToArray());
    }

    private static byte[] CreatePattern()
    {
        byte[] buffer = new byte[BufferSize];
        new Random(20261223).NextBytes(buffer);
        return buffer;
    }
}
