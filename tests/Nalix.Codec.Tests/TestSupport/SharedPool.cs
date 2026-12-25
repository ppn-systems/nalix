// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using Nalix.Abstractions;

namespace Nalix.Codec.Tests.TestSupport;

/// <summary>A pool that passes through to <see cref="ArrayPool{T}.Shared"/>, to put back after a test configured its own.</summary>
internal sealed class SharedPool : IBufferPoolManager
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

    public void WriteReportData(System.Text.Json.Utf8JsonWriter writer) { }
}
