// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Nalix.Abstractions.Primitives;
using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Analyzers.Rules;
using Nalix.Database.Generators;

namespace Nalix.Database.Analyzers.Tests.Analyzers;

public sealed class TableDeclarationAnalyzerTests
{
    [Fact]
    public async Task Analyze_WhenTableIsClass_ReportsNlxdb001()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            public sealed class BadTable
            {
                public ulong Id { get; set; }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal("NLXDB001", diagnostic.Id);
    }

    [Fact]
    public async Task Analyze_WhenTableIsNonPartialStruct_ReportsNlxdb001()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            public struct NonPartialTable
            {
                public ulong Id;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal("NLXDB001", diagnostic.Id);
    }

    [Fact]
    public async Task Analyze_WhenTableIsPartialStructWithValidKey_ReportsNoDiagnostics()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            public partial struct GoodTable
            {
                [Key]
                public ulong Id;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task Analyze_WhenTableHasNoKey_ReportsNlxdb002()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            public partial struct KeylessTable
            {
                public ulong Id;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal("NLXDB002", diagnostic.Id);
    }

    [Fact]
    public async Task Analyze_WhenColumnTypeIsUnsupported_ReportsNlxdb003()
    {
        const string Source = """
            using System.Collections.Generic;
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            public partial struct BadColumnTable
            {
                [Key]
                public ulong Id;
                public List<int> Tags;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal("NLXDB003", diagnostic.Id);
    }

    [Fact]
    public async Task Analyze_WhenAutoIncrementOnStringKey_ReportsNlxdb004()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            public partial struct BadAutoIncTable
            {
                [Key]
                [AutoIncrement]
                public string Id;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal("NLXDB004", diagnostic.Id);
    }

    [Fact]
    public async Task Analyze_WhenStructIndexTargetMissing_ReportsNlxdb005()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            [Index("MissingColumn")]
            public partial struct BadIndexTable
            {
                [Key]
                public ulong Id;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal("NLXDB005", diagnostic.Id);
    }

    [Fact]
    public async Task Analyze_WhenCompositeIndexSecondMemberMissing_ReportsNlxdb005()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            [Index("ZoneId", "MissingColumn")]
            public partial struct BadCompositeIndexTable
            {
                [Key]
                public ulong Id;
                public uint ZoneId;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal("NLXDB005", diagnostic.Id);
    }

    [Fact]
    public async Task Analyze_WhenOrderedIndexTargetsBinaryColumn_ReportsNlxdb006()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            public partial struct BadOrderedIndexTable
            {
                [Key]
                public ulong Id;

                [Index(IsOrdered = true)]
                public byte[] Payload;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal("NLXDB006", diagnostic.Id);
    }

    [Fact]
    public async Task Analyze_WhenValidCompositeOrderedIndexAndReadOnlyMemory_ReportsNoDiagnostics()
    {
        const string Source = """
            using System;
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            [Index(nameof(ZoneId), nameof(Score), IsOrdered = true)]
            public partial struct ValidCompositeTable
            {
                [Key]
                public ulong Id;
                public uint ZoneId;
                public int Score;
                public ReadOnlyMemory<byte> Blob;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task Analyze_WhenForeignKeyTargetKeyTypeMismatches_ReportsNlxdb007()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            public partial struct Guild
            {
                [Key]
                public uint Id;
            }

            [Table]
            public partial struct Player
            {
                [Key]
                public ulong Id;

                [ForeignKey(typeof(Guild))]
                public ulong GuildId;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal("NLXDB007", diagnostic.Id);
    }

    [Fact]
    public async Task Analyze_WhenDatabaseContextNotPartial_ReportsNlxdb008()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [DatabaseContext]
            public sealed class BadContext
            {
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal("NLXDB008", diagnostic.Id);
    }

    [Fact]
    public async Task Analyze_WhenCustomCtorLeavesGetterOnlyDatabaseTableUninitialized_ReportsNlxdb009()
    {
        const string Source = """
            using Nalix.Database;
            using Nalix.Database.Abstractions.Attributes;

            namespace Nalix.Database
            {
                public sealed class DatabaseDataSource { }
                public abstract class DatabaseContext
                {
                    protected DatabaseContext(DatabaseDataSource dataSource) { }
                }
                public readonly struct DatabaseTable<TKey, TRow> { }
            }

            namespace Sample
            {
                [Table]
                public partial struct Item
                {
                    [Key]
                    public ulong Id;
                }

                [DatabaseContext]
                public sealed partial class CustomCtorContext : DatabaseContext
                {
                    public DatabaseTable<ulong, Item> Items { get; }

                    public CustomCtorContext(DatabaseDataSource dataSource)
                        : base(dataSource)
                    {
                    }
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal("NLXDB009", diagnostic.Id);
    }

    [Fact]
    public async Task Analyze_WhenNullableColumnAndNullableForeignKeyUsed_ReportsNoDiagnostics()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            public partial struct Category
            {
                [Key]
                public uint Id;
            }

            [Table]
            public partial struct Product
            {
                [Key]
                public ulong Id;

                [Index]
                [ForeignKey(typeof(Category), OnDelete = ReferentialAction.Cascade)]
                public uint? CategoryId;

                public int? Discount;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task Analyze_WhenBlobIdAndNullableBlobIdColumnsUsed_ReportsNoDiagnostics()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;
            using Nalix.Database.Abstractions.Primitives;

            namespace Sample;

            [Table(EvictionPolicy = TableEvictionPolicy.Tiered)]
            public partial struct ReplayRecord
            {
                [Key]
                public ulong Id;

                [Index(IsOrdered = true)]
                public BlobId ReplayId;

                public BlobId? ThumbnailId;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task Analyze_WhenBytes32ColumnsAndHashIndexUsed_ReportsNoDiagnostics()
    {
        const string Source = """
            using Nalix.Abstractions.Primitives;
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            public partial struct AccountToken
            {
                [Key]
                public ulong Id;

                [Index(IsUnique = true)]
                public Bytes32 TokenHash;

                public Bytes32? BackupHash;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task Analyze_WhenBytes32UsedAsKeyOrOrderedIndex_ReportsErrors()
    {
        const string Source = """
            using Nalix.Abstractions.Primitives;
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            public partial struct InvalidBytes32Table
            {
                [Key]
                public Bytes32 Id;

                [Index(IsOrdered = true)]
                public Bytes32 Digest;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Assert.Contains(diagnostics, static d => d.Id == "NLXDB003");
        Assert.Contains(diagnostics, static d => d.Id == "NLXDB006");
    }

    [Fact]
    public async Task Analyze_WhenTableDeclaresMultipleKeys_ReportsNlxdb002()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            public partial struct MultiKeyTable
            {
                [Key]
                public int A;

                [Key]
                public int B;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Assert.Contains(diagnostics, static d => d.Id == "NLXDB002");
    }

    [Fact]
    public async Task Analyze_WhenKeyColumnIsNullable_ReportsNlxdb003()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            public partial struct NullableKeyTable
            {
                [Key]
                public int? Id;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Assert.Contains(diagnostics, static d => d.Id == "NLXDB003");
    }

    [Fact]
    public async Task Analyze_WhenAutoIncrementTargetsNonKeyColumn_ReportsNlxdb004()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            public partial struct BadAutoIncColumnTable
            {
                [Key]
                public int Id;

                [AutoIncrement]
                public int Counter;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Assert.Contains(diagnostics, static d => d.Id == "NLXDB004");
    }

    [Fact]
    public async Task Analyze_WhenDatabaseContextDoesNotInheritBaseClass_ReportsNlxdb008()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [DatabaseContext]
            public sealed partial class NotInheritingContext
            {
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Assert.Contains(diagnostics, static d => d.Id == "NLXDB008");
    }

    [Fact]
    public async Task Analyze_WhenCustomCtorInitializesGetterOnlyDatabaseTable_ReportsNoDiagnostics()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Nalix.Database
            {
                public sealed class DatabaseDataSource { }
                public abstract class DatabaseContext
                {
                    protected DatabaseContext(DatabaseDataSource ds, object? p = null, bool owns = false) { }
                    protected DatabaseTable<TKey, TRow> Set<TKey, TRow>() => default;
                }
                public readonly struct DatabaseTable<TKey, TRow> { }
            }

            namespace Sample
            {
                [Table]
                public partial struct Item
                {
                    [Key]
                    public int Id;
                }

                [DatabaseContext]
                public sealed partial class InitializedCtorContext : Nalix.Database.DatabaseContext
                {
                    public InitializedCtorContext(Nalix.Database.DatabaseDataSource ds) : base(ds)
                    {
                        this.Items = this.Set<int, Item>();
                    }

                    public Nalix.Database.DatabaseTable<int, Item> Items { get; }
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task Analyze_WhenMemberNameCollidesWithGeneratedMember_ReportsNlxdb013()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            public partial struct ClashingTable
            {
                public const string TableName = "clashing";

                [Key]
                public ulong Id;

                public int Write;

                public string Schema { get; set; }

                public int Level;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Assert.All(diagnostics, static d => Assert.Equal("NLXDB013", d.Id));
        Assert.Equal(
            ["Schema", "TableName", "Write"],
            diagnostics.Select(static d => d.GetMessage(CultureInfo.InvariantCulture).Split('\'')[1]).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Analyze_WhenTableTypeNameCollidesWithGeneratedMember_ReportsNlxdb013()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table("schemas")]
            public partial struct Schema
            {
                [Key]
                public ulong Id;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal("NLXDB013", diagnostic.Id);
    }

    [Fact]
    public async Task Analyze_WithGeneratedTableMembers_DoesNotReportNlxdb013()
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
            [Index(nameof(Tag), nameof(Blob))]
            public partial struct Member
            {
                [Key]
                public ulong Id;

                [Index]
                [ForeignKey(typeof(Guild))]
                public uint GuildId;

                public int Tag;

                public byte[] Blob;
            }
            """;

        CSharpCompilation compilation = CreateCompilation(Source);
        _ = CSharpGeneratorDriver.Create(new DatabaseSchemaGenerator()).RunGeneratorsAndUpdateCompilation(
            compilation,
            out Compilation outputCompilation,
            out ImmutableArray<Diagnostic> generatorDiagnostics);
        Assert.Empty(generatorDiagnostics);
        Assert.True(outputCompilation.SyntaxTrees.Count() > 1);

        ImmutableArray<Diagnostic> diagnostics = await outputCompilation
            .WithAnalyzers([new TableDeclarationAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();

        Assert.Empty(diagnostics);
    }

    private static async Task<ImmutableArray<Diagnostic>> RunAnalyzerAsync(string source)
    {
        CSharpCompilation compilation = CreateCompilation(source);
        TableDeclarationAnalyzer analyzer = new();
        CompilationWithAnalyzers compilationWithAnalyzers = compilation.WithAnalyzers([analyzer]);
        ImmutableArray<Diagnostic> diagnostics = await compilationWithAnalyzers.GetAnalyzerDiagnosticsAsync();
        return diagnostics;
    }

    private static CSharpCompilation CreateCompilation(string source)
    {
        SyntaxTree syntaxTree = CSharpSyntaxTree.ParseText(source);
        MetadataReference[] references =
        [
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(Assembly.Load("System.Runtime").Location),
            MetadataReference.CreateFromFile(typeof(Bytes32).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(TableAttribute).Assembly.Location)
        ];

        return CSharpCompilation.Create(
            assemblyName: "TableAnalyzerTestAssembly",
            syntaxTrees: [syntaxTree],
            references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }
}
