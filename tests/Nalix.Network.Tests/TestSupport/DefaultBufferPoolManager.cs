// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Text.Json;
using Nalix.Abstractions;

namespace Nalix.Network.Tests.TestSupport;

/// <summary>Puts <see cref="Nalix.Environment.Memory.BufferLease.ByteArrayPool"/> back on the shared array pool.</summary>
internal sealed class DefaultBufferPoolManager : IBufferPoolManager
{
    public byte[] Rent(int minimumLength = 256) => ArrayPool<byte>.Shared.Rent(minimumLength);

    public void Return(byte[]? array, bool arrayClear = false)
    {
        if (array != null)
        {
            ArrayPool<byte>.Shared.Return(array, arrayClear);
        }
    }

    public string GenerateReport() => "";

    public void WriteReportData(Utf8JsonWriter writer) { }
}
