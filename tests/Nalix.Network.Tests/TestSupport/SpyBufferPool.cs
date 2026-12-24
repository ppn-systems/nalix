// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading;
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
    private int _rents;
    private int _returns;

    private SpyBufferPool()
    {
    }

    /// <summary>Buffers rented from this pool and not returned yet.</summary>
    public int Outstanding => _out.Count;

    /// <summary>Buffers ever rented from this pool.</summary>
    public int Rents => Volatile.Read(ref _rents);

    /// <summary>Returns ever made to this pool.</summary>
    public int Returns => Volatile.Read(ref _returns);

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
        _ = Interlocked.Increment(ref _rents);
        return array;
    }

    public void Return(byte[]? array, bool arrayClear = false)
    {
        if (array is not null)
        {
            _ = Interlocked.Increment(ref _returns);
            _ = _out.TryRemove(array, out _);
            ArrayPool<byte>.Shared.Return(array, arrayClear);
        }
    }

    public string GenerateReport() => string.Empty;

    public void WriteReportData(Utf8JsonWriter writer) { }

    public void Dispose() => BufferLease.ByteArrayPool.Configure(new DefaultBufferPoolManager());
}
