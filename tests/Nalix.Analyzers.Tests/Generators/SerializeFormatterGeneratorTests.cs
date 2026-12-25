// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Linq;
using Nalix.Analyzers.Generators;
using Nalix.Analyzers.Tests.TestSupport;
using Xunit;

namespace Nalix.Analyzers.Tests.Generators;

/// <summary>
/// Layer 1 (generator-output) tests for <see cref="SerializeFormatterGenerator"/>.
/// </summary>
public sealed class SerializeFormatterGeneratorTests
{
    private const string StructSource = """
        using Nalix.Abstractions.Serialization;

        namespace GenHarness.Formatter;

        [GenerateFormatter]
        public struct SchemaStruct
        {
            [SerializeOrder(0)]
            public int Id;

            [SerializeOrder(1)]
            public byte Flag;
        }
        """;

    private const string ClassMissingCreateSource = """
        using Nalix.Abstractions.Serialization;

        namespace GenHarness.Formatter;

        [GenerateFormatter]
        public sealed class NoCreateClass
        {
            [SerializeOrder(0)]
            public int Id { get; set; }
        }
        """;

    [Fact]
    public void Generate_SerializableStruct_EmitsFormatter()
    {
        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new SerializeFormatterGenerator(), StructSource);

        Assert.Empty(result.GeneratorDiagnostics);

        (string HintName, string Text) formatterSource = result.GeneratedSources
            .Single(static s => s.HintName.Contains("SchemaStructFormatter"));
        Assert.Contains("IFormatter<", formatterSource.Text);

