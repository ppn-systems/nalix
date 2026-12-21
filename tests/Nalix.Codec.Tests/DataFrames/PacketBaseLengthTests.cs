// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using System.Text;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;
using Nalix.Environment.Memory;

namespace Nalix.Codec.Tests.DataFrames;

public sealed partial class PacketBaseLengthTests
{
    [Theory]
    [InlineData("hello")]
    [InlineData("xin chao")]
    [InlineData("Xin chao Viet Nam")]
    [InlineData("xin chao \u4f60\u597d")]
    public void Length_WhenPacketContainsString_MatchesSerializedByteCount(string text)
    {
        StringPacket packet = new()
        {
            Message = text,
            Header = new PacketHeader { SequenceId = 42 }
        };

        byte[] bytes = packet.Serialize();

        Debug.WriteLine("text: " + text + "| bytes: " + Encoding.UTF8.GetBytes(text).Length);
        Debug.WriteLine("bytes.Length: " + bytes.Length);
        Debug.WriteLine("packet.Length: " + packet.Length);
        Assert.Equal(bytes.Length, packet.Length);

        byte[] buffer = new byte[packet.Length];
        int written = packet.Serialize(buffer);

        Assert.Equal(packet.Length, written);
        Assert.Equal(bytes, buffer);
    }

    [Fact]
    public void Length_WhenPacketContainsNestedPacket_MatchesSerializedByteCount()
    {
        ParentPacket packet = new()
        {
            Child = new ChildPacket
            {
                Value = 123456789,
                Header = new PacketHeader { SequenceId = 7 }
            }
        };

        byte[] bytes = packet.Serialize();

        Assert.Equal(bytes.Length, packet.Length);

        byte[] buffer = new byte[packet.Length];
        int written = packet.Serialize(buffer);

        Assert.Equal(packet.Length, written);
        Assert.Equal(bytes, buffer);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(32)]
    [InlineData(1024)]
    public void Length_WhenPacketContainsBufferLease_MatchesSerializedByteCount(int size)
    {
        using LeasePacket packet = new() { Payload = BufferLease.CopyFrom(new byte[size]) };

        byte[] bytes = packet.Serialize();
        byte[] buffer = new byte[packet.Length];
        int written = packet.Serialize(buffer);

        Assert.Equal(packet.Length, bytes.Length);
        Assert.Equal(packet.Length, written);
        Assert.Equal(bytes, buffer);
    }

    [Fact]
    public void Length_WhenBufferLeaseIsNull_CountsOnlyTheLengthPrefix()
    {
        using LeasePacket packet = new();

        Assert.Equal(packet.Serialize().Length, packet.Length);
    }

