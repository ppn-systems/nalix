// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Immutable;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Analyzers.Rules;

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

        ImmutableArray<Diagnostic> diagnostics = await RUN_ANALYZER_ASYNC(Source);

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

        ImmutableArray<Diagnostic> diagnostics = await RUN_ANALYZER_ASYNC(Source);

        Diagnostic diagnostic = Assert.Single(diagnostics);
        Assert.Equal("NLXDB001", diagnostic.Id);
    }

    [Fact]
    public async Task Analyze_WhenTableIsPartialStruct_ReportsNoDiagnostics()
    {
        const string Source = """
            using Nalix.Database.Abstractions.Attributes;

            namespace Sample;

            [Table]
            public partial struct GoodTable
            {
                public ulong Id;
            }
            """;

        ImmutableArray<Diagnostic> diagnostics = await RUN_ANALYZER_ASYNC(Source);

        Assert.Empty(diagnostics);
    }

    private static async Task<ImmutableArray<Diagnostic>> RUN_ANALYZER_ASYNC(string source)
    {
        SyntaxTree syntaxTree = CSharpSyntaxTree.ParseText(source);
        MetadataReference[] references =
        [
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(Assembly.Load("System.Runtime").Location),
            MetadataReference.CreateFromFile(typeof(TableAttribute).Assembly.Location)
        ];

        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName: "TableAnalyzerTestAssembly",
            syntaxTrees: [syntaxTree],
            references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        TableDeclarationAnalyzer analyzer = new();
        CompilationWithAnalyzers compilationWithAnalyzers = compilation.WithAnalyzers([analyzer]);
        ImmutableArray<Diagnostic> diagnostics = await compilationWithAnalyzers.GetAnalyzerDiagnosticsAsync();
        return diagnostics;
    }
}
