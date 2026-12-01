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
    public void Generate_ClassWithoutStaticCreate_ReportsNalix059()
    {
        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new SerializeFormatterGenerator(), ClassMissingCreateSource);

        string[] ids = [.. result.GeneratorDiagnostics.Select(static d => d.Id)];
        Assert.Contains("NALIX059", ids);
        Assert.Empty(result.GeneratedSources);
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
}