    [Fact]
    public void Serialize_WhenBufferIsSmallerThanDynamicLength_ThrowsArgumentException()
    {
        StringPacket packet = new()
        {
            Message = "dynamic payload"
        };

        byte[] buffer = new byte[packet.Length - 1];
        ArgumentException ex = Assert.Throws<ArgumentException>(() => packet.Serialize(buffer));

        Assert.Contains("Buffer too small", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(packet.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Length_WhenStringUsesDynamicSizeAttribute_MatchesSerializedByteCount()
    {
        DynamicHintStringPacket packet = new()
        {
            Message = "xin chao"
        };

        byte[] bytes = packet.Serialize();
        Assert.Equal(bytes.Length, packet.Length);

        byte[] buffer = new byte[packet.Length];
        int written = packet.Serialize(buffer);
        Assert.Equal(packet.Length, written);
        Assert.Equal(bytes, buffer);
    }

    [Fact]
    public void Deserialize_WhenPacketContainsHalf_ReturnsTheSerializedValue()
    {
        HalfPacket packet = new() { Value = (Half)1.5 };

        byte[] bytes = packet.Serialize();
        HalfPacket result = HalfPacket.Deserialize(bytes);

        Assert.Equal(bytes.Length, packet.Length);
        Assert.NotNull(result);
        Assert.Equal((Half)1.5, result.Value);
    }

    [Fact]
    public void Length_WhenPacketContainsInt128AndUInt128_MatchesSerializedByteCount()
    {
        WideIntegerPacket packet = new() { Signed = Int128.MinValue, Unsigned = UInt128.MaxValue };

        byte[] bytes = packet.Serialize();
        Assert.Equal(bytes.Length, packet.Length);

        byte[] buffer = new byte[packet.Length];
        int written = packet.Serialize(buffer);
        Assert.Equal(packet.Length, written);

        WideIntegerPacket result = WideIntegerPacket.Deserialize(buffer);
        Assert.NotNull(result);
        Assert.Equal(Int128.MinValue, result.Signed);
        Assert.Equal(UInt128.MaxValue, result.Unsigned);
    }

    [Fact]
    public void Length_WhenPacketContainsList_MatchesSerializedByteCount()
    {
        ListPacket packet = new()
        {
            Values = [1, 2, 3, 4, 5]
        };

        byte[] bytes = packet.Serialize();
        Assert.Equal(bytes.Length, packet.Length);

        byte[] buffer = new byte[packet.Length];
        int written = packet.Serialize(buffer);
        Assert.Equal(packet.Length, written);
        Assert.Equal(bytes, buffer);
    }

    [Fact]
    public void Length_WhenPacketContainsDictionary_MatchesSerializedByteCount()
    {
        DictionaryPacket packet = new()
        {
            Values = new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["alpha"] = 1,
                ["beta"] = 2,
                ["xin chao"] = 3
            }
        };

        byte[] bytes = packet.Serialize();
        Assert.Equal(bytes.Length, packet.Length);

        byte[] buffer = new byte[packet.Length];
        int written = packet.Serialize(buffer);
        Assert.Equal(packet.Length, written);
        Assert.Equal(bytes, buffer);
    }

    [Fact]
    public void Length_WhenPacketContainsNullDictionary_MatchesSerializedByteCount()
    {
        DictionaryPacket packet = new()
        {
            Values = null
        };

        byte[] bytes = packet.Serialize();
        Assert.Equal(bytes.Length, packet.Length);

        byte[] buffer = new byte[packet.Length];
        int written = packet.Serialize(buffer);
        Assert.Equal(packet.Length, written);
        Assert.Equal(bytes, buffer);
    }

    [Fact]
    public void Length_WhenPacketContainsLargeStringDictionary_MatchesSerializedByteCount()
    {
        StringDictionaryPacket packet = new()
        {
            Values = new Dictionary<string, string>(StringComparer.Ordinal)
        };

        for (int i = 0; i < 80; i++)
        {
            packet.Values["Field" + i.ToString("D2", System.Globalization.CultureInfo.InvariantCulture)] =
                new string((char)('a' + (i % 26)), 512);
        }

        byte[] bytes = packet.Serialize();
        Assert.Equal(bytes.Length, packet.Length);

        byte[] buffer = new byte[packet.Length];
        int written = packet.Serialize(buffer);
        Assert.Equal(packet.Length, written);
        Assert.Equal(bytes, buffer);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("xin chao \u4f60\u597d")]
    public void Length_WhenPacketContainsTupleWithString_MatchesSerializedByteCount(string text)
    {
        StringTuplePacket packet = new() { Pair = (7, text) };

        byte[] bytes = packet.Serialize();
        Assert.Equal(bytes.Length, packet.Length);

        byte[] buffer = new byte[packet.Length];
        int written = packet.Serialize(buffer);
        Assert.Equal(packet.Length, written);
        Assert.Equal(bytes, buffer);
    }

    [Fact]
    public void Deserialize_WhenPacketContainsUnmanagedTuple_ReturnsTheSerializedValue()
    {
        UnmanagedTuplePacket packet = new() { Triple = (1, 2L, (byte)3) };

        byte[] bytes = packet.Serialize();
        UnmanagedTuplePacket result = UnmanagedTuplePacket.Deserialize(bytes);

        Assert.Equal(bytes.Length, packet.Length);
        Assert.NotNull(result);
        Assert.Equal((1, 2L, (byte)3), result.Triple);
    }

    [Fact]
    public void Length_WhenPacketContainsNestedDtoWithBaseAndInternalMembers_MatchesSerializedByteCount()
    {
        NestedDtoPacket packet = new()
        {
            Payload = new NestedDto { BaseValue = 1, A = 2, Hidden = 3, Ignored = 4 }
        };

        byte[] bytes = packet.Serialize();
        Assert.Equal(bytes.Length, packet.Length);

        byte[] buffer = new byte[packet.Length];
        int written = packet.Serialize(buffer);
        Assert.Equal(packet.Length, written);
        Assert.Equal(bytes, buffer);
    }

    [Fact]
    public void Length_WhenPacketContainsFrameworkStructsWithHiddenFields_MatchesSerializedByteCount()
    {
        FrameworkStructPacket packet = new()
        {
            Pair = new KeyValuePair<int, long>(7, long.MaxValue),
            Span = 3..^2,
            Number = new System.Numerics.Complex(1.5, -2.5),
            Pointer = 42
        };

        byte[] bytes = packet.Serialize();
        Assert.Equal(bytes.Length, packet.Length);

        byte[] buffer = new byte[packet.Length];
        int written = packet.Serialize(buffer);
        Assert.Equal(packet.Length, written);

        FrameworkStructPacket result = FrameworkStructPacket.Deserialize(buffer);
        Assert.NotNull(result);
        Assert.Equal(packet.Pair, result.Pair);
        Assert.Equal(packet.Span, result.Span);
        Assert.Equal(packet.Number, result.Number);
        Assert.Equal(packet.Pointer, result.Pointer);
    }

    [Fact]
    public void Length_WhenPacketContainsStructWithTupleField_MatchesSerializedByteCount()
    {
        TupleFieldStructPacket packet = new()
        {
            Padded = new PaddedTupleStruct { Tag = 1, Pair = (2, 3) },
            Small = new SmallTupleStruct { Pair = (4, 5) }
        };

        byte[] bytes = packet.Serialize();
        Assert.Equal(bytes.Length, packet.Length);

        byte[] buffer = new byte[packet.Length];
        int written = packet.Serialize(buffer);
        Assert.Equal(packet.Length, written);

        TupleFieldStructPacket result = TupleFieldStructPacket.Deserialize(buffer);
        Assert.NotNull(result);
        Assert.Equal(packet.Padded, result.Padded);
        Assert.Equal(packet.Small, result.Small);
    }

    [Fact]
    public void Length_WhenPacketContainsStructsWithHalfOrInt128Fields_MatchesSerializedByteCount()
    {
        WideFieldStructPacket packet = new()
        {
            HalfField = new HalfFieldStruct { Tag = 1, Value = (Half)2 },
            WideField = new Int128FieldStruct { Tag = 3, Value = Int128.MaxValue },
        };

        byte[] bytes = packet.Serialize();
        Assert.Equal(bytes.Length, packet.Length);

        byte[] buffer = new byte[packet.Length];
        int written = packet.Serialize(buffer);
        Assert.Equal(packet.Length, written);

        WideFieldStructPacket result = WideFieldStructPacket.Deserialize(buffer);
        Assert.NotNull(result);
        Assert.Equal(packet.HalfField, result.HalfField);
        Assert.Equal(packet.WideField, result.WideField);
    }

    [Fact]
    public void Length_WhenPacketContainsAutoLayoutStruct_MatchesSerializedByteCount()
    {
        AutoLayoutStructPacket packet = new() { Value = new AutoLayoutStruct { A = 1, B = 2, C = 3 } };

        byte[] bytes = packet.Serialize();
        Assert.Equal(bytes.Length, packet.Length);

        AutoLayoutStructPacket result = AutoLayoutStructPacket.Deserialize(bytes);
        Assert.NotNull(result);
        Assert.Equal(packet.Value, result.Value);
    }

    internal struct HalfFieldStruct
    {
        public byte Tag;
        public Half Value;
    }

    internal struct Int128FieldStruct
    {
        public byte Tag;
        public Int128 Value;
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
    internal struct AutoLayoutStruct
    {
        public byte A;
        public long B;
        public byte C;
    }

    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Sequential)]
    internal sealed partial class WideFieldStructPacket : PacketBase<WideFieldStructPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 9999;
        [SerializeOrder(0)]
        public HalfFieldStruct HalfField { get; set; }
        [SerializeOrder(1)]
        public Int128FieldStruct WideField { get; set; }
    }

    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Sequential)]
    internal sealed partial class AutoLayoutStructPacket : PacketBase<AutoLayoutStructPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 9999;
        public AutoLayoutStruct Value { get; set; }
    }

    internal struct PaddedTupleStruct
    {
        public byte Tag;
        public (int, int) Pair;
    }

    internal struct SmallTupleStruct
    {
        public (byte, byte) Pair;
    }

    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Sequential)]
    internal sealed partial class FrameworkStructPacket : PacketBase<FrameworkStructPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 9999;
        [SerializeOrder(0)]
        public KeyValuePair<int, long> Pair { get; set; }
        [SerializeOrder(1)]
        public Range Span { get; set; }
        [SerializeOrder(2)]
        public System.Numerics.Complex Number { get; set; }
        [SerializeOrder(3)]
        public nint Pointer { get; set; }
    }

    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Sequential)]
    internal sealed partial class TupleFieldStructPacket : PacketBase<TupleFieldStructPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 9999;
        [SerializeOrder(0)]
        public PaddedTupleStruct Padded { get; set; }
        [SerializeOrder(1)]
        public SmallTupleStruct Small { get; set; }
    }

    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Sequential)]
    internal sealed partial class StringTuplePacket : PacketBase<StringTuplePacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 9999;
        public (int, string) Pair { get; set; }
    }

    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Sequential)]
    internal sealed partial class UnmanagedTuplePacket : PacketBase<UnmanagedTuplePacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 9999;
        public (int, long, byte) Triple { get; set; }
    }

    internal class NestedDtoBase
    {
        [SerializeOrder(0)]
        public long BaseValue;
    }

    [GenerateFormatter]
    internal sealed class NestedDto : NestedDtoBase
    {
        [SerializeOrder(1)]
        public int A;

        [SerializeOrder(2)]
        internal long Hidden;

        [SerializeIgnore]
        public int Ignored;

        public static NestedDto Create() => new();
    }

    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Sequential)]
    internal sealed partial class NestedDtoPacket : PacketBase<NestedDtoPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 9999;
        [SerializeOrder(0)]
        public NestedDto Payload { get; set; } = new();
    }

    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Sequential)]
    internal sealed partial class LeasePacket : PacketBase<LeasePacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 9998;
        [SerializeOrder(0)]
        public BufferLease? Payload { get; set; }

        public override void ResetForPool()
        {
            base.ResetForPool();
            this.Payload?.Dispose();
            this.Payload = null;
        }
    }

    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Sequential)]
    internal sealed partial class StringPacket : PacketBase<StringPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 9999;
        [SerializeOrder(0)]
        public string Message { get; set; } = string.Empty;
    }

    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Sequential)]
    internal sealed partial class ChildPacket : PacketBase<ChildPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 9999;
        [SerializeOrder(0)]
        public int Value { get; set; }
    }

    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Sequential)]
    internal sealed partial class ParentPacket : PacketBase<ParentPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 9999;
        public ChildPacket? Child { get; set; }
    }

    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Sequential)]
    internal sealed partial class ListPacket : PacketBase<ListPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 9999;
        public List<int>? Values { get; set; }
    }

    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Sequential)]
    internal sealed partial class DictionaryPacket : PacketBase<DictionaryPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 9999;
        public Dictionary<string, int>? Values { get; set; }
    }

    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Sequential)]
    internal sealed partial class StringDictionaryPacket : PacketBase<StringDictionaryPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 9999;
        public Dictionary<string, string>? Values { get; set; }
    }

    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Sequential)]
    internal sealed partial class DynamicHintStringPacket : PacketBase<DynamicHintStringPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 9999;
        [SerializeDynamicSize(64)]
        public string Message { get; set; } = string.Empty;
    }

    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Sequential)]
    internal sealed partial class HalfPacket : PacketBase<HalfPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 9999;
        public Half Value { get; set; }
    }

    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Sequential)]
    internal sealed partial class WideIntegerPacket : PacketBase<WideIntegerPacket>, IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 9999;
        [SerializeOrder(0)]
        public Int128 Signed { get; set; }
        [SerializeOrder(1)]
        public UInt128 Unsigned { get; set; }
    }
}














