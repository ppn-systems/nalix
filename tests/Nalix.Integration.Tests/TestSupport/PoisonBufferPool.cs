// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using System.Threading;
using Nalix.Abstractions;
using Nalix.Environment.Memory;

namespace Nalix.Integration.Tests.TestSupport;

/// <summary>
/// Sits behind <see cref="BufferLease.ByteArrayPool"/> and catches the use of an array after its return. A returned
/// array is filled with a pattern and kept aside; the pattern is checked before the array is handed out again, and
/// once more when the figures are read. An array this pool did not hand out is accepted and counts in no figure.
/// The pool is process-wide, so a test that installs it joins a collection without parallel tests.
/// </summary>
internal sealed class PoisonBufferPool : IBufferPoolManager, IDisposable
{
    private const byte Pattern = 0xA5;

    /// <summary>Arrays of one size that stay aside before the oldest is handed out again.</summary>
    private const int KeptAside = 64;

    private readonly Lock _lock = new();
    private readonly Dictionary<byte[], bool> _isOut = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<int, Queue<byte[]>> _aside = [];
    private int _writtenAfterReturn;
    private int _returnedTwice;
    private int _rented;

    private PoisonBufferPool()
    {
    }

    /// <summary>Arrays handed out and not returned yet.</summary>
    public int Outstanding
    {
        get
        {
            lock (_lock)
            {
                return _isOut.Values.Count(static isOut => isOut);
            }
        }
    }

    /// <summary>Arrays handed out so far.</summary>
    public int Rented => Volatile.Read(ref _rented);

    public int ReturnedTwice => Volatile.Read(ref _returnedTwice);

    /// <summary>Arrays that changed while they were aside.</summary>
    public int WrittenAfterReturn
    {
        get
        {
            lock (_lock)
            {
                return _writtenAfterReturn + _aside.Values.Sum(static queue => queue.Count(IS_CHANGED));
            }
        }
    }

    public static PoisonBufferPool Install()
    {
        PoisonBufferPool pool = new();
        BufferLease.ByteArrayPool.Configure(pool);
        return pool;
    }

    public byte[] Rent(int minimumLength = 256)
    {
        // Power-of-two sizes: an array still out when the pool is removed goes to the shared array pool.
        int size = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(minimumLength, 16));
        lock (_lock)
        {
            byte[] array;
            if (_aside.TryGetValue(size, out Queue<byte[]>? queue) && queue.Count > KeptAside)
            {
                array = queue.Dequeue();
                _writtenAfterReturn += IS_CHANGED(array) ? 1 : 0;
            }
            else
            {
                array = new byte[size];
            }

            _isOut[array] = true;
            _ = Interlocked.Increment(ref _rented);
            return array;
        }
    }

    public void Return(byte[]? array, bool arrayClear = false)
    {
        if (array is null)
        {
            return;
        }

        lock (_lock)
        {
            if (!_isOut.TryGetValue(array, out bool isOut))
            {
                return;
            }

            if (!isOut)
            {
                _ = Interlocked.Increment(ref _returnedTwice);
                return;
            }

            _isOut[array] = false;
            array.AsSpan().Fill(Pattern);
            if (!_aside.TryGetValue(array.Length, out Queue<byte[]>? queue))
            {
                _aside[array.Length] = queue = new Queue<byte[]>();
            }

            queue.Enqueue(array);
        }
    }

    public string GenerateReport() => string.Empty;

    public void WriteReportData(Utf8JsonWriter writer) { }

    public void Dispose() => BufferLease.ByteArrayPool.Configure(new SharedArrayPool());

    private static bool IS_CHANGED(byte[] array) => array.AsSpan().ContainsAnyExcept(Pattern);

    private sealed class SharedArrayPool : IBufferPoolManager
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
