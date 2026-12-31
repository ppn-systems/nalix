// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Immutable;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Nalix.Abstractions.Primitives;
using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Analyzers.Rules;

namespace Nalix.Database.Analyzers.Tests.Analyzers;

public sealed class TableDeclarationAnalyzerHardeningTests
{
    [Fact]
    public async Task Analyze_WhenTableIsReadOnlyPartialStruct_ReportsNlxdb001()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            public readonly partial struct ReadOnlyTable
            {
                [Key]
                public readonly ulong Id;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal("NLXDB001", diagnostic.Id);
    }

    [Fact]
    public async Task Analyze_WhenTableIsRefPartialStruct_ReportsNlxdb001()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            public ref partial struct RefTable
            {
                [Key]
                public ulong Id;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal("NLXDB001", diagnostic.Id);
    }

    [Fact]
    public async Task Analyze_WhenColumnPropertyHasInitAccessor_ReportsNlxdb011()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            public partial struct InitPropTable
            {
                [Key]
                public ulong Id;

                public int Score { get; init; }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal("NLXDB011", diagnostic.Id);
    }

    [Fact]
    public async Task Analyze_WhenColumnFieldIsReadOnly_ReportsNlxdb011()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            public partial struct ReadOnlyFieldTable
            {
                [Key]
                public ulong Id;

                public readonly int Score;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal("NLXDB011", diagnostic.Id);
    }

    [Fact]
    public async Task Analyze_WhenColumnDefaultTypeMismatches_ReportsNlxdb011()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            public partial struct BadDefaultTypeTable
            {
                [Key]
                public ulong Id;

                [ColumnDefault("not_an_int")]
                public int Count;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal("NLXDB011", diagnostic.Id);
    }

    [Fact]
    public async Task Analyze_WhenColumnDefaultOutOfRange_ReportsNlxdb011()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            public partial struct OutOfRangeDefaultTable
            {
                [Key]
                public ulong Id;

                [ColumnDefault(300)]
                public byte Level;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal("NLXDB011", diagnostic.Id);
    }

    [Theory]
    [InlineData("1e39")]
    [InlineData("-1e39")]
    [InlineData("double.MaxValue")]
    public async Task Analyze_WhenDoubleColumnDefaultOverflowsFloat_ReportsNlxdb011(string literal)
    {
        string source = $$"""
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            public partial struct FloatOverflowDefaultTable
            {
                [Key]
                public ulong Id;

                [ColumnDefault({{literal}})]
                public float Ratio;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(source);

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal("NLXDB011", diagnostic.Id);
    }

    [Theory]
    [InlineData("1.5")]
    [InlineData("3.4e38")]
    [InlineData("1e-50")]
    [InlineData("double.PositiveInfinity")]
    [InlineData("double.NegativeInfinity")]
    [InlineData("double.NaN")]
    [InlineData("float.MaxValue")]
    [InlineData("ulong.MaxValue")]
    public async Task Analyze_WhenColumnDefaultFitsFloat_ReportsNoDiagnostics(string literal)
    {
        string source = $$"""
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            public partial struct FloatDefaultTable
            {
                [Key]
                public ulong Id;

                [ColumnDefault({{literal}})]
                public float Ratio;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(source);

        Assert.Empty(diagnostics);
    }

    [Fact]
    public async Task Analyze_WhenStructIndexHasNoArguments_ReportsNlxdb012()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            [Index]
            public partial struct EmptyStructIndexTable
            {
                [Key]
                public ulong Id;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal("NLXDB012", diagnostic.Id);
    }

    [Fact]
    public async Task Analyze_WhenMemberIndexHasArguments_ReportsNlxdb012()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            public partial struct ParameterizedMemberIndexTable
            {
                [Key]
                public ulong Id;

                [Index("Other")]
                public uint ZoneId;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal("NLXDB012", diagnostic.Id);
    }

    [Fact]
    public async Task Analyze_WhenCompositeIndexHasDuplicateColumns_ReportsNlxdb012()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            [Index(nameof(ZoneId), nameof(ZoneId))]
            public partial struct DuplicateCompositeIndexTable
            {
                [Key]
                public ulong Id;

                public uint ZoneId;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal("NLXDB012", diagnostic.Id);
    }

    [Fact]
    public async Task Analyze_WhenDatabaseContextIsAbstract_ReportsNlxdb008()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Nalix.Database
            {
                public sealed class DatabaseDataSource { }
                public abstract class DatabaseContext
                {
                    protected DatabaseContext(DatabaseDataSource dataSource) { }
                }
            }

            namespace Sample
            {
                [DatabaseContext]
                public abstract partial class AbstractContext : Nalix.Database.DatabaseContext
                {
                    protected AbstractContext(Nalix.Database.DatabaseDataSource dataSource)
                        : base(dataSource)
                    {
                    }
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal("NLXDB008", diagnostic.Id);
    }

    [Fact]
    public async Task Analyze_WhenOneConstructorForgetsTableProperty_ReportsNlxdb009()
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
                    public ulong Id;
                }

                [DatabaseContext]
                public sealed partial class MultiCtorContext : DatabaseContext
                {
                    public DatabaseTable<ulong, Item> Items { get; }

                    public MultiCtorContext(DatabaseDataSource dataSource)
                        : base(dataSource)
                    {
                        this.Items = this.Set<ulong, Item>();
                    }

                    public MultiCtorContext(DatabaseDataSource dataSource, int tag)
                        : base(dataSource)
                    {
                        _ = tag;
                    }
                }
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RunAnalyzerAsync(Source);

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal("NLXDB009", diagnostic.Id);
    }

    private static async Task<ImmutableArray<Diagnostic>> RunAnalyzerAsync(string source)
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
            assemblyName: "TableAnalyzerHardeningTestAssembly",
            syntaxTrees: [syntaxTree],
            references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        TableDeclarationAnalyzer analyzer = new();
        CompilationWithAnalyzers compilationWithAnalyzers = compilation.WithAnalyzers([analyzer]);
        ImmutableArray<Diagnostic> diagnostics = await compilationWithAnalyzers.GetAnalyzerDiagnosticsAsync();
        return diagnostics;
    }
}
