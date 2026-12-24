// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Text.Json;
using Nalix.Abstractions;

namespace Nalix.Environment.Tests.TestSupport;

/// <summary>A pool over <see cref="ArrayPool{T}.Shared"/>, to put back after a test configured its own.</summary>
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

    public void WriteReportData(Utf8JsonWriter writer) { }
}
