// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Immutable;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Nalix.Abstractions.Primitives;
using Nalix.Codec.Extensions;
using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Generators;
using Nalix.Environment.Memory;

namespace Nalix.Database.Analyzers.Tests.Generators;

public sealed class DatabaseSchemaGeneratorTests
{
    [Fact]
    public void Execute_WithValidPartialStructTable_ProducesNoDiagnostics()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table("players")]
            public partial struct Player
            {
                [Key]
                public ulong Id;
            }
            """;

        GeneratorDriverRunResult result = RunGenerator(Source);

        Assert.Empty(result.Diagnostics);
        SyntaxTree generated = Assert.Single(result.GeneratedTrees);
        string text = generated.ToString();
        Assert.Contains("CreateIndexes()", text, StringComparison.Ordinal);
        Assert.Contains("GetSerializedSize(", text, StringComparison.Ordinal);
        Assert.Contains("PrimaryKeyCodec", text, StringComparison.Ordinal);
        Assert.Contains("Write(ref global::Nalix.Environment.Memory.DataWriter writer", text, StringComparison.Ordinal);
        Assert.Contains("Read(ref global::Nalix.Environment.Memory.DataReader reader)", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Execute_WithOrderedCompositeAndReadOnlyMemory_GeneratesHandlesAndOrderedIndex()
    {
        const string Source = """
            using System;
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table("scores")]
            [Index(nameof(ZoneId), nameof(Score), IsOrdered = true)]
            public partial struct PlayerScore
            {
                [Key]
                public ulong Id;
                public uint ZoneId;

                [Index(IsOrdered = true)]
                public int Score;

                public ReadOnlyMemory<byte> Payload;
            }
            """;

        GeneratorDriverRunResult result = RunGenerator(Source);

        Assert.Empty(result.Diagnostics);
        SyntaxTree generated = Assert.Single(result.GeneratedTrees);
        string text = generated.ToString();
        Assert.Contains("OrderedTableIndex<PlayerScore, int>", text, StringComparison.Ordinal);
        Assert.Contains("OrderedTableIndex<PlayerScore, (uint, int)>", text, StringComparison.Ordinal);
        Assert.Contains("IndexByScore", text, StringComparison.Ordinal);
        Assert.Contains("IndexByZoneIdAndScore", text, StringComparison.Ordinal);
        Assert.Contains("global::System.ReadOnlyMemory<byte>", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Execute_WithForeignKeyAndColumnDefault_GeneratesReadCompatibleAndFkMetadata()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table("guilds")]
            public partial struct Guild
            {
                [Key]
                public uint Id;
            }

            [Table("members")]
            public partial struct Member
            {
                [Key]
                public ulong Id;

                [Index]
                [ForeignKey(typeof(Guild), OnDelete = ReferentialAction.Cascade)]
                public uint GuildId;

                [ColumnDefault(7)]
                public int Level;
            }
            """;

        GeneratorDriverRunResult result = RunGenerator(Source);

        Assert.Empty(result.Diagnostics);
        Assert.Equal(2, result.GeneratedTrees.Length);
        string memberText = result.GeneratedTrees[1].ToString();
        Assert.Contains("CreateForeignKeys()", memberText, StringComparison.Ordinal);
        Assert.Contains("ReadCompatible(", memberText, StringComparison.Ordinal);
        Assert.Contains("row.Level = 7;", memberText, StringComparison.Ordinal);
    }

    [Fact]
    public void Execute_WithBytes32AndBlobId_GeneratesCodecAndCollectsOnlyBlobIds()
    {
        const string Source = """
            using Nalix.Abstractions.Primitives;
            using Nalix.Database.Abstractions.Attributes;
            using Nalix.Database.Abstractions.Primitives;

            namespace Sample;

            [Table("assets")]
            public partial struct AssetRow
            {
                [Key]
                public ulong Id;

                [Index(IsUnique = true)]
                public Bytes32 Digest;

                public Bytes32? OptionalDigest;

                public BlobId FileId;

                public BlobId? ThumbId;
            }
            """;

        GeneratorDriverRunResult result = RunGenerator(Source);

        Assert.Empty(result.Diagnostics);
        SyntaxTree generated = Assert.Single(result.GeneratedTrees);
        string text = generated.ToString();
        Assert.Contains("ColumnDataType.Bytes32", text, StringComparison.Ordinal);
        Assert.Contains("ReadBytes32Compatible", text, StringComparison.Ordinal);
        Assert.Contains("ReadNullableBytes32Compatible", text, StringComparison.Ordinal);
        Assert.Contains("liveBlobs.Add(row.FileId)", text, StringComparison.Ordinal);
        Assert.Contains("liveBlobs.Add(row.ThumbId.Value)", text, StringComparison.Ordinal);
        Assert.DoesNotContain("liveBlobs.Add(row.Digest)", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Execute_WithAllSupportedColumnTypesAndContext_EmitsSchemaAndContextWithoutDiagnostics()
    {
        const string Source = """
            using System;
            using Nalix.Abstractions.Primitives;
            using Nalix.Database.Abstractions.Attributes;
            using Nalix.Database.Abstractions.Primitives;

            namespace Nalix.Database
            {
                public abstract class DatabaseContext
                {
                    protected DatabaseContext(object ds, object? p = null, bool owns = false) { }
                    protected DatabaseTable<TKey, TRow> Set<TKey, TRow>() => default;
                }
                public readonly struct DatabaseTable<TKey, TRow> { }
            }

            namespace Sample
            {
                [Table("full_rows")]
                public partial struct FullRow
                {
                    [Key]
                    public ulong Id;
                    public bool? Flag;
                    public byte? U8;
                    public sbyte? I8;
                    public short? I16;
                    public ushort? U16;
                    public int? I32;
                    public uint? U32;
                    public long? I64;
                    public ulong? U64;
                    public float? F32;
                    public double? F64;
                    public decimal? Dec;
                    public Guid? Token;
                    public string Name;
                    public byte[] Raw;
                    public ReadOnlyMemory<byte> Slice;
                    public BlobId? Blob;
                    public Bytes32? Hash;
                }

                [DatabaseContext]
                public sealed partial class FullDbContext : Nalix.Database.DatabaseContext
                {
                    public Nalix.Database.DatabaseTable<ulong, FullRow> Rows { get; }
                }
            }
            """;

        SyntaxTree syntaxTree = CSharpSyntaxTree.ParseText(Source);
        MetadataReference[] references =
        [
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(Assembly.Load("System.Runtime").Location),
            MetadataReference.CreateFromFile(typeof(Bytes32).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(TableAttribute).Assembly.Location)
        ];

        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName: "FullGeneratorCompileCheck",
            syntaxTrees: [syntaxTree],
            references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            new DatabaseSchemaGenerator(),
            new DatabaseContextGenerator());
        GeneratorDriverRunResult result = driver.RunGenerators(compilation).GetRunResult();

        Assert.Empty(result.Diagnostics);
        Assert.Equal(2, result.GeneratedTrees.Length);
        Assert.Contains(result.GeneratedTrees, static t => t.FilePath.Contains(".FullRow.", StringComparison.Ordinal) && t.FilePath.EndsWith(".TableRow.g.cs", StringComparison.Ordinal));
        Assert.Contains(result.GeneratedTrees, static t => t.FilePath.Contains(".FullDbContext.", StringComparison.Ordinal) && t.FilePath.EndsWith(".DatabaseContext.g.cs", StringComparison.Ordinal));
    }

    private static GeneratorDriverRunResult RunGenerator(string source)
    {
        SyntaxTree syntaxTree = CSharpSyntaxTree.ParseText(source);
        MetadataReference[] references =
        [
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(Assembly.Load("System.Runtime").Location),
            MetadataReference.CreateFromFile(typeof(Bytes32).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(TableAttribute).Assembly.Location)
        ];

        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName: "SchemaGeneratorTestAssembly",
            syntaxTrees: [syntaxTree],
            references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        DatabaseSchemaGenerator generator = new();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(generator);
        return driver.RunGenerators(compilation).GetRunResult();
    }

    [Fact]
    public void Execute_WithKeywordIdentifiers_CompilesWithoutErrors()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace @event.@lock;

            [Table("events")]
            public partial struct @event
            {
                [Key]
                public ulong Id;

                [Index]
                public int @lock;

                public string @class;
            }
            """;

        CSharpCompilation compilation = CreateCompilation(Source);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new DatabaseSchemaGenerator());
        _ = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out Compilation outputCompilation,
            out ImmutableArray<Diagnostic> generatorDiagnostics);

        Assert.Empty(generatorDiagnostics);
        Assert.DoesNotContain(
            outputCompilation.GetDiagnostics(),
            static d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void Execute_WithControlCharactersInTableAndIndexNames_CompilesAndKeepsNames()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table("line\nbreak\t\"q\"\\")]
            public partial struct Parent
            {
                [Key]
                public uint Id;
            }

            [Table("child\r\ntable")]
            public partial struct Child
            {
                [Key]
                public ulong Id;

                [Index(Name = "ix\r\nparent\0")]
                [ForeignKey(typeof(Parent))]
                public uint ParentId;
            }
            """;

        CSharpCompilation compilation = CreateCompilation(Source);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new DatabaseSchemaGenerator());
        _ = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out Compilation outputCompilation,
            out ImmutableArray<Diagnostic> generatorDiagnostics);

        Assert.Empty(generatorDiagnostics);
        Assert.DoesNotContain(
            outputCompilation.GetDiagnostics(),
            static d => d.Severity == DiagnosticSeverity.Error);

        Assert.Contains(
            outputCompilation.SyntaxTrees,
            static t => t.ToString().Contains("\"line\\nbreak\\t\\\"q\\\"\\\\\"", StringComparison.Ordinal));
        Assert.Contains(
            outputCompilation.SyntaxTrees,
            static t => t.ToString().Contains("\"ix\\r\\nparent\\0\"", StringComparison.Ordinal));
    }

    [Fact]
    public void Execute_WithMultilineAndNanDefaults_CompilesWithoutErrors()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table("defaults")]
            public partial struct DefaultRow
            {
                [Key]
                public ulong Id;

                [ColumnDefault("a\nb")]
                public string Notes;

                [ColumnDefault(double.NaN)]
                public double Ratio;
            }
            """;

        CSharpCompilation compilation = CreateCompilation(Source);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new DatabaseSchemaGenerator());
        _ = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out Compilation outputCompilation,
            out ImmutableArray<Diagnostic> generatorDiagnostics);

        Assert.Empty(generatorDiagnostics);
        Assert.DoesNotContain(
            outputCompilation.GetDiagnostics(),
            static d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void Execute_WithCompositeByteArrayUniqueIndex_EmitsComparerAndCompiles()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table("composite_blobs")]
            [Index(nameof(GroupId), nameof(Payload), IsUnique = true)]
            public partial struct CompositeBlobRow
            {
                [Key]
                public ulong Id;

                public uint GroupId;

                public byte[] Payload;
            }
            """;

        CSharpCompilation compilation = CreateCompilation(Source);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new DatabaseSchemaGenerator());
        GeneratorDriver runDriver = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out Compilation outputCompilation,
            out ImmutableArray<Diagnostic> generatorDiagnostics);

        Assert.Empty(generatorDiagnostics);
        SyntaxTree generated = Assert.Single(runDriver.GetRunResult().GeneratedTrees);
        Assert.Contains("IndexComparer_", generated.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(
            outputCompilation.GetDiagnostics(),
            static d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void Execute_WhenIncompleteTableEditedTwice_DoesNotThrowCs8785()
    {
        const string SourceV1 = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            public partial struct IncompleteTable
            {
                public int First;
            }
            """;

        const string SourceV2 = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            public partial struct IncompleteTable
            {
                public int First;
                public int Second;
            }
            """;

        SyntaxTree tree1 = CSharpSyntaxTree.ParseText(SourceV1);
        SyntaxTree tree2 = CSharpSyntaxTree.ParseText(SourceV2);
        CSharpCompilation comp1 = CreateCompilation([tree1]);
        CSharpCompilation comp2 = comp1.ReplaceSyntaxTree(tree1, tree2);

        GeneratorDriverOptions options = new(
            disabledOutputs: IncrementalGeneratorOutputKind.None,
            trackIncrementalGeneratorSteps: true);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [new DatabaseSchemaGenerator().AsSourceGenerator()],
            driverOptions: options);

        driver = driver.RunGeneratorsAndUpdateCompilation(
            comp1,
            out _,
            out ImmutableArray<Diagnostic> diags1);
        driver = driver.RunGeneratorsAndUpdateCompilation(
            comp2,
            out _,
            out ImmutableArray<Diagnostic> diags2);

        GeneratorDriverRunResult result2 = driver.GetRunResult();
        Assert.Empty(diags1);
        Assert.Empty(diags2);
        Assert.Empty(result2.Diagnostics);
        Assert.Null(result2.Results[0].Exception);
    }

    [Fact]
    public void Execute_WithUnrelatedSyntaxEdit_HitsCachedOrUnchanged()
    {
        const string SourceV1 = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table("players")]
            public partial struct Player
            {
                [Key]
                public ulong Id;
            }
            """;

        const string SourceV2 = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table("players")]
            public partial struct Player
            {
                [Key]
                public ulong Id;
            }

            public sealed class UnrelatedHelper
            {
            }
            """;

        SyntaxTree tree1 = CSharpSyntaxTree.ParseText(SourceV1);
        SyntaxTree tree2 = CSharpSyntaxTree.ParseText(SourceV2);
        CSharpCompilation comp1 = CreateCompilation([tree1]);
        CSharpCompilation comp2 = comp1.ReplaceSyntaxTree(tree1, tree2);

        GeneratorDriverOptions options = new(
            disabledOutputs: IncrementalGeneratorOutputKind.None,
            trackIncrementalGeneratorSteps: true);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [new DatabaseSchemaGenerator().AsSourceGenerator()],
            driverOptions: options);

        driver = driver.RunGeneratorsAndUpdateCompilation(comp1, out _, out _);
        driver = driver.RunGeneratorsAndUpdateCompilation(comp2, out _, out _);

        GeneratorRunResult genResult2 = driver.GetRunResult().Results[0];
        bool hasCachedOrUnchanged = false;
        foreach (ImmutableArray<IncrementalGeneratorRunStep> steps in genResult2.TrackedOutputSteps.Values)
        {
            foreach (IncrementalGeneratorRunStep step in steps)
            {
                foreach ((object Value, IncrementalStepRunReason Reason) output in step.Outputs)
                {
                    if (output.Reason is IncrementalStepRunReason.Cached or IncrementalStepRunReason.Unchanged)
                    {
                        hasCachedOrUnchanged = true;
                    }
                }
            }
        }

        Assert.True(hasCachedOrUnchanged);
    }

    private static CSharpCompilation CreateCompilation(string source)
        => CreateCompilation([CSharpSyntaxTree.ParseText(source)]);

    private static CSharpCompilation CreateCompilation(SyntaxTree[] syntaxTrees)
    {
        MetadataReference[] references =
        [
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(Assembly.Load("System.Runtime").Location),
            MetadataReference.CreateFromFile(Assembly.Load("System.Collections").Location),
            MetadataReference.CreateFromFile(Assembly.Load("System.Memory").Location),
            MetadataReference.CreateFromFile(typeof(Bytes32).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(TableAttribute).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(DataWriter).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(DataWriterExtensions).Assembly.Location)
        ];

        return CSharpCompilation.Create(
            assemblyName: "SchemaGeneratorCompileCheck",
            syntaxTrees: syntaxTrees,
            references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    [Fact]
    public void Execute_WithTypeNamesDifferingOnlyInCase_GeneratesBothTables()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table("players_upper")]
            public partial struct Player
            {
                [Key]
                public ulong Id;
            }

            [Table("players_lower")]
            public partial struct player
            {
                [Key]
                public ulong Id;
            }
            """;

        CSharpCompilation compilation = CreateCompilation(Source);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new DatabaseSchemaGenerator());
        GeneratorDriver runDriver = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out Compilation outputCompilation,
            out ImmutableArray<Diagnostic> generatorDiagnostics);

        Assert.Empty(generatorDiagnostics);
        Assert.Equal(2, runDriver.GetRunResult().GeneratedTrees.Length);
        Assert.DoesNotContain(
            outputCompilation.GetDiagnostics(),
            static d => d.Severity == DiagnosticSeverity.Error);
    }
}
