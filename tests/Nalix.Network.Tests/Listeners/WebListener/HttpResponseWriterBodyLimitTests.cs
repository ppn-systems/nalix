// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers;
using System.Text.Json;
using Nalix.Abstractions;
using Nalix.Environment.Memory;
using Nalix.Network.Listeners.Web;
using Xunit;

namespace Nalix.Network.Tests.Listeners.WebListener;

/// <summary>
/// Checks the 1 MB body ceiling when the configured pool hands back arrays larger than requested.
/// </summary>
[Collection(TestCollections.NetworkConfig)]
public sealed class HttpResponseWriterBodyLimitTests : IDisposable
{
    private const int MaxBodyBytes = 1_048_576;

    public HttpResponseWriterBodyLimitTests() => BufferLease.ByteArrayPool.Configure(new OversizedPool());

    public void Dispose() => BufferLease.ByteArrayPool.Configure(new SharedPool());

    [Fact]
    public void GetSpan_WhenPoolReturnsArrayLargerThanBodyLimit_ReturnsSpanWithinLimit()
    {
        HttpResponseWriter writer = new();

        try
        {
            int length = writer.GetSpan().Length;

            Assert.InRange(length, 256, MaxBodyBytes);
        }
        finally
        {
            writer.Dispose();
        }
    }

    [Fact]
    public void Advance_PastBodyLimitWithOversizedArray_ThrowsArgumentOutOfRangeException()
    {
        HttpResponseWriter writer = new();

        try
        {
            _ = writer.GetSpan();
            writer.Advance(MaxBodyBytes);

            ArgumentOutOfRangeException? thrown = null;
            try
            {
                writer.Advance(1);
            }
            catch (ArgumentOutOfRangeException ex)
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

    /// <summary>A pool that returns at least 2 MB for every rent, as a custom pool manager may.</summary>
    private sealed class OversizedPool : IBufferPoolManager
    {
        public byte[] Rent(int minimumLength = 256) => ArrayPool<byte>.Shared.Rent(Math.Max(minimumLength, 2 * MaxBodyBytes));

        public void Return(byte[]? array, bool arrayClear = false)
        {
            if (array is not null)
            {
                ArrayPool<byte>.Shared.Return(array, arrayClear);
            }
        }

        public string GenerateReport() => string.Empty;

        public void WriteReportData(Utf8JsonWriter writer) { }
    }

    private sealed class SharedPool : IBufferPoolManager
    {
        public byte[] Rent(int minimumLength = 256) => ArrayPool<byte>.Shared.Rent(minimumLength);

        public void Return(byte[]? array, bool arrayClear = false)
        {
            if (array is not null)
            {
                ArrayPool<byte>.Shared.Return(array, arrayClear);
            }
        }

        public string GenerateReport() => string.Empty;

        public void WriteReportData(Utf8JsonWriter writer) { }
    }
}
