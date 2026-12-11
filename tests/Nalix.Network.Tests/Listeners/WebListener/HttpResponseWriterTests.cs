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
}
