// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Nalix.Abstractions.Primitives;
using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Generators;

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
        Assert.Contains("Write(ref DataWriter writer", text, StringComparison.Ordinal);
        Assert.Contains("Read(ref DataReader reader)", text, StringComparison.Ordinal);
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
        Assert.Contains(result.GeneratedTrees, static t => t.FilePath.EndsWith("FullRow.TableRow.g.cs", StringComparison.Ordinal));
        Assert.Contains(result.GeneratedTrees, static t => t.FilePath.EndsWith("FullDbContext.DatabaseContext.g.cs", StringComparison.Ordinal));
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
}
