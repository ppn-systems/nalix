// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Linq;
using Microsoft.CodeAnalysis;
using Nalix.Analyzers.Generators;
using Nalix.Analyzers.Tests.TestSupport;
using Xunit;

namespace Nalix.Analyzers.Tests.Generators;

/// <summary>
/// Layer 1 (generator-output) tests for <see cref="PacketSchemaGenerator"/>.
/// </summary>
public sealed class PacketSchemaGeneratorTests
{
    private const string PartialPacketSource = """
        using Nalix.Abstractions.Networking.Packets;
        using Nalix.Codec.DataFrames;

        namespace GenHarness.Schema;

        [Packet]
        public sealed partial class SchemaPacket : PacketBase<SchemaPacket>, IPacketStaticOpcode
        {
            public static ushort StaticOpCode => 6001;
        }
        """;

    private const string NonPartialPacketSource = """
        using Nalix.Abstractions.Networking.Packets;
        using Nalix.Codec.DataFrames;

        namespace GenHarness.Schema;

        [Packet]
        public sealed class NotPartialPacket : PacketBase<NotPartialPacket>, IPacketStaticOpcode
        {
            public static ushort StaticOpCode => 6002;
        }
        """;

    [Fact]
    public void Generate_PartialPacket_EmitsLengthAndResetForPool()
    {
        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new PacketSchemaGenerator(), PartialPacketSource);

        Assert.Empty(result.GeneratorDiagnostics);

