// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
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

        SyntaxTree syntaxTree = CSharpSyntaxTree.ParseText(Source);
        MetadataReference[] references =
        [
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(Assembly.Load("System.Runtime").Location),
            MetadataReference.CreateFromFile(typeof(TableAttribute).Assembly.Location)
        ];

        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName: "SchemaGeneratorTestAssembly",
            syntaxTrees: [syntaxTree],
            references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        DatabaseSchemaGenerator generator = new();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(generator);
        GeneratorDriverRunResult result = driver.RunGenerators(compilation).GetRunResult();

        Assert.Empty(result.Diagnostics);
        SyntaxTree generated = Assert.Single(result.GeneratedTrees);
        string text = generated.ToString();
        Assert.Contains("CreateIndexes()", text, StringComparison.Ordinal);
        Assert.Contains("GetSerializedSize(", text, StringComparison.Ordinal);
        Assert.Contains("Write(ref DataWriter writer", text, StringComparison.Ordinal);
        Assert.Contains("Read(ref DataReader reader)", text, StringComparison.Ordinal);
    }
}
