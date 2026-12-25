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
using Nalix.Codec.Tests.TestSupport;
using Nalix.Environment.Memory;

namespace Nalix.Codec.Tests.Serialization;

/// <summary>
/// What the target buffer held before does not show in the bytes of a struct that belong to no field.
/// </summary>
/// <remarks>
/// Each write starts from a cleared stack, so that a filler byte left over from the set-up is not taken for one of the buffer.
/// </remarks>
[Collection(TestCollections.PooledBufferScrub)]
public sealed partial class LiteSerializerStructPaddingTests : IDisposable
{
    private const byte FirstFiller = 0xAA;
    private const byte SecondFiller = 0x55;
    private const long Long = 0x0102030405060708;
    private const byte Byte = 0x11;
    private const int Int = 0x12131415;

    public void Dispose() => BufferLease.ByteArrayPool.Configure(new SharedPool());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Serialize_WhenStructHasTrailingHole_LeavesNothingOfTheBufferThere(bool grows)
        => AssertEveryPosition(Tail(), grows);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Serialize_WhenStructHasInnerHoles_LeavesNothingOfTheBufferThere(bool grows)
        => AssertEveryPosition(new Spread { A = Byte, B = Long, C = Byte }, grows);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Serialize_WhenStructHoldsStructWithHoles_LeavesNothingOfTheBufferThere(bool grows)
        => AssertEveryPosition(new Nested { Inner = new Spread { A = Byte, B = Long, C = Byte }, D = Byte }, grows);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Serialize_WhenStructHasMoreThanFourFields_LeavesNothingOfTheBufferThere(bool grows)
        => AssertEveryPosition(new Many { A = Byte, B = Int, C = Byte, D = Int, E = Byte }, grows);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Serialize_WhenGenericPairHasHole_LeavesNothingOfTheBufferThere(bool grows)
        => AssertEveryPosition(new KeyValuePair<byte, int>(Byte, Int), grows);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Serialize_WhenStructWithHolesExceeds2047Bytes_LeavesNothingOfTheBufferThere(bool grows)
        => AssertEveryPosition(Big(), grows, new BigComparer());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Serialize_WhenPacketMemberHasHoles_LeavesNothingOfTheBufferThere(bool grows)
    {
        AssertMember<TailHolder, Padded>(new TailHolder { Value = Tail() }, grows);
        AssertMember<SpreadHolder, Spread>(new SpreadHolder { Value = new Spread { A = Byte, B = Long, C = Byte } }, grows);
        AssertMember<NestedHolder, Nested>(
            new NestedHolder { Value = new Nested { Inner = new Spread { A = Byte, B = Long, C = Byte }, D = Byte } }, grows);
        AssertMember<ManyHolder, Many>(
            new ManyHolder { Value = new Many { A = Byte, B = Int, C = Byte, D = Int, E = Byte } }, grows);
        AssertMember<PairHolder, KeyValuePair<byte, int>>(new PairHolder { Value = new KeyValuePair<byte, int>(Byte, Int) }, grows);
        AssertMember<TupleHolder, (byte, int)>(new TupleHolder { Value = (Byte, Int) }, grows);
        AssertMember<BigHolder, BigPadded>(new BigHolder { Value = Big() }, grows, new BigComparer());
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

        foreach (byte[] wire in WriteTwice(filler => Write(FormatterProvider.Get<TupleWrappers>(), input, grows, filler)))
        {
            TupleWrappers output = LiteSerializer.Deserialize<TupleWrappers>(wire, out _)!;

            Assert.Equal(input.Nullable, output.Nullable);
            Assert.Equal(input.Array, output.Array);
            Assert.Equal(input.List, output.List);
            Assert.Equal(input.Map, output.Map);
        }
    }

