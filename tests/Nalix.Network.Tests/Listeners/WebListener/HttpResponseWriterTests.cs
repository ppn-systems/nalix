// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Network.Listeners.Web;
using Xunit;

namespace Nalix.Network.Tests.Listeners.WebListener;

public sealed class HttpResponseWriterTests
{
    private const int MaxBodyBytes = 1_048_576;

    [Fact]
    public void WriteUtf8_AsciiTextUnderBodyLimit_WritesAllBytes()
    {
        // 400,000 ASCII chars is 400,000 UTF-8 bytes, well under the 1 MB ceiling, but its worst-case
        // estimate (3 bytes per char) is above it.
        string text = new('a', 400_000);
        HttpResponseWriter writer = new();

        try
        {
            writer.WriteUtf8(text);

            Assert.Equal(text.Length, writer.WrittenCount);
        }
        finally
        {
            writer.Dispose();
        }
    }

    [Fact]
    public void WriteJson_AfterBytesWithinBodyLimit_WritesAllBytes()
    {
        HttpResponseWriter writer = new();

        try
        {
            writer.Write(new byte[600_000]);
            writer.WriteJson(new string(' ', 200_000));

            Assert.Equal(800_000, writer.WrittenCount);
        }
        finally
        {
            writer.Dispose();
        }
    }

    [Fact]
    public void WriteUtf8_TextAboveBodyLimit_ThrowsInvalidOperationException()
    {
        HttpResponseWriter writer = new();

        try
        {
            InvalidOperationException? thrown = null;
            try
            {
                writer.WriteUtf8(new string('a', MaxBodyBytes + 1));
            }
            catch (InvalidOperationException ex)
            {
                thrown = ex;
            }

            Assert.NotNull(thrown);
            Assert.Equal(0, writer.WrittenCount);
        }
        finally
        {
            writer.Dispose();
        }
    }
    [Fact]
    public void WriteInt32_WhenDigitsFitUnderBodyLimit_WritesDigits()
    {
        HttpResponseWriter writer = new();

        try
        {
            // Two bytes are left: enough for "42", but less than the 16-byte scratch the writer used to reserve.
            writer.Write(new byte[MaxBodyBytes - 2]);
            writer.WriteInt32(42);

            Assert.Equal(MaxBodyBytes, writer.WrittenCount);
            Assert.Equal("42"u8.ToArray(), writer.WrittenSpan[^2..].ToArray());
        }
        finally
        {
            writer.Dispose();
        }
    }

    [Fact]
    public void WriteInt64_WhenDigitsFitUnderBodyLimit_WritesDigits()
    {
        HttpResponseWriter writer = new();

        try
        {
            writer.Write(new byte[MaxBodyBytes - 3]);
            writer.WriteInt64(-12L);

            Assert.Equal(MaxBodyBytes, writer.WrittenCount);
            Assert.Equal("-12"u8.ToArray(), writer.WrittenSpan[^3..].ToArray());
        }
        finally
        {
            writer.Dispose();
        }
    }

    [Fact]
    public void WriteInt32_WhenDigitsExceedBodyLimit_ThrowsInvalidOperationException()
    {
        HttpResponseWriter writer = new();

        try
        {
            writer.Write(new byte[MaxBodyBytes - 1]);

            InvalidOperationException? thrown = null;
            try
            {
                writer.WriteInt32(42);
            }
            catch (InvalidOperationException ex)
            {
                thrown = ex;
            }

            Assert.NotNull(thrown);
            Assert.Equal(MaxBodyBytes - 1, writer.WrittenCount);
        }
        finally
        {
            writer.Dispose();
        }
    }

    [Fact]
    public void GetSpan_WithoutSizeHintAndFewBytesLeft_ReturnsTheRemainingSpace()
    {
        HttpResponseWriter writer = new();

        try
        {
            // 100 bytes are left under the ceiling: less than the 256 bytes the writer asks for by default,
            // but a caller that only needs some room should still get them.
            writer.Write(new byte[MaxBodyBytes - 100]);

            Span<byte> span = writer.GetSpan();
            span[..100].Fill((byte)'x');
            writer.Advance(100);

            Assert.Equal(100, span.Length);
            Assert.Equal(MaxBodyBytes, writer.WrittenCount);
        }
        finally
        {
            writer.Dispose();
        }
    }

    [Fact]
    public void GetSpan_WithoutSizeHintAtBodyLimit_ThrowsInvalidOperationException()
    {
        HttpResponseWriter writer = new();

        try
        {
            writer.Write(new byte[MaxBodyBytes]);

            InvalidOperationException? thrown = null;
            try
            {
                _ = writer.GetSpan();
            }
            catch (InvalidOperationException ex)
            {
                thrown = ex;
            }

            Assert.NotNull(thrown);
            Assert.Equal(MaxBodyBytes, writer.WrittenCount);
        }
        finally
        {
            writer.Dispose();
        }
    }
}
