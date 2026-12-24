// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nalix.Abstractions;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.Serialization;
using Nalix.Codec.Serialization.Formatters.Primitives;
using Nalix.Environment.Memory;

namespace Nalix.Codec.Tests.Serialization;

/// <summary>
/// What the target buffer held before does not show in the bytes of a struct that belong to no field.
/// </summary>
/// <remarks>
/// Every field value used here consists of non-zero bytes only, none of them the filler of the target buffer, so a
/// struct image can be checked by counting its bytes. Each write starts from a cleared stack, so the result does not
/// depend on what ran before.
/// </remarks>
[Collection(TestCollections.PooledBufferScrub)]
public sealed partial class LiteSerializerStructPaddingTests : IDisposable
{
    private const byte Filler = 0xAA;
    private const long Long = 0x0102030405060708;
    private const byte Byte = 0x11;
    private const int Int = 0x12131415;

    public LiteSerializerStructPaddingTests() => BufferLease.ByteArrayPool.Configure(new DirtyPool());

    public void Dispose() => BufferLease.ByteArrayPool.Configure(new SharedPool());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Serialize_WhenStructHasTrailingHole_LeavesNothingOfTheBufferThere(bool grows)
        => AssertEveryPosition(Tail(), fieldBytes: 9, grows);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Serialize_WhenStructHasInnerHoles_LeavesNothingOfTheBufferThere(bool grows)
        => AssertEveryPosition(new Spread { A = Byte, B = Long, C = Byte }, fieldBytes: 10, grows);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Serialize_WhenStructHoldsStructWithHoles_LeavesNothingOfTheBufferThere(bool grows)
        => AssertEveryPosition(new Nested { Inner = new Spread { A = Byte, B = Long, C = Byte }, D = Byte }, fieldBytes: 11, grows);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Serialize_WhenStructHasMoreThanFourFields_LeavesNothingOfTheBufferThere(bool grows)
        => AssertEveryPosition(new Many { A = Byte, B = Int, C = Byte, D = Int, E = Byte }, fieldBytes: 11, grows);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Serialize_WhenGenericPairHasHole_LeavesNothingOfTheBufferThere(bool grows)
        => AssertEveryPosition(new KeyValuePair<byte, int>(Byte, Int), fieldBytes: 5, grows);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Serialize_WhenStructWithHolesExceeds2047Bytes_LeavesNothingOfTheBufferThere(bool grows)
        => AssertEveryPosition(Big(), fieldBytes: 128 * 9, grows, new BigComparer());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Serialize_WhenPacketMemberHasHoles_LeavesNothingOfTheBufferThere(bool grows)
    {
        AssertMember<TailHolder, Padded>(new TailHolder { Value = Tail() }, fieldBytes: 9, grows);
        AssertMember<SpreadHolder, Spread>(new SpreadHolder { Value = new Spread { A = Byte, B = Long, C = Byte } }, fieldBytes: 10, grows);
        AssertMember<NestedHolder, Nested>(
            new NestedHolder { Value = new Nested { Inner = new Spread { A = Byte, B = Long, C = Byte }, D = Byte } }, fieldBytes: 11, grows);
        AssertMember<ManyHolder, Many>(
            new ManyHolder { Value = new Many { A = Byte, B = Int, C = Byte, D = Int, E = Byte } }, fieldBytes: 11, grows);
        AssertMember<PairHolder, KeyValuePair<byte, int>>(new PairHolder { Value = new KeyValuePair<byte, int>(Byte, Int) }, fieldBytes: 5, grows);
        AssertMember<TupleHolder, (byte, int)>(new TupleHolder { Value = (Byte, Int) }, fieldBytes: 5, grows);
        AssertMember<BigHolder, BigPadded>(new BigHolder { Value = Big() }, fieldBytes: 128 * 9, grows);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Serialize_WhenWrappedTupleHasHoles_LeavesNothingOfTheBuffer(bool grows)
    {
        TupleWrappers input = new()
        {
            Nullable = (Byte, Int),
            Array = [(Byte, Int)],
            List = [(Byte, Int)],
            Map = new Dictionary<int, (byte, int)> { [Int] = (Byte, Int) },
        };

        byte[] wire = Write(FormatterProvider.Get<TupleWrappers>(), input, grows);
        TupleWrappers output = LiteSerializer.Deserialize<TupleWrappers>(wire, out _)!;

        Assert.DoesNotContain(Filler, wire);
        Assert.Equal(input.Nullable, output.Nullable);
        Assert.Equal(input.Array, output.Array);
        Assert.Equal(input.List, output.List);
        Assert.Equal(input.Map, output.Map);
    }

    [Fact]
    public void Serialize_WhenTopLevelStructGoesIntoNewArray_LeavesNothingOfTheBufferThere()
    {
        AssertNewArray(Tail(), fieldBytes: 9);
        AssertNewArray(new Spread { A = Byte, B = Long, C = Byte }, fieldBytes: 10);
        AssertNewArray(new KeyValuePair<byte, int>(Byte, Int), fieldBytes: 5);
        AssertNewArray((Byte, Int), fieldBytes: 5);
    }

    [Fact]
    public void Serialize_WhenTopLevelStructGoesIntoUnclearedHeapMemory_LeavesNothingOfTheBufferThere()
    {
        // The runtime leaves arrays of 2,048 bytes and more uncleared, so fill the heap with the filler first.
        for (int round = 0; round < 4; round++)
        {
            LitterHeap(Unsafe.SizeOf<BigPadded>());

            byte[] wire = LiteSerializer.Serialize(Big());

            AssertImage<BigPadded>(wire, 128 * 9);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Serialize_WhenTopLevelStructGoesIntoCallerBuffer_LeavesNothingOfTheBufferThere(bool asSpan)
    {
        AssertCallerBuffer(Tail(), fieldBytes: 9, asSpan);
        AssertCallerBuffer(new Spread { A = Byte, B = Long, C = Byte }, fieldBytes: 10, asSpan);
        AssertCallerBuffer(new Nested { Inner = new Spread { A = Byte, B = Long, C = Byte }, D = Byte }, fieldBytes: 11, asSpan);
        AssertCallerBuffer(new Many { A = Byte, B = Int, C = Byte, D = Int, E = Byte }, fieldBytes: 11, asSpan);
        AssertCallerBuffer(new KeyValuePair<byte, int>(Byte, Int), fieldBytes: 5, asSpan);
        AssertCallerBuffer((Byte, Int), fieldBytes: 5, asSpan);
        AssertCallerBuffer(Big(), fieldBytes: 128 * 9, asSpan);
    }

    // The JIT skips the padding of a struct when it stores it field by field, which unoptimized code does not do.
    // This helper is compiled optimized whatever tier the rest runs in, and takes the value as a parameter, so that the JIT
    // may keep its fields apart in the calls inlined here.
    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void WriteOptimized(Spread value, byte[] formatted, byte[] intoArray, byte[] intoSpan)
    {
        DataWriter writer = new(formatted);
        UnmanagedFormatter<Spread> formatter = new();

        ClearStack();
        formatter.Serialize(ref writer, value);
        ClearStack();
        _ = LiteSerializer.Serialize(value, intoArray);
        ClearStack();
        _ = LiteSerializer.Serialize(value, intoSpan.AsSpan());
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ClearStack()
    {
        Span<byte> stack = stackalloc byte[16 * 1024];
        stack.Clear();
    }

    [Fact]
    public void Serialize_WhenStructIsStoredFieldByField_LeavesNothingOfTheBufferThere()
    {
        byte[] formatted = Enumerable.Repeat(Filler, Unsafe.SizeOf<Spread>()).ToArray();
        byte[] intoArray = [.. formatted];
        byte[] intoSpan = [.. formatted];

        WriteOptimized(new Spread(Byte, Long, Byte), formatted, intoArray, intoSpan);

        AssertImage<Spread>(formatted, 10);
        AssertImage<Spread>(intoArray, 10);
        AssertImage<Spread>(intoSpan, 10);
    }

    private static Padded Tail() => new() { A = Long, B = Byte };

    private static BigPadded Big()
    {
        BigPadded big = default;
        for (int i = 0; i < 128; i++)
        {
            big[i] = Tail();
        }

        return big;
    }

    private static void AssertImage<T>(ReadOnlySpan<byte> image, int fieldBytes)
    {
        Assert.Equal(Unsafe.SizeOf<T>(), image.Length);
        Assert.DoesNotContain(Filler, image.ToArray());
        Assert.Equal(fieldBytes, image.Length - image.Count((byte)0));
    }

    private static byte[] Write<T>(IFormatter<T> formatter, T value, bool grows)
    {
        DataWriter writer = grows ? new DataWriter(1) : new DataWriter(Enumerable.Repeat(Filler, 8192).ToArray());
        try
        {
            ClearStack();
            formatter.Serialize(ref writer, value);
            return writer.ToArray();
        }
        finally
        {
            writer.Dispose();
        }
    }

    /// <summary>Writes <paramref name="value"/>, checks length and struct image (the tail of the output) and reads it back.</summary>
    private static TOuter AssertWritten<TOuter, T>(TOuter value, int prefix, int fieldBytes, bool grows)
    {
        IFormatter<TOuter> formatter = FormatterProvider.Get<TOuter>();
        byte[] wire = Write(formatter, value, grows);

        Assert.Equal(prefix + Unsafe.SizeOf<T>(), wire.Length);
        AssertImage<T>(wire.AsSpan(prefix), fieldBytes);

        DataReader reader = new(wire);
        return formatter.Deserialize(ref reader);
    }

    private static void AssertEveryPosition<T>(T value, int fieldBytes, bool grows, IEqualityComparer<T>? comparer = null)
        where T : unmanaged
    {
        FormatterProvider.RegisterAllFormatters<T>();
        comparer ??= EqualityComparer<T>.Default;

        Assert.Equal(value, AssertWritten<T, T>(value, 0, fieldBytes, grows), comparer);
        Assert.Equal(value, AssertWritten<T?, T>(value, 1, fieldBytes, grows)!.Value, comparer);
        Assert.Equal(value, AssertWritten<T[], T>([value], 4, fieldBytes, grows)[0], comparer);
        Assert.Equal(value, AssertWritten<List<T>, T>([value], 4, fieldBytes, grows)[0], comparer);
        Assert.Equal(value, AssertWritten<Memory<T>, T>(new T[] { value }, 4, fieldBytes, grows).Span[0], comparer);
        Assert.Equal(value, AssertWritten<Dictionary<int, T>, T>(new() { [Int] = value }, 8, fieldBytes, grows)[Int], comparer);
    }

    private static void AssertMember<THolder, T>(THolder holder, int fieldBytes, bool grows)
        where THolder : class, IHolder<T>
    {
        THolder output = AssertWritten<THolder, T>(holder, 0, fieldBytes, grows);

        Assert.Equal(LiteSerializer.Serialize(holder), LiteSerializer.Serialize(output));
    }

    private static void AssertNewArray<T>(T value, int fieldBytes)
    {
        ClearStack();
        byte[] wire = LiteSerializer.Serialize(value);

        AssertImage<T>(wire, fieldBytes);
        T? output = default;
        _ = LiteSerializer.Deserialize(wire, ref output);
        Assert.Equal(value, output);
    }

    private static void AssertCallerBuffer<T>(T value, int fieldBytes, bool asSpan)
    {
        byte[] buffer = Enumerable.Repeat(Filler, Unsafe.SizeOf<T>() + 8).ToArray();

        ClearStack();
        int written = asSpan ? LiteSerializer.Serialize(value, buffer.AsSpan()) : LiteSerializer.Serialize(value, buffer);

        AssertImage<T>(buffer.AsSpan(0, written), fieldBytes);
        Assert.All(buffer.Skip(written), b => Assert.Equal(Filler, b));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void LitterHeap(int size)
    {
        for (int i = 0; i < 5_000; i++)
        {
            GC.AllocateUninitializedArray<byte>(size).AsSpan().Fill(Filler);
        }

        GC.Collect();
    }

    public record struct Padded(long A, byte B);

    public record struct Spread(byte A, long B, byte C);

    public record struct Nested(Spread Inner, byte D);

    public record struct Many(byte A, int B, byte C, int D, byte E);

    [InlineArray(128)]
    public struct BigPadded
    {
        private Padded _element;
    }

    private sealed class BigComparer : IEqualityComparer<BigPadded>
    {
        public bool Equals(BigPadded x, BigPadded y)
            => MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<BigPadded, Padded>(ref x), 128)
                .SequenceEqual(MemoryMarshal.CreateReadOnlySpan(ref Unsafe.As<BigPadded, Padded>(ref y), 128));

        public int GetHashCode(BigPadded obj) => 0;
    }

    public interface IHolder<T>
    {
        T Value { get; }
    }

    [GenerateFormatter]
    public sealed partial class TailHolder : IHolder<Padded>
    {
        [SerializeOrder(0)]
        public Padded Value { get; set; }

        public static TailHolder Create() => new();
    }

    [GenerateFormatter]
    public sealed partial class SpreadHolder : IHolder<Spread>
    {
        [SerializeOrder(0)]
        public Spread Value { get; set; }

        public static SpreadHolder Create() => new();
    }

    [GenerateFormatter]
    public sealed partial class NestedHolder : IHolder<Nested>
    {
        [SerializeOrder(0)]
        public Nested Value { get; set; }

        public static NestedHolder Create() => new();
    }

    [GenerateFormatter]
    public sealed partial class ManyHolder : IHolder<Many>
    {
        [SerializeOrder(0)]
        public Many Value { get; set; }

        public static ManyHolder Create() => new();
    }

    [GenerateFormatter]
    public sealed partial class PairHolder : IHolder<KeyValuePair<byte, int>>
    {
        [SerializeOrder(0)]
        public KeyValuePair<byte, int> Value { get; set; }

        public static PairHolder Create() => new();
    }

    [GenerateFormatter]
    public sealed partial class TupleHolder : IHolder<(byte, int)>
    {
        [SerializeOrder(0)]
        public (byte, int) Value { get; set; }

        public static TupleHolder Create() => new();
    }

    [GenerateFormatter]
    public sealed partial class BigHolder : IHolder<BigPadded>
    {
        [SerializeOrder(0)]
        public BigPadded Value { get; set; }

        public static BigHolder Create() => new();
    }

    [GenerateFormatter]
    public sealed partial class TupleWrappers
    {
        [SerializeOrder(0)]
        public (byte, int)? Nullable { get; set; }

        [SerializeOrder(1)]
        public (byte, int)[]? Array { get; set; }

        [SerializeOrder(2)]
        public List<(byte, int)>? List { get; set; }

        [SerializeOrder(3)]
        public Dictionary<int, (byte, int)>? Map { get; set; }

        public static TupleWrappers Create() => new();
    }

    private sealed class DirtyPool : IBufferPoolManager
    {
        public byte[] Rent(int minimumLength = 256)
        {
            byte[] array = ArrayPool<byte>.Shared.Rent(minimumLength);
            array.AsSpan().Fill(Filler);
            return array;
        }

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

        public void WriteReportData(System.Text.Json.Utf8JsonWriter writer) { }
    }
}
