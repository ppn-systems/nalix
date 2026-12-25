// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Security.Cryptography;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Environment.Memory;

namespace Nalix.Codec.Tests.DataFrames;

public sealed partial class PacketSizeShapeTests
{
    private static readonly Dictionary<string, Func<IPacket>> s_rows = new()
    {
        ["scalar-default"] = static () => new ScalarPacket(),
        ["scalar-empty"] = static () => new ScalarPacket { Text = "", Labelled = ("", Color.Red), MaybeNamed = new Named { Name = "" } },
        ["scalar-values"] = static () => new ScalarPacket
        {
            Number = 7,
            Color = Color.Blue,
            Text = "xin chao \u4f60\u597d \ud83d\ude80",
            MaybeNumber = 9,
            MaybeNamed = new Named { Id = 1, Name = "n\u00e9" },
            Raw = new Raw { Tag = 1, Value = 2 },
            Pair = (3, 4),
            Labelled = ("label", Color.Blue)
        },
        ["scalar-lone-surrogate"] = static () => new ScalarPacket { Text = "a\ud800" },
        ["lease-null"] = static () => new LeasePacket(),
        ["lease-values"] = static () => new LeasePacket { Payload = BufferLease.CopyFrom([1, 2, 3]) },
        ["array-null"] = static () => new ArrayPacket(),
        ["array-empty"] = static () => new ArrayPacket
        {
            Strings = [], Numbers = [], MaybeNumbers = [], MaybeNamed = [], Nodes = [], Named = [], Jagged = []
        },
        ["array-values"] = static () => new ArrayPacket
        {
            Strings = ["a", null!, "", "\u00e9"],
            Numbers = [1, 2],
            MaybeNumbers = [1, null],
            MaybeNamed = [new Named { Id = 1, Name = "x" }, null, new Named()],
            Nodes = [new Node { Text = "t", Tags = ["g", null!] }, new Node()],
            Named = [new Named { Id = 2 }, new Named { Name = "yy" }],
            Jagged = [["a"], null!, []]
        },
        ["array-null-element"] = static () => new ArrayPacket { Nodes = [null!] },
        ["sequence-null"] = static () => new SequencePacket(),
        ["sequence-empty"] = static () => new SequencePacket
        {
            Numbers = [], Strings = [], MaybeNumbers = [], Nodes = [], Nested = [], Set = [], Queue = new(), Stack = new(), ReadOnly = []
        },
        ["sequence-values"] = static () => new SequencePacket
        {
            Numbers = [1, 2],
            Strings = ["a", null!, "", "\u00e9"],
            MaybeNumbers = [1, null],
            Nodes = [new Node { Text = "t", Tags = ["g"] }, new Node()],
            Nested = [["a", "bb"], null!, []],
            Set = ["s1", "s2"],
            Queue = new(["q1", "q2"]),
            Stack = new(["k1", "k2"]),
            ReadOnly = ["r1", null!]
        },
        ["sequence-null-element"] = static () => new SequencePacket { Nodes = [null!] },
        ["immutable-default"] = static () => new ImmutablePacket(),
        ["immutable-empty"] = static () => new ImmutablePacket
        {
            Numbers = [], Strings = [], MaybeNumbers = [], Nodes = []
        },
        ["immutable-values"] = static () => new ImmutablePacket
        {
            Numbers = [1, 2],
            Strings = ["a", null!, ""],
            MaybeNumbers = [1, null],
            Nodes = [new Node { Text = "t" }]
        },
        ["dictionary-null"] = static () => new DictionaryPacket(),
        ["dictionary-empty"] = static () => new DictionaryPacket { Fixed = [], ByName = [], Names = [], Groups = [] },
        ["dictionary-values"] = static () => new DictionaryPacket
        {
            Fixed = new() { [1] = 2 },
            ByName = new() { ["a"] = 1, [""] = 2 },
            Names = new() { [1] = "one", [2] = null! },
            Groups = new() { ["g"] = ["x", "y"], ["h"] = null! }
        },
        ["memory-default"] = static () => new MemoryPacket(),
        ["memory-values"] = static () => new MemoryPacket { Numbers = new[] { 1, 2 }, Bytes = new byte[] { 3, 4, 5 } },
        ["memory-raw"] = static () => new MemoryOfRawPacket { Items = new[] { new Raw { Tag = 1, Value = 2 } } },
        ["nesting-null"] = static () => new NestingPacket(),
        ["nesting-values"] = static () => new NestingPacket
        {
            Child = new ScalarPacket { Text = "child" },
            Node = new Node { Text = "n", Tags = ["t"] },
            Named = new Named { Id = 3, Name = "s" }
        },
        ["polymorphic-null"] = static () => new PolymorphicPacket(),
        ["polymorphic-values"] = static () => new PolymorphicPacket { Child = new ScalarPacket { Text = "poly" } },
        ["tree-values"] = static () => new TreePacket
        {
            Root = new Tree { Name = "r", Children = [new Tree { Name = "c" }] },
            Forest = [new Tree { Name = "f" }, null!]
        },
        ["tree-empty"] = static () => new TreePacket(),
        ["tree-no-null"] = static () => new TreePacket { Forest = [new Tree { Name = "f", Children = [new Tree()] }] },
        ["tuple-null"] = static () => new TuplePacket(),
        ["tuple-values"] = static () => new TuplePacket { Pairs = [("a", 1), (null, 2)], Maybe = (3, "c") },
        ["wide-tuple-default"] = static () => new WideTuplePacket(),
        ["wide-tuple-values"] = static () => new WideTuplePacket { Wide = (1, 2, 3, 4, 5, "six") },
        ["memory-tuple"] = static () => new MemoryOfTuplePacket { Items = new[] { (1, (byte)2) } },
        ["grid-values"] = static () => new GridPacket { Grid = new[,] { { "a", null! }, { "", "\u00e9\u4f60" } } }
    };