        GeneratorDriverHarness.AssertNoCompileErrors(result);
    }

    [Fact]
    public void Generate_SameSourceTwice_EmitsIdenticalOutput() =>
        GeneratorDriverHarness.AssertDeterministic(new SerializeFormatterGenerator(), StructSource);

    [Fact]
    public void Generate_PartialStructWithAttributesOnTwoParts_EmitsOneFormatter()
    {
        const string source = """
            using Nalix.Abstractions.Serialization;

            namespace GenHarness.Formatter;

            [GenerateFormatter]
            public partial struct SplitStruct
            {
                [SerializeOrder(0)]
                public int Id;
            }

            [System.Diagnostics.DebuggerDisplay("SplitStruct {Id}")]
            public partial struct SplitStruct
            {
                [SerializeOrder(1)]
                public byte Flag;
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new SerializeFormatterGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        _ = Assert.Single(result.GeneratedSources, static s => s.HintName.Contains("SplitStructFormatter"));
        GeneratorDriverHarness.AssertNoCompileErrors(result);
    }

    [Fact]
    public void Generate_ClassWithoutStaticCreate_ReportsNalix059()
    {
        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new SerializeFormatterGenerator(), ClassMissingCreateSource);

        string[] ids = [.. result.GeneratorDiagnostics.Select(static d => d.Id)];
        Assert.Contains("NALIX059", ids);
        Assert.Empty(result.GeneratedSources);
    }

    [Fact]
    public void Generate_ClassWithCreateAndComputedProperty_DeserializesIntoCreatedInstance()
    {
        const string source = """
            using Nalix.Abstractions.Serialization;

            namespace GenHarness.Formatter;

            [GenerateFormatter]
            public sealed class ComputedDto
            {
                [SerializeOrder(0)]
                public int A { get; set; }

                public int Computed => A * 2;

                public static ComputedDto Create() => new();
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new SerializeFormatterGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        string deserialize = DeserializeBody(result, "ComputedDtoFormatter");
        Assert.Contains("ComputedDto.Create()", deserialize);
        Assert.DoesNotContain("instance = default", deserialize);
        Assert.Contains("_ = reader.", deserialize);
    }

    [Fact]
    public void Generate_StructWithComputedProperty_ConsumesItsBytesOnDeserialize()
    {
        const string source = """
            using Nalix.Abstractions.Serialization;

            namespace GenHarness.Formatter;

            [GenerateFormatter]
            public struct ComputedStruct
            {
                [SerializeOrder(0)]
                public int A;

                public readonly int B => 7;
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new SerializeFormatterGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        string deserialize = DeserializeBody(result, "ComputedStructFormatter");
        Assert.Contains("_ = reader.", deserialize);
    }

    [Fact]
    public void Generate_DecimalAndDateTimeMembers_CompilesWithoutErrors()
    {
        const string source = """
            using System;
            using Nalix.Abstractions.Serialization;

            namespace GenHarness.Formatter;

            [GenerateFormatter]
            public sealed partial class DecimalDateDto
            {
                [SerializeOrder(0)]
                public decimal Price { get; set; }

                [SerializeOrder(1)]
                public DateTime CreatedAt { get; set; }

                public static DecimalDateDto Create() => new();
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new SerializeFormatterGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);
    }

    [Fact]
    public void Generate_ModernCSharp14RecordsInitRequiredAndExtendedPrimitives_CompilesWithoutErrors()
    {
        const string source = """
            using System;
            using Nalix.Abstractions.Serialization;

            namespace GenHarness.Formatter;

            [GenerateFormatter]
            public sealed partial record class UserRecord(
                [property: SerializeOrder(0)] int Id,
                [property: SerializeOrder(1)] string Name)
            {
                [SerializeOrder(2)]
                public required int Role { get; init; }
            }

            [GenerateFormatter]
            public partial record struct PointRecord(
                [property: SerializeOrder(0)] float X,
                [property: SerializeOrder(1)] float Y);

            [GenerateFormatter]
            public sealed partial class ExtendedPrimitivesDto
            {
                [SerializeOrder(0)]
                public required string Title { get; init; }

                [SerializeOrder(1)]
                public Half Score { get; set; }

                [SerializeOrder(2)]
                public Int128 SignedHuge { get; set; }

                [SerializeOrder(3)]
                public UInt128 UnsignedHuge { get; set; }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new SerializeFormatterGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        string combined = string.Join("\n", result.GeneratedSources.Select(s => s.Text));
        Assert.Contains("EnterReadDepth", combined, global::System.StringComparison.Ordinal);
        Assert.Contains("ExitReadDepth", combined, global::System.StringComparison.Ordinal);
        Assert.Contains("System.Half", combined, global::System.StringComparison.Ordinal);
        Assert.Contains("System.Int128", combined, global::System.StringComparison.Ordinal);
        Assert.Contains("System.UInt128", combined, global::System.StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_GenericDtoNestedEnumAndReadOnlyCollections_CachesFormattersAndCompiles()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Collections.Immutable;
            using Nalix.Abstractions.Serialization;

            namespace GenHarness.Formatter;

            public enum ItemKind : byte
            {
                None = 0,
                Alpha = 1
            }

            [GenerateFormatter]
            public sealed partial class Box<T>
            {
                [SerializeOrder(0)]
                public T Value { get; set; } = default!;

                public static Box<T> Create() => new();
            }

            [GenerateFormatter]
            public sealed partial class ComplexCatalogDto
            {
                [SerializeOrder(0)]
                public Box<int> IntBox { get; set; } = new();

                [SerializeOrder(1)]
                public List<List<ItemKind>> Matrix { get; set; } = [];

                [SerializeOrder(2)]
                public Dictionary<string, List<ItemKind>> ByName { get; set; } = [];

                [SerializeOrder(3)]
                public List<ItemKind?> NullableEnums { get; set; } = [];

                [SerializeOrder(4)]
                public IReadOnlyList<int> ReadonlyIds { get; set; } = [];

                [SerializeOrder(5)]
                public ImmutableArray<ItemKind> ImmutableKinds { get; set; }

                public static ComplexCatalogDto Create() => new();
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new SerializeFormatterGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        string combined = string.Join("\n", result.GeneratedSources.Select(s => s.Text));
        Assert.Contains("static ", combined, global::System.StringComparison.Ordinal);
        Assert.Contains("s_fmt", combined, global::System.StringComparison.Ordinal);
        Assert.Contains("RegisterExtraCollections", combined, global::System.StringComparison.Ordinal);
        Assert.Contains("RegisterDictionary", combined, global::System.StringComparison.Ordinal);
        Assert.Contains("Box<", combined, global::System.StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_MembersNamedWithKeywords_EscapesMemberAccessAndCompiles()
    {
        const string source = """
            using Nalix.Abstractions.Serialization;

            namespace GenHarness.Formatter;

            public enum Level : byte
            {
                Low = 0,
                High = 1
            }

            [GenerateFormatter]
            public sealed class KeywordDto
            {
                [SerializeOrder(0)]
                public int @class { get; set; }

                [SerializeOrder(1)]
                public string @string { get; set; } = string.Empty;

                [SerializeOrder(2)]
                public Level @event { get; set; }

                public static KeywordDto Create() => new();
            }

            [GenerateFormatter]
            public sealed class KeywordInitDto
            {
                [SerializeOrder(0)]
                public required int @base { get; init; }
            }

            [GenerateFormatter]
            public readonly record struct KeywordRecord(
                [property: SerializeOrder(0)] int @fixed,
                [property: SerializeOrder(1)] long @checked);
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new SerializeFormatterGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);
    }

    [Fact]
    public void Generate_TypeInNamespaceNamedWithKeywords_EmitsFormatterAndCompiles()
    {
        const string source = """
            using Nalix.Abstractions.Serialization;

            namespace GenHarness.@event.@class;

            [GenerateFormatter]
            public struct KeywordNamespaceStruct
            {
                [SerializeOrder(0)]
                public int Id;

                [SerializeOrder(1)]
                public string Name;
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new SerializeFormatterGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);
        Assert.Contains(result.GeneratedSources, static s => s.HintName == "GenHarness_event_class_KeywordNamespaceStructFormatter.g.cs");
        Assert.Contains(
            "RegisterGenerated(new global::GeneratorHarnessAssembly.AutoGenerated.Formatter.GenHarness_event_class_KeywordNamespaceStructFormatter());",
            result.GeneratedSources.Single(static s => s.HintName == "SerializeFormatterGenerated.cs").Text,
            global::System.StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_OverriddenBaseProperty_SerializesItOnceAtTheBaseOrder()
    {
        const string source = """
            using Nalix.Abstractions.Serialization;

            namespace GenHarness.Formatter;

            public abstract class OverrideBase
            {
                [SerializeOrder(0)]
                public abstract int Id { get; init; }
            }

            public abstract class OverrideMiddle : OverrideBase
            {
                public override int Id { get; init; }
            }

            [GenerateFormatter]
            public sealed class OverrideDto : OverrideMiddle
            {
                [SerializeOrder(1)]
                public string Name { get; init; } = string.Empty;

                public override int Id { get; init; }

                [SerializeOrder(2)]
                private byte _level;

                public byte Level { get => _level; init => _level = value; }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new SerializeFormatterGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        string text = result.GeneratedSources.Single(static s => s.HintName.Contains("OverrideDtoFormatter")).Text;
        string[] writes = [.. text.Split('\n').Where(static l => l.Contains("ref writer, value.") || l.Contains("writer.Write")).Select(static l => l.Trim())];
        Assert.Equal(3, writes.Length);
        Assert.Contains("value.Id", writes[0]);
        Assert.Contains("value.Name", writes[1]);
        Assert.Contains("value.Level", writes[2]);

        string deserialize = DeserializeBody(result, "OverrideDtoFormatter");
        _ = Assert.Single(deserialize.Split('\n'), static l => l.Trim().StartsWith("Id = ", global::System.StringComparison.Ordinal));
    }

    [Fact]
    public void Generate_FillNonFillableAndInitOnlyAndReadOnlyStructAndNestedStructAndDuplicateNames_Succeeds()
    {
        const string source = """
            #nullable enable
            using System;
            using System.Collections.Generic;
            using Nalix.Abstractions.Serialization;
            using Nalix.Codec.Serialization;
            using Nalix.Environment.Memory;

            namespace GenHarness.Formatter.NsA
            {
                [GenerateFormatter]
                public sealed partial class SharedDto
                {
                    [SerializeOrder(0)]
                    public int Id { get; set; }
                    public static SharedDto Create() => new();
                }

                [GenerateFormatter]
                public readonly record struct PointDto(
                    [property: SerializeOrder(0)] int X,
                    [property: SerializeOrder(1)] int Y);

                [GenerateFormatter]
                public struct ReorderedUnmanaged
                {
                    [SerializeOrder(1)]
                    public byte Tail;
                    [SerializeOrder(0)]
                    public int Head;
                }

                [GenerateFormatter]
                public sealed partial class ContainerDto
                {
                    [SerializeOrder(0)]
                    public IReadOnlyList<int> Items { get; set; } = Array.Empty<int>();

                    [SerializeOrder(1)]
                    public ReorderedUnmanaged Embedded { get; set; }

                    public static ContainerDto Create() => new();
                }
            }

            namespace GenHarness.Formatter.NsB
            {
                [GenerateFormatter]
                public sealed partial class SharedDto
                {
                    [SerializeOrder(0)]
                    public string Name { get; set; } = string.Empty;
                    public static SharedDto Create() => new();
                }

                [GenerateFormatter]
                public sealed partial class InitWithMutableDto
                {
                    [SerializeOrder(0)]
                    public int FixedId { get; init; }

                    [SerializeOrder(1)]
                    public int MutableVal { get; set; }
                }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new SerializeFormatterGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        string combined = string.Join("\n", result.GeneratedSources.Select(static s => s.Text));
        // Must not unconditionally cast non-fillable IReadOnlyList<int> formatter in Fill().
        Assert.DoesNotContain("((IFillableFormatter<global::System.Collections.Generic.IReadOnlyList<int>>)", combined);
        // readonly record struct must deserialize X and Y via positional ctor, not leave default (0,0).
        Assert.Contains("new global::GenHarness.Formatter.NsA.PointDto(", combined);
        // Nested [GenerateFormatter] unmanaged struct with custom [SerializeOrder] must route through FormatterProvider, not ReadUnmanaged/WriteUnmanaged.
        Assert.DoesNotContain("WriteUnmanaged(value.Embedded)", combined);
        Assert.DoesNotContain("ReadUnmanaged<global::GenHarness.Formatter.NsA.ReorderedUnmanaged>()", combined);
        // InitWithMutableDto must NOT expose Fill() that skips FixedId bytes on the wire.
        (string _, string initText) = result.GeneratedSources.Single(static s => s.HintName.Contains("InitWithMutableDto"));
        Assert.DoesNotContain("public void Fill(", initText);
    }

    [Fact]
    public void Generate_StructNestedInGenericClass_DeclaresContainerTypeParametersAndCompiles()
    {
        const string source = """
            using Nalix.Abstractions.Serialization;

            namespace GenHarness.Formatter;

            public static class Envelope<TKey> where TKey : unmanaged
            {
                [GenerateFormatter]
                public struct Entry
                {
                    [SerializeOrder(0)]
                    public TKey Key;

                    [SerializeOrder(1)]
                    public int Count;
                }
            }

            [GenerateFormatter]
            public struct EnvelopeHolder<TKey> where TKey : unmanaged
            {
                [SerializeOrder(0)]
                public Envelope<TKey>.Entry Open;
            }

            [GenerateFormatter]
            public struct ClosedEnvelopeHolder
            {
                [SerializeOrder(0)]
                public Envelope<long>.Entry Closed;
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new SerializeFormatterGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        (string _, string entryText) = result.GeneratedSources.Single(static s => s.HintName.Contains("Envelope_1_EntryFormatter"));
        Assert.Contains("class GenHarness_Formatter_Envelope_1_EntryFormatter<TKey> : ", entryText);
        Assert.Contains("where TKey : unmanaged", entryText);

        (string _, string bootstrap) = result.GeneratedSources.Single(static s => s.HintName == "SerializeFormatterGenerated.cs");
        Assert.Contains("GenHarness_Formatter_Envelope_1_EntryFormatter<long>()", bootstrap);
        Assert.DoesNotContain("EntryFormatter<TKey>()", bootstrap);
    }

    [Fact]
    public void Generate_ClassWithIndexer_SkipsIndexerAndCompiles()
    {
        const string source = """
            using Nalix.Abstractions.Serialization;

            namespace GenHarness.Formatter;

            [GenerateFormatter]
            public sealed class IndexedDto
            {
                [SerializeOrder(0)]
                public int[] Items { get; set; } = [];

                public int this[int index] => Items[index];

                public static IndexedDto Create() => new();
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new SerializeFormatterGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        string text = result.GeneratedSources.Single(static s => s.HintName.Contains("IndexedDtoFormatter")).Text;
        Assert.DoesNotContain("this[", text, global::System.StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("private ImmutableDto() { } public static ImmutableDto Create() => new();")]
    public void Generate_ClassWithInitOnlyMembersAndNoParameterlessConstructor_DeserializesThroughMemberConstructor(string extraMembers)
    {
        string source = $$"""
            using Nalix.Abstractions.Serialization;

            namespace GenHarness.Formatter;

            [GenerateFormatter]
            public sealed class ImmutableDto
            {
                public ImmutableDto(int id, string name)
                {
                    this.Id = id;
                    this.Name = name;
                }

                {{extraMembers}}

                [SerializeOrder(0)]
                public int Id { get; init; }

                [SerializeOrder(1)]
                public string Name { get; init; }

                [SerializeOrder(2)]
                public long Stamp { get; init; }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new SerializeFormatterGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        string text = result.GeneratedSources.Single(static s => s.HintName.Contains("ImmutableDtoFormatter")).Text;
        Assert.Contains("new global::GenHarness.Formatter.ImmutableDto(_m0_Id, _m1_Name)", text, global::System.StringComparison.Ordinal);
        Assert.Contains("Stamp = _m2_Stamp,", text, global::System.StringComparison.Ordinal);
    }

    [Fact]
    public void Generate_WhenClassHasCreateAndReadOnlyProperty_EmitsWarningFreeFormatter()
    {
        const string source = """
            using Nalix.Abstractions.Serialization;

            namespace GenHarness.Formatter;

            [GenerateFormatter]
            public sealed class ComputedMemberDto
            {
                public static ComputedMemberDto Create() => new();

                [SerializeOrder(0)]
                public int A { get; set; }

                public int Computed => this.A * 2;
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new SerializeFormatterGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);
        Assert.Empty(result.OutputCompilation.GetDiagnostics().Where(static d => d.Id == "CS8603"));
    }

    [Fact]
    public void Generate_ConstructorAndInitializerDeserialize_ReturnsOnFailedReaderBeforeConstructing()
    {
        const string source = """
            using Nalix.Abstractions.Serialization;

            namespace GenHarness.Formatter;

            [GenerateFormatter]
            public sealed partial record class RangeRecord(
                [property: SerializeOrder(0)] int Start,
                [property: SerializeOrder(1)] int End);

            [GenerateFormatter]
            public readonly partial struct RangeStruct
            {
                public RangeStruct(int start, string end)
                {
                    this.Start = start;
                    this.End = end;
                }

                [SerializeOrder(0)]
                public int Start { get; }

                [SerializeOrder(1)]
                public string End { get; }
            }

            [GenerateFormatter]
            public sealed class InitDto
            {
                [SerializeOrder(0)]
                public required string Name { get; init; }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new SerializeFormatterGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        AssertGuardBeforeConstruction(DeserializeBody(result, "RangeRecordFormatter"), "if (reader.IsFailed) return null!;", "new global::GenHarness.Formatter.RangeRecord(");
        AssertGuardBeforeConstruction(DeserializeBody(result, "RangeStructFormatter"), "if (reader.IsFailed) return default;", "new global::GenHarness.Formatter.RangeStruct(");
        AssertGuardBeforeConstruction(DeserializeBody(result, "InitDtoFormatter"), "if (reader.IsFailed) return null!;", "new global::GenHarness.Formatter.InitDto");

        static void AssertGuardBeforeConstruction(string body, string guard, string construction)
        {
            int read = body.IndexOf("_m0_", global::System.StringComparison.Ordinal);
            int construct = body.IndexOf(construction, global::System.StringComparison.Ordinal);
            int lastGuard = body.LastIndexOf(guard, construct, global::System.StringComparison.Ordinal);

            Assert.True(read >= 0 && construct > read, body);
            Assert.True(lastGuard > read, body);
        }
    }

    private static string DeserializeBody(GeneratorDriverHarness.Result result, string formatterName)
    {
        string text = result.GeneratedSources.Single(s => s.HintName.Contains(formatterName)).Text;
        int start = text.IndexOf(" Deserialize(ref DataReader reader)", global::System.StringComparison.Ordinal);
        int end = text.IndexOf("    public ", start + 1, global::System.StringComparison.Ordinal);
        return end < 0 ? text[start..] : text[start..end];
    }

    [Fact]
    public void Generate_NestedTypeAndUnderscoreNamedType_GetDistinctFormatters()
    {
        const string source = """
            using Nalix.Abstractions.Serialization;

            namespace GenHarness.Names;

            public partial class Outer
            {
                [GenerateFormatter]
                public partial struct Inner
                {
                    [SerializeOrder(0)]
                    public int A;
                }
            }

            [GenerateFormatter]
            public partial struct Outer_Inner
            {
                [SerializeOrder(0)]
                public int B;
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new SerializeFormatterGenerator(), source);

        // Both used to map to GenHarness_Names_Outer_InnerFormatter: AddSource threw and nothing was generated.
        Assert.DoesNotContain(result.GeneratorDiagnostics, static d => d.Id == "CS8785");
        GeneratorDriverHarness.AssertNoCompileErrors(result);
        string bootstrap = result.GeneratedSources.Single(static s => s.HintName == "SerializeFormatterGenerated.cs").Text;
        Assert.Contains("RegisterGenerated(new global::GeneratorHarnessAssembly.AutoGenerated.Formatter.GenHarness_Names_Outer_InnerFormatter());", bootstrap);
        Assert.Contains("RegisterGenerated(new global::GeneratorHarnessAssembly.AutoGenerated.Formatter.GenHarness_Names_Outer__InnerFormatter());", bootstrap);
    }

    [Fact]
    public void Generate_TypeWithPrivateOrderedMember_EmitsNoFormatterSoTheOutputCompiles()
    {
        const string source = """
            using Nalix.Abstractions.Serialization;

            namespace GenHarness.PrivateMembers;

            [GenerateFormatter]
            public partial struct WithPrivateField
            {
                [SerializeOrder(0)]
                private int _a;

                [SerializeOrder(1)]
                public int B;

                public void Set(int a) => _a = a;
            }

            [GenerateFormatter]
            public partial struct AllPublic
            {
                [SerializeOrder(0)]
                public int C;
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new SerializeFormatterGenerator(), source);

        // The formatter is a separate class and cannot read _a (CS0122); the type keeps the runtime formatter instead.
        GeneratorDriverHarness.AssertNoCompileErrors(result);
        Assert.DoesNotContain(result.GeneratedSources, static s => s.HintName.Contains("WithPrivateFieldFormatter", System.StringComparison.Ordinal));
        Assert.Contains(result.GeneratedSources, static s => s.HintName.Contains("AllPublicFormatter", System.StringComparison.Ordinal));
    }

    [Fact]
    public void Generate_DateTimeOffsetMember_IsNotWrittenAsItsMemoryImage()
    {
        const string source = """
            using System;
            using Nalix.Abstractions.Serialization;

            namespace GenHarness.Temporal;

            public struct Mine
            {
                public long A;
            }

            [GenerateFormatter]
            public partial struct Stamped
            {
                [SerializeOrder(0)] public DateTimeOffset At;
                [SerializeOrder(1)] public Mine Raw;
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new SerializeFormatterGenerator(), source);

        // DateTimeOffset has a wire form of its own (UTC ticks and offset minutes), unlike any other struct here.
        GeneratorDriverHarness.AssertNoCompileErrors(result);
        string text = result.GeneratedSources.Single(static s => s.HintName.Contains("StampedFormatter", System.StringComparison.Ordinal)).Text;
        Assert.Contains("writer.WriteUnmanaged(value.Raw);", text, System.StringComparison.Ordinal);
        Assert.DoesNotContain("writer.WriteUnmanaged(value.At);", text, System.StringComparison.Ordinal);
        Assert.DoesNotContain("ReadUnmanaged<global::System.DateTimeOffset>", text, System.StringComparison.Ordinal);
    }
}
