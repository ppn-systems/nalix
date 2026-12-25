// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using BenchmarkDotNet.Attributes;
using Nalix.Benchmarks.Shared.Payloads;
using Nalix.Codec.Serialization;

namespace Nalix.Codec.Benchmarks.Serialization;

/// <summary>Every formatter-based <see cref="LiteSerializer"/> overload that reads or allocates its result.</summary>
[MemoryDiagnoser]
public class LiteSerializerOverloadBenchmarks
{
    private BenchPayload _payload = null!;
    private BenchPayload _target = null!;
    private byte[] _bytes = null!;

    [GlobalSetup]
    public void Setup()
    {
        _payload = new BenchPayload { Id = 99, Name = "A moderately sized string.", Items = [10, 20, 30, 40] };
        _target = new BenchPayload();
        _bytes = LiteSerializer.Serialize(_payload);
    }

    [Benchmark]
    public byte[] ToArray() => LiteSerializer.Serialize(_payload);

    [Benchmark]
    public int FromArrayRef() => LiteSerializer.Deserialize(_bytes, ref _target);

    [Benchmark]
    public BenchPayload? FromArrayOut() => LiteSerializer.Deserialize<BenchPayload>(_bytes, out _);

    [Benchmark]
    public int FromMemoryRef() => LiteSerializer.Deserialize(new ReadOnlyMemory<byte>(_bytes), ref _target);

    [Benchmark]
    public BenchPayload? FromMemoryOut() => LiteSerializer.Deserialize<BenchPayload>(new ReadOnlyMemory<byte>(_bytes), out _);

    [Benchmark]
    public int FromSpanRef() => LiteSerializer.Deserialize(new ReadOnlySpan<byte>(_bytes), ref _target);

    [Benchmark]
    public BenchPayload? FromSpanOut() => LiteSerializer.Deserialize<BenchPayload>(new ReadOnlySpan<byte>(_bytes), out _);

    [Benchmark]
    public int FillFromArray() => LiteSerializer.Fill(_bytes, ref _target);

    [Benchmark]
    public int FillFromMemory() => LiteSerializer.Fill(new ReadOnlyMemory<byte>(_bytes), ref _target);
}
