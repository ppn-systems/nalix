// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Text.Json;
using Nalix.Abstractions;
using Nalix.Environment.Memory;

namespace Nalix.Network.Tests.TestSupport;

/// <summary>
/// Sits behind <see cref="BufferLease.ByteArrayPool"/> and tracks what is out. The pool is process-wide, so a test that
/// installs this must join a collection.
/// </summary>
internal sealed class SpyBufferPool : IBufferPoolManager, IDisposable
{
    private readonly ConcurrentDictionary<byte[], byte> _out = new();

    private SpyBufferPool()
    {
    }

    /// <summary>Buffers rented from this pool and not returned yet.</summary>
    public int Outstanding => _out.Count;

    /// <summary>The size asked for by every rent.</summary>
    public ConcurrentBag<int> RentedSizes { get; } = [];

    /// <summary>Every buffer returned, once per return.</summary>
    public ConcurrentBag<byte[]> ReturnedBuffers { get; } = [];

    /// <summary>Runs before every rent.</summary>
    public Action? OnRent { get; set; }

    public static SpyBufferPool Install()
    {
        SpyBufferPool pool = new();
        BufferLease.ByteArrayPool.Configure(pool);
        return pool;
    }

    public byte[] Rent(int minimumLength = 256)
    {
        this.OnRent?.Invoke();
        byte[] array = ArrayPool<byte>.Shared.Rent(minimumLength);
        _out[array] = 0;
        this.RentedSizes.Add(minimumLength);
        return array;
    }

    public void Return(byte[]? array, bool arrayClear = false)
    {
        if (array is not null)
        {
            this.ReturnedBuffers.Add(array);
            _ = _out.TryRemove(array, out _);
            ArrayPool<byte>.Shared.Return(array, arrayClear);
        }
    }

    public string GenerateReport() => string.Empty;

    public void WriteReportData(Utf8JsonWriter writer) { }

    public void Dispose() => BufferLease.ByteArrayPool.Configure(new DefaultBufferPoolManager());
}
