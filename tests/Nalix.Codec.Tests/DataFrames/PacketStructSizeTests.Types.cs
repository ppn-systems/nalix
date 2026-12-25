// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Nalix.Abstractions.Serialization;

namespace Nalix.Codec.Tests.DataFrames;

public sealed partial class PacketStructSizeTests
{
    [InlineArray(16)]
    public struct Ints16 : IEquatable<Ints16>
    {
        private int _element;

        public readonly bool Equals(Ints16 other) => ((ReadOnlySpan<int>)this).SequenceEqual(other);

        public override readonly bool Equals(object? obj) => obj is Ints16 other && this.Equals(other);

        public override readonly int GetHashCode() => this[0];
    }

    [InlineArray(4)]
    public struct Holes4 : IEquatable<Holes4>
    {
        private Holed _element;

        public readonly bool Equals(Holes4 other) => ((ReadOnlySpan<Holed>)this).SequenceEqual(other);

        public override readonly bool Equals(object? obj) => obj is Holes4 other && this.Equals(other);

        public override readonly int GetHashCode() => this[0].A;
    }

    [InlineArray(4)]
    public struct Quad : IEquatable<Quad>
    {
        private int _element;

        public readonly bool Equals(Quad other) => ((ReadOnlySpan<int>)this).SequenceEqual(other);

        public override readonly bool Equals(object? obj) => obj is Quad other && this.Equals(other);

        public override readonly int GetHashCode() => this[0];
    }

    public struct InlineHolder
    {
        public byte Tag;
        public Ints16 Data;
    }

    [GenerateFormatter]
    public struct FramedInline
    {
        [SerializeOrder(0)] public byte Tag;
        [SerializeOrder(1)] public Ints16 Data;
    }

    [GenerateFormatter]
    public struct FramedHoles
    {
        [SerializeOrder(0)] public byte A;
        [SerializeOrder(1)] public long B;
    }

    [GenerateFormatter]
    public struct FramedMixed
    {
        [SerializeOrder(0)] public int Id;
        [SerializeOrder(1)] public Holed Raw;
    }

    [GenerateFormatter]
    public struct FramedEmpty
    {
        [SerializeIgnore] public int Skipped;
    }

    public static class Shadow
    {
        public struct Guid
        {
            public long A;
            public long B;
            public long C;
        }

        public struct TimeSpan
        {
            public long A;
            public long B;
        }

        public struct TimeOnly
        {
            public int A;
        }

        public struct DateOnly
        {
            public long A;
        }

        public struct DateTimeOffset
        {
            public long A;
        }

        public struct Bytes32
        {
            public long A;
        }

        public struct Bytes64
        {
            public long A;
        }

        public struct PacketHeader
        {
            public const int Size = 2;
            public long A;
        }
    }

    public struct Solid
    {
        public long A;
        public long B;
    }

    public struct Holed
    {
        public byte A;
        public long B;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct Packed1
    {
        public byte A;
        public long B;
        public short C;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 2)]
    public struct Packed2
    {
        public byte A;
        public long B;
        public byte C;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    public struct Packed4
    {
        public byte A;
        public long B;
        public byte C;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct Overlapped
    {
        [FieldOffset(0)] public long Wide;
        [FieldOffset(0)] public int Low;
        [FieldOffset(8)] public byte Tail;
    }

    [StructLayout(LayoutKind.Explicit, Size = 9)]
    public struct Sized9
    {
        [FieldOffset(0)] public long A;
        [FieldOffset(8)] public byte B;
    }

    [StructLayout(LayoutKind.Auto)]
    public struct Auto
    {
        public byte A;
        public long B;
        public byte C;
    }

    public struct WithHalf
    {
        public byte A;
        public Half B;
        public byte C;
    }

    public struct WithInt128
    {
        public byte A;
        public Int128 B;
    }

    public struct WithNint
    {
        public byte A;
        public nint B;
    }

    public struct WithTuple
    {
        public byte A;
        public (int, long) B;
    }

    public struct WithDateTime
    {
        public byte A;
        public DateTime B;
        public byte C;
    }

    public struct WithDateTimeOffset
    {
        public byte A;
        public DateTimeOffset B;
        public byte C;
    }

    public struct WithOneTuple
    {
        public byte A;
        public ValueTuple<int> B;
        public byte C;
    }

    public struct WithSixTuple
    {
        public byte A;
        public (int, int, int, int, int, int) B;
        public byte C;
    }

    public struct Captured(long first, long second)
    {
        public readonly long Sum => first + second;
    }
}