    // Types that contain themselves are measured by serializing them, which allocates, and Encoding.UTF8 allocates
    // its replacement fallback for a string that is not valid UTF-16.
    private static bool AllocatesByDesign(string row)
        => row.StartsWith("tree-", StringComparison.Ordinal) || row == "scalar-lone-surrogate";

    public static TheoryData<string> Rows() => [.. s_rows.Keys];

    private static string Describe(IPacket packet)
    {
        string length = Try(() => packet.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        string bytes = Try(() =>
        {
            byte[] buffer = new byte[packet.Length];
            int written = packet.Serialize(buffer);
            return $"{written}:{Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0, written)))[..16]}";
        });
        string array = Try(() => Convert.ToHexString(SHA256.HashData(packet.Serialize()))[..16]);
        string tooSmall = Try(() => packet.Serialize(new byte[packet.Length - 1]).ToString(System.Globalization.CultureInfo.InvariantCulture));
        return $"length={length} span={bytes} array={array} short={tooSmall}";
    }

    private static string Try(Func<string> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex)
        {
            return ex.GetType().Name;
        }
    }

    [Theory]
    [MemberData(nameof(Rows))]
    public void Serialize_WithEveryShape_MatchesRecordedLengthBytesAndExceptions(string row) =>
        Assert.Equal(s_recorded[row], Describe(s_rows[row]()));

    [Theory]
    [MemberData(nameof(Rows))]
    public void Length_WithEveryShape_AllocatesNothing(string row)
    {
        if (AllocatesByDesign(row))
        {
            return;
        }

        IPacket packet = s_rows[row]();
        int warm = packet.Length;

        long before = GC.GetAllocatedBytesForCurrentThread();
        int length = packet.Length;
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(warm, length);
        Assert.Equal(0, allocated);
    }

    [Theory]
    [MemberData(nameof(Rows))]
    public void Serialize_WithEveryShapeIntoSpan_AllocatesNothing(string row)
    {
        // Rows that cannot be serialized on master record the exception instead of bytes.
        if (AllocatesByDesign(row) || s_recorded[row].Contains("Exception array=", StringComparison.Ordinal))
        {
            return;
        }

        IPacket packet = s_rows[row]();
        byte[] buffer = new byte[packet.Length];
        _ = packet.Serialize(buffer);

        long before = GC.GetAllocatedBytesForCurrentThread();
        int written = packet.Serialize(buffer);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(buffer.Length, written);
        Assert.Equal(0, allocated);
    }