    [Fact]
    public void Serialize_WhenTopLevelStructGoesIntoNewArray_LeavesNothingOfTheBufferThere()
    {
        AssertNewArray(Tail());
        AssertNewArray(new Spread { A = Byte, B = Long, C = Byte });
        AssertNewArray(new Nested { Inner = new Spread { A = Byte, B = Long, C = Byte }, D = Byte });
        AssertNewArray(new Many { A = Byte, B = Int, C = Byte, D = Int, E = Byte });
        AssertNewArray(new KeyValuePair<byte, int>(Byte, Int));
        AssertNewArray((Byte, Int));
        AssertNewArray(Big(), new BigComparer());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Serialize_WhenTopLevelStructGoesIntoCallerBuffer_LeavesNothingOfTheBufferThere(bool asSpan)
    {
        AssertCallerBuffer(Tail(), asSpan);
        AssertCallerBuffer(new Spread { A = Byte, B = Long, C = Byte }, asSpan);
        AssertCallerBuffer(new Nested { Inner = new Spread { A = Byte, B = Long, C = Byte }, D = Byte }, asSpan);
        AssertCallerBuffer(new Many { A = Byte, B = Int, C = Byte, D = Int, E = Byte }, asSpan);
        AssertCallerBuffer(new KeyValuePair<byte, int>(Byte, Int), asSpan);
        AssertCallerBuffer((Byte, Int), asSpan);
        AssertCallerBuffer(Big(), asSpan, new BigComparer());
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
        int size = Unsafe.SizeOf<Spread>();
        Spread expected = new(Byte, Long, Byte);

        // The three targets of one run, one after the other.
        byte[][] runs = WriteTwice(filler =>
        {
            byte[] formatted = Filled(size, filler);
            byte[] intoArray = Filled(size, filler);
            byte[] intoSpan = Filled(size, filler);

            WriteOptimized(new Spread(Byte, Long, Byte), formatted, intoArray, intoSpan);

            return [.. formatted, .. intoArray, .. intoSpan];
        });

        foreach (byte[] image in runs.SelectMany(run => run.Chunk(size)))
        {
            AssertImage(image, expected);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining | MethodImplOptions.AggressiveOptimization)]
    private static void WriteBuilt(byte b, int i, byte[] target)
    {
        DataWriter writer = new(target);
        ClearStack();
        writer.Write(new Many(b, i, b, i, b));
    }

    [Fact]
    public void Write_WhenStructHasMoreThanFourFields_LeavesNothingOfTheBufferThere()
    {
        byte[][] images = WriteTwice(filler =>
        {
            byte[] target = Filled(Unsafe.SizeOf<Many>(), filler);
            WriteBuilt(Byte, Int, target);
            return target;
        });

        foreach (byte[] image in images)
        {
            AssertImage(image, new Many(Byte, Int, Byte, Int, Byte));
        }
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

    private static byte[] Filled(int length, byte filler) => Enumerable.Repeat(filler, length).ToArray();

    // One filler can be met by chance, two different ones in the same place cannot.
    private static byte[][] WriteTwice(Func<byte, byte[]> write)
    {
        BufferLease.ByteArrayPool.Configure(new DirtyPool(FirstFiller));
        byte[] first = write(FirstFiller);

        BufferLease.ByteArrayPool.Configure(new DirtyPool(SecondFiller));
        byte[] second = write(SecondFiller);

        Assert.Equal(first.Length, second.Length);
        Assert.DoesNotContain(true, first.Zip(second, (a, b) => a == FirstFiller && b == SecondFiller));

        return [first, second];
    }

    private static void AssertImage<T>(ReadOnlySpan<byte> image, T value, IEqualityComparer<T>? comparer = null)
    {
        Assert.Equal(Unsafe.SizeOf<T>(), image.Length);
        Assert.Equal(value, LiteSerializer.Deserialize<T>(image, out _)!, comparer ?? EqualityComparer<T>.Default);
    }

    private static byte[] Write<T>(IFormatter<T> formatter, T value, bool grows, byte filler)
    {
        DataWriter writer = grows ? new DataWriter(1) : new DataWriter(Filled(8192, filler));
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

    /// <summary>Writes <paramref name="value"/>, checks length and buffer content, and passes each read-back to <paramref name="check"/>.</summary>
    private static void AssertWritten<TOuter, T>(TOuter value, int prefix, bool grows, Action<TOuter> check)
    {
        IFormatter<TOuter> formatter = FormatterProvider.Get<TOuter>();

        foreach (byte[] wire in WriteTwice(filler => Write(formatter, value, grows, filler)))
        {
            Assert.Equal(prefix + Unsafe.SizeOf<T>(), wire.Length);

            DataReader reader = new(wire);
            check(formatter.Deserialize(ref reader));
        }
    }

    private static void AssertEveryPosition<T>(T value, bool grows, IEqualityComparer<T>? comparer = null)
        where T : unmanaged
    {
        FormatterProvider.RegisterAllFormatters<T>();
        comparer ??= EqualityComparer<T>.Default;

        AssertWritten<T, T>(value, 0, grows, output => Assert.Equal(value, output, comparer));
        AssertWritten<T?, T>(value, 1, grows, output => Assert.Equal(value, output!.Value, comparer));
        AssertWritten<T[], T>([value], 4, grows, output => Assert.Equal(value, output[0], comparer));
        AssertWritten<List<T>, T>([value], 4, grows, output => Assert.Equal(value, output[0], comparer));
        AssertWritten<Memory<T>, T>(new T[] { value }, 4, grows, output => Assert.Equal(value, output.Span[0], comparer));
        AssertWritten<Dictionary<int, T>, T>(new() { [Int] = value }, 8, grows, output => Assert.Equal(value, output[Int], comparer));
    }

    private static void AssertMember<THolder, T>(THolder holder, bool grows, IEqualityComparer<T>? comparer = null)
        where THolder : class, IHolder<T>
    {
        AssertWritten<THolder, T>(
            holder, 0, grows, output => Assert.Equal(holder.Value, output.Value, comparer ?? EqualityComparer<T>.Default));
    }

    private static void AssertNewArray<T>(T value, IEqualityComparer<T>? comparer = null)
    {
        byte[][] images = WriteTwice(_ =>
        {
            ClearStack();
            return LiteSerializer.Serialize(value);
        });

        foreach (byte[] image in images)
        {
            AssertImage(image, value, comparer);
        }
    }

    private static void AssertCallerBuffer<T>(T value, bool asSpan, IEqualityComparer<T>? comparer = null)
    {
        byte[][] images = WriteTwice(filler =>
        {
            byte[] buffer = Filled(Unsafe.SizeOf<T>() + 8, filler);

            ClearStack();
            int written = asSpan ? LiteSerializer.Serialize(value, buffer.AsSpan()) : LiteSerializer.Serialize(value, buffer);

            Assert.All(buffer.Skip(written), b => Assert.Equal(filler, b));
            return buffer[..written];
        });

        foreach (byte[] image in images)
        {
            AssertImage(image, value, comparer);
        }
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

    private sealed class DirtyPool(byte filler) : IBufferPoolManager
    {
        public byte[] Rent(int minimumLength = 256)
        {
            byte[] array = ArrayPool<byte>.Shared.Rent(minimumLength);
            array.AsSpan().Fill(filler);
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
}