        (string HintName, string Text) packetSource = result.GeneratedSources
            .Single(static s => s.HintName.Contains("SchemaPacket"));
        Assert.Contains("override", packetSource.Text);
        Assert.Contains("Length", packetSource.Text);
    }

    [Fact]
    public void Generate_SameSourceTwice_EmitsIdenticalOutput() =>
        GeneratorDriverHarness.AssertDeterministic(new PacketSchemaGenerator(), PartialPacketSource);

    [Fact]
    public void Generate_NonPartialPacketClass_ReportsNalix060()
    {
        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new PacketSchemaGenerator(), NonPartialPacketSource);

        string[] ids = [.. result.GeneratorDiagnostics.Select(static d => d.Id)];
        Assert.Contains("NALIX060", ids);

        // A missing partial modifier must not be silently dropped: no schema source should be
        // emitted for this type despite the diagnostic being the only observable signal.
        Assert.DoesNotContain(result.GeneratedSources, static s => s.Text.Contains("NotPartialPacket"));
    }

    [Theory]
    [InlineData("public partial struct Outer", "partial struct Outer")]
    [InlineData("public partial record Outer", "partial record Outer")]
    [InlineData("public partial record struct Outer", "partial record struct Outer")]
    [InlineData("public static partial class Outer", "partial class Outer")]
    public void Generate_PacketNestedInContainer_ReopensContainerWithItsOwnKind(string containerDeclaration, string expectedOpener)
    {
        string source = $$"""
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Codec.DataFrames;

            namespace GenHarness.Schema.Nested;

            {{containerDeclaration}}
            {
                [Packet]
                public sealed partial class InnerPacket : PacketBase<InnerPacket>, IPacketStaticOpcode
                {
                    public static ushort StaticOpCode => 6020;
                }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new PacketSchemaGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        (string HintName, string Text) packetSource = result.GeneratedSources
            .Single(static s => s.HintName.Contains("InnerPacket"));
        Assert.Contains(expectedOpener + System.Environment.NewLine, packetSource.Text);
    }

    [Fact]
    public void Generate_PacketNestedInGenericContainer_SkipsStaticSizeRegistrationAndCompiles()
    {
        const string source = """
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Codec.DataFrames;

            namespace GenHarness.Schema.Nested;

            public static partial class Channel<TState>
            {
                [Packet]
                public sealed partial class StatePacket : PacketBase<StatePacket>, IPacketStaticOpcode
                {
                    public static ushort StaticOpCode => 6021;

                    public int Value { get; set; }
                }
            }

            [Packet]
            public sealed partial class PlainPacket : PacketBase<PlainPacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 6022;
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new PacketSchemaGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        string initializer = result.GeneratedSources.Single(static s => s.HintName == "PacketSchemaGenerated.g.cs").Text;
        Assert.DoesNotContain("StatePacket", initializer);
        Assert.Contains("PacketSchema<global::GenHarness.Schema.Nested.PlainPacket>.StaticSize = 6;", initializer);
        Assert.Contains("partial class Channel<TState>", result.GeneratedSources.Single(static s => s.HintName.Contains("StatePacket")).Text);
    }

    [Fact]
    public void Generate_GenericPacket_ReopensItWithItsTypeParametersAndCompiles()
    {
        const string source = """
            using System.Collections.Generic;
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Serialization;
            using Nalix.Codec.DataFrames;

            namespace GenHarness.Schema.Generic;

            [Packet]
            public sealed partial class EnvelopePacket<TTag> : PacketBase<EnvelopePacket<TTag>>, IPacketStaticOpcode
                where TTag : struct
            {
                public static ushort StaticOpCode => 6023;

                [SerializeOrder(0)]
                public int Value { get; set; }

                [SerializeOrder(1)]
                public List<int> Items { get; set; } = [];
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new PacketSchemaGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        string packetSource = result.GeneratedSources.Single(static s => s.HintName.Contains("EnvelopePacket")).Text;
        Assert.Contains("partial class EnvelopePacket<TTag>" + System.Environment.NewLine, packetSource);
        Assert.DoesNotContain("EnvelopePacket", result.GeneratedSources.Single(static s => s.HintName == "PacketSchemaGenerated.g.cs").Text);
    }

    [Fact]
    public void Generate_IgnoredAndSkipCleanMembers_EmitsSelectiveResetForPool()
    {
        const string source = """
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Pooling;
            using Nalix.Codec.DataFrames;
            using Nalix.Codec.Serialization;

            namespace GenHarness.Schema;

            [Packet]
            [SerializePackable(SerializeLayout.Explicit)]
            public sealed partial class PoolSafetyPacket : PacketBase<PoolSafetyPacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 6003;

                [SerializeOrder(0)]
                public int WireValue { get; set; }

                [SerializeIgnore]
                public string? CachedTag { get; set; }

                [SerializeIgnore]
                private int _transientCounter;

                [SerializeOrder(1)]
                [SkipClean]
                public int PreservedSlot { get; set; }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new PacketSchemaGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);

        (string HintName, string Text) packetSource = result.GeneratedSources
            .Single(static s => s.HintName.Contains("PoolSafetyPacket"));

        Assert.Contains("this.WireValue = default;", packetSource.Text);
        Assert.Contains("this.CachedTag = string.Empty;", packetSource.Text);
        Assert.Contains("this._transientCounter = default;", packetSource.Text);
        Assert.DoesNotContain("this.PreservedSlot =", packetSource.Text);
    }

    [Fact]
    public void Generate_BaseMembersWithPrivateSetterOrPrivateField_LeavesThemOutOfResetForPoolAndCompiles()
    {
        const string source = """
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Serialization;
            using Nalix.Codec.DataFrames;

            namespace GenHarness.Schema;

            public abstract class AuditedPacket<TSelf> : PacketBase<TSelf>
                where TSelf : AuditedPacket<TSelf>, IPacketStaticOpcode, new()
            {
                [SerializeOrder(0)]
                public int Code { get; private set; }

                [SerializeOrder(1)]
                private int _revision;

                public void Stamp(int code, int revision)
                {
                    this.Code = code;
                    _revision = revision;
                }
            }

            [Packet]
            public sealed partial class AuditedValuePacket : AuditedPacket<AuditedValuePacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 6013;

                [SerializeOrder(2)]
                public int Value { get; set; }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new PacketSchemaGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        string packetSource = result.GeneratedSources.Single(static s => s.HintName.Contains("AuditedValuePacket")).Text;
        Assert.Contains("this.Value = default;", packetSource);
        Assert.DoesNotContain("this.Code =", packetSource);
        Assert.DoesNotContain("this._revision =", packetSource);
    }

    [Fact]
    public void Generate_PacketMembersNamedWithKeywords_EscapesMemberAccessAndCompiles()
    {
        const string source = """
            using System.Collections.Generic;
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Serialization;
            using Nalix.Codec.DataFrames;

            namespace GenHarness.Schema;

            [Packet]
            public sealed partial class KeywordPacket : PacketBase<KeywordPacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 6011;

                [SerializeOrder(0)]
                public int @class { get; set; }

                [SerializeOrder(1)]
                public string @string { get; set; } = string.Empty;

                [SerializeOrder(2)]
                public List<int> @params { get; set; } = [];
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new PacketSchemaGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);
    }

    [Fact]
    public void Generate_PacketInNamespaceNamedWithKeywords_EmitsLengthAndCompiles()
    {
        const string source = """
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Serialization;
            using Nalix.Codec.DataFrames;

            namespace GenHarness.@event.@class;

            [Packet]
            public sealed partial class KeywordNamespacePacket : PacketBase<KeywordNamespacePacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 6012;

                [SerializeOrder(0)]
                public int Value { get; set; }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new PacketSchemaGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);
        Assert.Contains(result.GeneratedSources, static s => s.HintName == "GenHarness.event.class.KeywordNamespacePacket.Packet.g.cs");
        Assert.Contains(
            "PacketSchema<global::GenHarness.@event.@class.KeywordNamespacePacket>.StaticSize = 10;",
            result.GeneratedSources.Single(static s => s.HintName == "PacketSchemaGenerated.g.cs").Text);
    }

    [Fact]
    public void Generate_PacketOverridingBaseProperty_CountsItOnceInLength()
    {
        const string source = """
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Serialization;
            using Nalix.Codec.DataFrames;

            namespace GenHarness.Schema;

            public abstract class CodedPacket<TSelf> : PacketBase<TSelf>
                where TSelf : CodedPacket<TSelf>, IPacketStaticOpcode, new()
            {
                [SerializeOrder(0)]
                public abstract int Code { get; set; }
            }

            [Packet]
            public sealed partial class OverridingPacket : CodedPacket<OverridingPacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 6012;

                public override int Code { get; set; }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new PacketSchemaGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        (string _, string text) = result.GeneratedSources.Single(static s => s.HintName.Contains("OverridingPacket"));
        _ = Assert.Single(text.Split('\n'), static l => l.Contains("size += 4; // Int32 Code", System.StringComparison.Ordinal));
        Assert.Contains("StaticSize = 10;", result.GeneratedSources.Single(static s => s.HintName == "PacketSchemaGenerated.g.cs").Text);
    }

    [Fact]
    public void Generate_FixedSizePacketWithUnmanagedTuple_SizesTupleWithUnsafeSizeOf()
    {
        const string source = """
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Serialization;
            using Nalix.Codec.DataFrames;

            namespace GenHarness.Schema;

            [Packet]
            public sealed partial class FixedTuplePacket : PacketBase<FixedTuplePacket>, IFixedSizeSerializable, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 6013;

                [SerializeOrder(0)]
                public int Code { get; set; }

                [SerializeOrder(1)]
                public (byte, long) Padded { get; set; }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new PacketSchemaGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        (string _, string text) = result.GeneratedSources.Single(static s => s.HintName.Contains("FixedTuplePacket"));
        Assert.Contains("public static int Size => 10 + global::System.Runtime.CompilerServices.Unsafe.SizeOf<(byte, long)>();", text, System.StringComparison.Ordinal);

        // StaticSize is as tight as Size: header, Code, and the tuple written raw, padding included.
        Assert.Contains(
            "StaticSize = 10 + global::System.Runtime.CompilerServices.Unsafe.SizeOf<(byte, long)>();",
            result.GeneratedSources.Single(static s => s.HintName == "PacketSchemaGenerated.g.cs").Text);
    }

    [Fact]
    public void Generate_ReadOnlyListAndImmutableArrayMembers_EmitsDynamicLengthExpression()
    {
        const string source = """
            using System.Collections.Generic;
            using System.Collections.Immutable;
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Serialization;
            using Nalix.Codec.DataFrames;
            using Nalix.Codec.Serialization;

            namespace GenHarness.Schema;

            [Packet]
            [SerializePackable(SerializeLayout.Explicit)]
            public sealed partial class CollectionLengthsPacket : PacketBase<CollectionLengthsPacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 6004;

                [SerializeOrder(0)]
                public IReadOnlyList<int> Ids { get; set; } = [];

                [SerializeOrder(1)]
                public ImmutableArray<byte> Payload { get; set; } = ImmutableArray<byte>.Empty;
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new PacketSchemaGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        (string _, string text) = result.GeneratedSources.Single(static s => s.HintName.Contains("CollectionLengthsPacket"));
        Assert.Contains(".Ids.Count * 4", text);
        Assert.Contains(".Payload.Length", text);
    }

    [Fact]
    public void Generate_FormatterStructMember_SizesSerializedMembersWithoutPadding()
    {
        const string source = """
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Serialization;
            using Nalix.Codec.DataFrames;

            namespace GenHarness.Schema;

            [GenerateFormatter]
            public partial struct PaddedDto
            {
                public byte Tag;
                public long Number;

                [SerializeIgnore]
                public int Skipped;
            }

            [GenerateFormatter]
            public partial struct DynamicDto
            {
                public int Id;
                public string Name;
            }

            public struct RawHolder
            {
                public PaddedDto Inner;
                public byte Trailer;
            }

            [Packet]
            public sealed partial class FormatterStructPacket : PacketBase<FormatterStructPacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 6012;

                [SerializeOrder(0)]
                public PaddedDto Padded { get; set; }

                [SerializeOrder(1)]
                public DynamicDto Dynamic { get; set; }

                [SerializeOrder(2)]
                public RawHolder Raw { get; set; }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new PacketSchemaGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        (string _, string text) = result.GeneratedSources.Single(static s => s.HintName.Contains("FormatterStructPacket"));
        Assert.Contains("size += 9; // PaddedDto Padded", text, System.StringComparison.Ordinal);
        Assert.Contains("this.Dynamic.Name", text, System.StringComparison.Ordinal);
        Assert.Contains("size += global::System.Runtime.CompilerServices.Unsafe.SizeOf<global::GenHarness.Schema.RawHolder>(); // RawHolder Raw", text, System.StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_PacketWithIndexer_LeavesIndexerOutOfLength()
    {
        const string source = """
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Serialization;
            using Nalix.Codec.DataFrames;

            namespace GenHarness.Schema;

            [Packet]
            public sealed partial class IndexedPacket : PacketBase<IndexedPacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 6010;

                [SerializeOrder(0)]
                public int Value { get; set; }

                public int this[int index] => Value + index;
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new PacketSchemaGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        (string _, string text) = result.GeneratedSources.Single(static s => s.HintName.Contains("IndexedPacket"));
        Assert.DoesNotContain("this[]", text, System.StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_PacketWithSelfReferencingFormatterTypes_MeasuresRecursiveValuesAtRunTime()
    {
        const string source = """
            using System.Collections.Generic;
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Serialization;
            using Nalix.Codec.DataFrames;

            namespace GenHarness.Schema;

            [GenerateFormatter]
            public sealed class TreeNode
            {
                public static TreeNode Create() => new();

                [SerializeOrder(0)]
                public int Id { get; set; }

                [SerializeOrder(1)]
                public List<TreeNode> Children { get; set; } = new();
            }

            [GenerateFormatter]
            public sealed class ChainItem
            {
                public static ChainItem Create() => new();

                [SerializeOrder(0)]
                public int Value { get; set; }

                [SerializeOrder(1)]
                public ChainItem Next { get; set; }
            }

            [Packet]
            public sealed partial class RecursivePacket : PacketBase<RecursivePacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 6012;

                [SerializeOrder(0)]
                public TreeNode Root { get; set; } = new();

                [SerializeOrder(1)]
                public ChainItem Head { get; set; } = new();
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new PacketSchemaGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        (string _, string text) = result.GeneratedSources.Single(static s => s.HintName.Contains("RecursivePacket"));
        Assert.Contains("var _c0 = this.Root.Children;", text, System.StringComparison.Ordinal);
        Assert.Contains("for (int _i0 = 0; _i0 < _c0.Count; _i0++)", text, System.StringComparison.Ordinal);
        Assert.Contains("var _e0 = _c0[_i0];", text, System.StringComparison.Ordinal);
        Assert.Contains("size += (_e0 is null ? 0 : global::Nalix.Codec.Serialization.LiteSerializer.Serialize(_e0).Length);", text, System.StringComparison.Ordinal);
        Assert.Contains("global::Nalix.Codec.Serialization.LiteSerializer.Serialize(this.Head.Next).Length", text, System.StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_PacketWithCollectionMembers_EmitsWarningFreeLoopsWithoutDelegates()
    {
        const string source = """
            #nullable enable
            using System.Collections.Generic;
            using System.Collections.Immutable;
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Serialization;
            using Nalix.Codec.DataFrames;

            namespace GenHarness.Schema;

            public sealed class Item
            {
                public string? Name { get; set; }
                public List<string?>? Tags { get; set; }
            }

            [Packet]
            public sealed partial class LoopPacket : PacketBase<LoopPacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 6013;

                [SerializeOrder(0)] public string?[]? Array { get; set; }
                [SerializeOrder(1)] public string[,]? Grid { get; set; }
                [SerializeOrder(2)] public List<Item?>? Items { get; set; }
                [SerializeOrder(3)] public IReadOnlyList<string>? ReadOnly { get; set; }
                [SerializeOrder(4)] public ImmutableArray<int?> Immutable { get; set; }
                [SerializeOrder(5)] public Dictionary<string, List<Item>>? Map { get; set; }
                [SerializeOrder(6)] public HashSet<(string?, int)>? Set { get; set; }

                // The generated reset does not compile for a multidimensional array.
                public override void ResetForPool() => base.ResetForPool();
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new PacketSchemaGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);
        Assert.Empty(result.OutputCompilation.GetDiagnostics().Where(static d =>
            d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Warning &&
            d.Location.SourceTree?.FilePath.EndsWith(".g.cs", System.StringComparison.Ordinal) == true));

        (string _, string text) = result.GeneratedSources.Single(static s => s.HintName.Contains("LoopPacket"));
        Assert.DoesNotContain("Func<", text, System.StringComparison.Ordinal);
        Assert.Contains("foreach (var _e0 in _c0)", text, System.StringComparison.Ordinal);
        Assert.Contains("for (int _i0 = 0; _i0 < _c0.Count; _i0++)", text, System.StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("MapPacket", false)]
    [InlineData("NestedClassPacket", false)]
    [InlineData("NullableStructPacket", false)]
    [InlineData("TuplePacket", false)]
    [InlineData("FlatPacket", true)]
    public void Generate_LengthGetter_IsInlinedOnlyWithoutLoop(string packet, bool inlined)
    {
        const string source = """
            #nullable enable
            using System.Collections.Generic;
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Serialization;
            using Nalix.Codec.DataFrames;

            namespace GenHarness.Schema;

            public sealed class Inner
            {
                public List<string>? Tags { get; set; }
            }

            public struct Holder
            {
                public string[]? Names { get; set; }
            }

            [Packet]
            public sealed partial class MapPacket : PacketBase<MapPacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 6014;

                [SerializeOrder(0)] public Dictionary<string, int>? Map { get; set; }
            }

            [Packet]
            public sealed partial class NestedClassPacket : PacketBase<NestedClassPacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 6015;

                [SerializeOrder(0)] public Inner? Child { get; set; }
            }

            [Packet]
            public sealed partial class NullableStructPacket : PacketBase<NullableStructPacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 6016;

                [SerializeOrder(0)] public Holder? Maybe { get; set; }
            }

            [Packet]
            public sealed partial class TuplePacket : PacketBase<TuplePacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 6017;

                [SerializeOrder(0)] public (string[]?, int) Pair { get; set; }
            }

            [Packet]
            public sealed partial class FlatPacket : PacketBase<FlatPacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 6018;

                [SerializeOrder(0)] public int Number { get; set; }
                [SerializeOrder(1)] public string? Text { get; set; }
                [SerializeOrder(2)] public int? Maybe { get; set; }
                [SerializeOrder(3)] public int[]? Numbers { get; set; }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new PacketSchemaGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        (string _, string text) = result.GeneratedSources.Single(s => s.HintName.Contains(packet));
        string getter = text[text.IndexOf("public override int Length", System.StringComparison.Ordinal)..];
        getter = getter[..getter.IndexOf("return size;", System.StringComparison.Ordinal)];
        Assert.Equal(inlined, getter.Contains("AggressiveInlining", System.StringComparison.Ordinal));
    }

    [Fact]
    public void Generate_RawUnmanagedStructMembersWithoutStaticLayout_EmitsUnsafeSizeOf()
    {
        const string source = """
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Serialization;
            using Nalix.Codec.DataFrames;

            namespace GenHarness.Schema;

            // Shaped like a framework reference-assembly struct whose real fields are hidden.
            public readonly struct OpaqueStruct
            {
                private readonly int _dummyPrimitive;
            }

            public struct TupleFieldStruct
            {
                public byte Tag;
                public (int, int) Pair;
            }

            [Packet]
            public sealed partial class RawStructPacket : PacketBase<RawStructPacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 6011;

                [SerializeOrder(0)]
                public nint Pointer { get; set; }

                [SerializeOrder(1)]
                public OpaqueStruct Opaque { get; set; }

                [SerializeOrder(2)]
                public TupleFieldStruct Padded { get; set; }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new PacketSchemaGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        (string _, string text) = result.GeneratedSources.Single(static s => s.HintName.Contains("RawStructPacket"));
        Assert.Contains("Unsafe.SizeOf<nint>()", text, System.StringComparison.Ordinal);
        Assert.Contains("Unsafe.SizeOf<global::GenHarness.Schema.OpaqueStruct>()", text, System.StringComparison.Ordinal);
        Assert.Contains("Unsafe.SizeOf<global::GenHarness.Schema.TupleFieldStruct>()", text, System.StringComparison.Ordinal);

        Assert.Contains(
            "StaticSize = 6 + global::System.Runtime.CompilerServices.Unsafe.SizeOf<nint>()"
            + " + global::System.Runtime.CompilerServices.Unsafe.SizeOf<global::GenHarness.Schema.OpaqueStruct>()"
            + " + global::System.Runtime.CompilerServices.Unsafe.SizeOf<global::GenHarness.Schema.TupleFieldStruct>();",
            result.GeneratedSources.Single(static s => s.HintName == "PacketSchemaGenerated.g.cs").Text);
    }

    [Fact]
    public void Generate_PacketWithNestedFormatterTypes_CountsTheirMembersInStaticSize()
    {
        const string source = """
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Serialization;
            using Nalix.Codec.DataFrames;

            namespace GenHarness.Schema;

            [GenerateFormatter]
            public sealed class TinyFlags
            {
                public static TinyFlags Create() => new();

                [SerializeOrder(0)]
                public byte Value { get; set; }
            }

            [GenerateFormatter]
            public partial struct OptionalCount
            {
                [SerializeOrder(0)]
                public int? Count { get; set; }
            }

            [Packet]
            public sealed partial class NestedFormatterPacket : PacketBase<NestedFormatterPacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 6031;

                [SerializeOrder(0)]
                public TinyFlags Flags { get; set; } = new();

                [SerializeOrder(1)]
                public OptionalCount Count { get; set; }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new PacketSchemaGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        // Header (6) + TinyFlags (1) + OptionalCount (1, the presence byte of its null int?).
        Assert.Contains(
            "PacketSchema<global::GenHarness.Schema.NestedFormatterPacket>.StaticSize = 8;",
            result.GeneratedSources.Single(static s => s.HintName == "PacketSchemaGenerated.g.cs").Text);
    }

    [Fact]
    public void Generate_UserStructNamedGuid_TakesItsSizeFromTheRuntime()
    {
        const string source = """
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Serialization;
            using Nalix.Codec.DataFrames;

            namespace GenHarness.Schema;

            public struct Guid
            {
                public long A;
                public long B;
                public long C;
            }

            [Packet]
            public sealed partial class ShadowPacket : PacketBase<ShadowPacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 6040;

                [SerializeOrder(0)] public Guid Mine { get; set; }
                [SerializeOrder(1)] public System.Guid Theirs { get; set; }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new PacketSchemaGenerator(), source);

        GeneratorDriverHarness.AssertNoCompileErrors(result);
        (string _, string text) = result.GeneratedSources.Single(static s => s.HintName.Contains("ShadowPacket"));
        Assert.Contains(
            "size += global::System.Runtime.CompilerServices.Unsafe.SizeOf<global::GenHarness.Schema.Guid>(); // Guid Mine",
            text,
            System.StringComparison.Ordinal);
        Assert.Contains("size += 16; // Guid Theirs", text, System.StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_PrivateNestedStructMember_CountsOneByteInStaticSize()
    {
        const string source = """
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Serialization;
            using Nalix.Codec.DataFrames;

            namespace GenHarness.Schema;

            [Packet]
            public sealed partial class HiddenPacket : PacketBase<HiddenPacket>, IPacketStaticOpcode
            {
                private struct Hidden
                {
                    public long A;
                    public long B;
                }

                public static ushort StaticOpCode => 6041;

                [SerializeOrder(0)] private Hidden Value { get; set; }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new PacketSchemaGenerator(), source);

        GeneratorDriverHarness.AssertNoCompileErrors(result);
        (string _, string text) = result.GeneratedSources.Single(static s => s.HintName.Contains("HiddenPacket"));
        Assert.Contains("Unsafe.SizeOf<global::GenHarness.Schema.HiddenPacket.Hidden>()", text, System.StringComparison.Ordinal);
        Assert.Contains("StaticSize = 7;", result.GeneratedSources.Single(static s => s.HintName == "PacketSchemaGenerated.g.cs").Text);
    }

    [Fact]
    public void Generate_TupleThatCannotBeNamed_CountsItsItemsInStaticSize()
    {
        const string source = """
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Serialization;
            using Nalix.Codec.DataFrames;

            namespace GenHarness.Schema;

            [Packet]
            public sealed partial class HiddenTuplePacket : PacketBase<HiddenTuplePacket>, IPacketStaticOpcode
            {
                private struct Hidden
                {
                    public long A;
                }

                public static ushort StaticOpCode => 6042;

                [SerializeOrder(0)] private (Hidden, long) Value { get; set; }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new PacketSchemaGenerator(), source);

        GeneratorDriverHarness.AssertNoCompileErrors(result);
        // The header, at least 1 for the item that cannot be named, and the long.
        Assert.Contains("StaticSize = 15;", result.GeneratedSources.Single(static s => s.HintName == "PacketSchemaGenerated.g.cs").Text);
    }

    [Fact]
    public void Generate_FormatterStructWithPrivateStructField_Compiles()
    {
        const string source = """
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Serialization;
            using Nalix.Codec.DataFrames;

            namespace GenHarness.Schema;

            [GenerateFormatter]
            public struct Keeper
            {
                private struct Secret
                {
                    public long A;
                }

                [SerializeOrder(0)] private Secret _secret;
            }

            [Packet]
            public sealed partial class KeeperPacket : PacketBase<KeeperPacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 6042;

                [SerializeOrder(0)] public Keeper Value { get; set; }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new PacketSchemaGenerator(), source);

        GeneratorDriverHarness.AssertNoCompileErrors(result);
    }

    [Fact]
    public void Generate_StructInGenericPacket_Compiles()
    {
        const string source = """
            using System.Collections.Generic;
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Serialization;
            using Nalix.Codec.DataFrames;

            namespace GenHarness.Schema;

            public struct Holed
            {
                public byte A;
                public long B;
            }

            [Packet]
            public sealed partial class GenericStructPacket<T> : PacketBase<GenericStructPacket<T>>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 6043;

                [SerializeOrder(0)] public Holed One { get; set; }
                [SerializeOrder(1)] public List<Holed>? Many { get; set; }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new PacketSchemaGenerator(), source);

        GeneratorDriverHarness.AssertNoCompileErrors(result);
        (string _, string text) = result.GeneratedSources.Single(static s => s.HintName.Contains("GenericStructPacket"));
        Assert.Contains("Unsafe.SizeOf<global::GenHarness.Schema.Holed>()", text, System.StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_CollectionsOfRawStructs_MultipliesWithoutLoop()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Serialization;
            using Nalix.Codec.DataFrames;

            namespace GenHarness.Schema;

            public struct Holed
            {
                public byte A;
                public long B;
            }

            [GenerateFormatter]
            public struct Framed
            {
                public byte A;
                public long B;
            }

            [Packet]
            public sealed partial class StructListPacket : PacketBase<StructListPacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 6044;

                [SerializeOrder(0)] public List<Holed>? Many { get; set; }
                [SerializeOrder(1)] public Memory<Framed> Images { get; set; }
                [SerializeOrder(2)] public Memory<(byte, long)> Pairs { get; set; }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new PacketSchemaGenerator(), source);

        GeneratorDriverHarness.AssertNoCompileErrors(result);
        (string _, string text) = result.GeneratedSources.Single(static s => s.HintName.Contains("StructListPacket"));
        Assert.Contains(
            "this.Many.Count * global::System.Runtime.CompilerServices.Unsafe.SizeOf<global::GenHarness.Schema.Holed>()",
            text,
            System.StringComparison.Ordinal);
        Assert.Contains(
            "this.Images.Length * global::System.Runtime.CompilerServices.Unsafe.SizeOf<global::GenHarness.Schema.Framed>()",
            text,
            System.StringComparison.Ordinal);
        Assert.Contains(
            "this.Pairs.Length * global::System.Runtime.CompilerServices.Unsafe.SizeOf<(byte, long)>()",
            text,
            System.StringComparison.Ordinal);
        Assert.DoesNotContain("for (", text, System.StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_ChangeInUnrelatedFile_DoesNotRunTheOutputStepAgain()
    {
        const string source = """
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Serialization;
            using Nalix.Codec.DataFrames;

            namespace GenHarness.Schema;

            public struct Holed
            {
                public byte A;
                public long B;
            }

            [Packet]
            public sealed partial class CachedPacket : PacketBase<CachedPacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 6045;

                [SerializeOrder(0)] public Holed Value { get; set; }
            }
            """;

        IncrementalStepRunReason[] reasons = GeneratorDriverHarness.RunOutputReasonsAfterAddingFile(
            new PacketSchemaGenerator(), source, "namespace GenHarness.Other; public sealed class Unrelated { }");

        Assert.NotEmpty(reasons);
        Assert.All(reasons, static r => Assert.Equal(IncrementalStepRunReason.Cached, r));
    }
}