    // Recorded on the code before the Length getter and StringFormatter changed. The length of memory-tuple was
    // corrected from 10 since: MemoryFormatter writes Unsafe.SizeOf<T>() bytes for its element.
    private static readonly Dictionary<string, string> s_recorded = new()
    {
        ["scalar-default"] = "length=48 span=48:30DD04E44259905A array=30DD04E44259905A short=ArgumentException",
        ["scalar-empty"] = "length=56 span=56:E3B939E0EF419143 array=E3B939E0EF419143 short=ArgumentException",
        ["scalar-values"] = "length=88 span=88:4D4F8E7A5D7B52F7 array=4D4F8E7A5D7B52F7 short=ArgumentException",
        ["scalar-lone-surrogate"] = "length=52 span=52:F97343D90639187E array=F97343D90639187E short=ArgumentException",
        ["lease-null"] = "length=10 span=10:987863D2DF8432D2 array=987863D2DF8432D2 short=ArgumentException",
        ["lease-values"] = "length=13 span=13:58FF70D59C2968C3 array=58FF70D59C2968C3 short=ArgumentException",
        ["array-null"] = "length=34 span=34:789540A407D116E1 array=789540A407D116E1 short=ArgumentException",
        ["array-empty"] = "length=34 span=34:92BCAFB8347D9E00 array=92BCAFB8347D9E00 short=ArgumentException",
        ["array-values"] = "length=148 span=148:F196234EC8642AE5 array=F196234EC8642AE5 short=ArgumentException",
        ["array-null-element"] = "length=34 span=ArgumentNullException array=ArgumentNullException short=ArgumentException",
        ["sequence-null"] = "length=42 span=42:33F597428C7F68E6 array=33F597428C7F68E6 short=ArgumentException",
        ["sequence-empty"] = "length=42 span=42:F59B1AD65FC3B2A1 array=F59B1AD65FC3B2A1 short=ArgumentException",
        ["sequence-values"] = "length=166 span=166:8C72A2DE99169448 array=8C72A2DE99169448 short=ArgumentException",
        ["sequence-null-element"] = "length=42 span=ArgumentNullException array=ArgumentNullException short=ArgumentException",
        ["immutable-default"] = "length=22 span=22:F42B1FB779D984F6 array=F42B1FB779D984F6 short=ArgumentException",
        ["immutable-empty"] = "length=22 span=22:D4AEA158FF5D631B array=D4AEA158FF5D631B short=ArgumentException",
        ["immutable-values"] = "length=58 span=58:1D63C8A68B0AE60A array=1D63C8A68B0AE60A short=ArgumentException",
        ["dictionary-null"] = "length=22 span=22:356CF81CDF4CCCC6 array=356CF81CDF4CCCC6 short=ArgumentException",
        ["dictionary-empty"] = "length=22 span=22:093F6E942AB7AB45 array=093F6E942AB7AB45 short=ArgumentException",
        ["dictionary-values"] = "length=94 span=94:E53F1921CAB089D5 array=E53F1921CAB089D5 short=ArgumentException",
        ["memory-default"] = "length=14 span=14:8847209B2CFFCA80 array=8847209B2CFFCA80 short=ArgumentException",
        ["memory-values"] = "length=25 span=25:EC2E9AAEC040E7B5 array=EC2E9AAEC040E7B5 short=ArgumentException",
        ["memory-raw"] = "length=26 span=SerializationFailureException array=SerializationFailureException short=ArgumentException",
        ["nesting-null"] = "length=14 span=ArgumentNullException array=ArgumentNullException short=ArgumentException",
        ["nesting-values"] = "length=82 span=82:2B2A7348A096AFDF array=2B2A7348A096AFDF short=ArgumentException",
        ["polymorphic-null"] = "length=6 span=SerializationFailureException array=SerializationFailureException short=ArgumentException",
        ["polymorphic-values"] = "length=6 span=SerializationFailureException array=SerializationFailureException short=ArgumentException",
        ["tree-values"] = "length=37 span=ArgumentNullException array=ArgumentNullException short=ArgumentException",
        ["tree-empty"] = "length=18 span=18:A8A04CF169988C3E array=A8A04CF169988C3E short=ArgumentException",
        ["tree-no-null"] = "length=35 span=35:D18F1D3E1ABB0945 array=D18F1D3E1ABB0945 short=ArgumentException",
        ["tuple-null"] = "length=11 span=11:5247153B6B671790 array=5247153B6B671790 short=ArgumentException",
        ["tuple-values"] = "length=37 span=37:142E9865BD1CE2D1 array=142E9865BD1CE2D1 short=ArgumentException",
        ["wide-tuple-default"] = "length=6 span=SerializationFailureException array=SerializationFailureException short=ArgumentException",
        ["wide-tuple-values"] = "length=6 span=SerializationFailureException array=SerializationFailureException short=ArgumentException",
        ["memory-tuple"] = "length=18 span=SerializationFailureException array=SerializationFailureException short=ArgumentException",
        ["grid-values"] = "length=32 span=SerializationFailureException array=SerializationFailureException short=ArgumentException"
    };
}
