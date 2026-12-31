// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Immutable;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Nalix.Abstractions.Primitives;
using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Generators;

namespace Nalix.Database.Analyzers.Tests.Generators;

public sealed class DatabaseContextGeneratorTests
{
    private const string StubRuntimeAndTableSource = """
        using System;
        using System.Threading;
        using System.Threading.Tasks;
        using Nalix.Database.Abstractions.Attributes;
        using Nalix.Database.Abstractions.Primitives;

        namespace Nalix.Database.Concurrency
        {
            public sealed class DatabasePartition
            {
                public ValueTask<LogSequenceNumber> ExecuteAsync<TState>(
                    TState state,
                    Action<Nalix.Database.DatabaseTransaction, TState> work,
                    CancellationToken cancellationToken = default)
                    => ValueTask.FromResult(default(LogSequenceNumber));

                public ValueTask<(LogSequenceNumber Lsn, TResult Result)> ExecuteAsync<TState, TResult>(
                    TState state,
                    Func<Nalix.Database.DatabaseTransaction, TState, TResult> work,
                    CancellationToken cancellationToken = default)
                    => ValueTask.FromResult((default(LogSequenceNumber), default(TResult)!));
            }
        }

        namespace Nalix.Database
        {
            public sealed class DatabaseDataSource
            {
                public TResult Read<TState, TResult>(
                    TState state,
                    Func<ReadOnlySnapshot, TState, TResult> reader)
                    => default!;

                public LogSequenceNumber ExecuteTransaction<TState>(
                    TState state,
                    Action<DatabaseTransaction, TState> work)
                    => default;

                public TResult ExecuteTransaction<TState, TResult>(
                    TState state,
                    Func<DatabaseTransaction, TState, TResult> work,
                    out LogSequenceNumber committedLsn)
                {
                    committedLsn = default;
                    return default!;
                }
            }

            public sealed class DatabaseDataSourceBuilder
            {
                public DatabaseDataSourceBuilder RegisterTable<TKey, TRow>() => this;
            }

            public readonly struct ReadOnlySnapshot
            {
                public ReadTableSet<TKey, TRow> Table<TKey, TRow>() => default;
            }

            public readonly struct ReadTableSet<TKey, TRow> { }

            public readonly struct DatabaseTransaction
            {
                public TableSet<TKey, TRow> Table<TKey, TRow>() => default;
            }

            public readonly struct TableSet<TKey, TRow> { }

            public readonly struct DatabaseTable<TKey, TRow> { }

            public interface IDatabaseContext<TContext> { }

            public abstract class DatabaseContext
            {
                protected DatabaseContext(
                    DatabaseDataSource dataSource,
                    Concurrency.DatabasePartition? partition = null,
                    bool ownsDataSource = false)
                {
                }

                protected DatabaseDataSource DataSource => null!;
                protected Concurrency.DatabasePartition? Partition => null;
                protected void ThrowIfDisposed() { }
                protected DatabaseTable<TKey, TRow> Set<TKey, TRow>() => default;

                public static TContext Create<TContext>(Action<DatabaseDataSourceBuilder>? configure = null)
                    where TContext : IDatabaseContext<TContext>
                    => default!;
            }
        }

        namespace Sample
        {
            [Table("players")]
            public partial struct Player
            {
                [Key]
                public ulong Id;
            }

            [DatabaseContext]
            public sealed partial class MyCtx : Nalix.Database.DatabaseContext
            {
                public Nalix.Database.DatabaseTable<ulong, Player> Players { get; }

                public MyCtx(Nalix.Database.DatabaseDataSource ds)
                    : base(ds)
                {
                    this.Players = this.Set<ulong, Player>();
                }
            }
        }
        """;

    [Fact]
    public void Execute_WithSingleArgCustomConstructor_CompilesWithoutErrors()
    {
        CSharpCompilation compilation = CreateCompilation([CSharpSyntaxTree.ParseText(StubRuntimeAndTableSource)]);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new DatabaseContextGenerator());

        GeneratorDriver runDriver = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out Compilation outputCompilation,
            out ImmutableArray<Diagnostic> generatorDiagnostics);

        Assert.Empty(generatorDiagnostics);
        Assert.Single(runDriver.GetRunResult().GeneratedTrees);
        Assert.DoesNotContain(
            outputCompilation.GetDiagnostics(),
            static d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void Execute_WithUserThreeArgConstructor_DoesNotGenerateDuplicateConstructor()
    {
        const string OneArgCtor = """
                    public MyCtx(Nalix.Database.DatabaseDataSource ds)
                        : base(ds)
            """;
        const string ThreeArgCtor = """
                    public MyCtx(
                        Nalix.Database.DatabaseDataSource ds,
                        Nalix.Database.Concurrency.DatabasePartition? partition,
                        bool ownsDataSource)
                        : base(ds, partition, ownsDataSource)
            """;

        Assert.Contains(OneArgCtor, StubRuntimeAndTableSource, StringComparison.Ordinal);
        string source = "#nullable enable\n" + StubRuntimeAndTableSource.Replace(OneArgCtor, ThreeArgCtor, StringComparison.Ordinal);

        CSharpCompilation compilation = CreateCompilation([CSharpSyntaxTree.ParseText(source)]);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new DatabaseContextGenerator());

        GeneratorDriver runDriver = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out Compilation outputCompilation,
            out ImmutableArray<Diagnostic> generatorDiagnostics);

        Assert.Empty(generatorDiagnostics);
        Assert.Single(runDriver.GetRunResult().GeneratedTrees);
        Assert.DoesNotContain(
            outputCompilation.GetDiagnostics(),
            static d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void Execute_WithUnrelatedSyntaxEdit_HitsCachedOrUnchanged()
    {
        const string UpdatedSource = StubRuntimeAndTableSource + """

            namespace Sample
            {
                public sealed class UnrelatedHelper
                {
                }
            }
            """;

        SyntaxTree tree1 = CSharpSyntaxTree.ParseText(StubRuntimeAndTableSource);
        SyntaxTree tree2 = CSharpSyntaxTree.ParseText(UpdatedSource);
        CSharpCompilation comp1 = CreateCompilation([tree1]);
        CSharpCompilation comp2 = comp1.ReplaceSyntaxTree(tree1, tree2);

        GeneratorDriverOptions options = new(
            disabledOutputs: IncrementalGeneratorOutputKind.None,
            trackIncrementalGeneratorSteps: true);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [new DatabaseContextGenerator().AsSourceGenerator()],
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

    private static CSharpCompilation CreateCompilation(SyntaxTree[] syntaxTrees)
    {
        MetadataReference[] references =
        [
            MetadataReference.CreateFromFile(typeof(object).Assembly.Location),
            MetadataReference.CreateFromFile(Assembly.Load("System.Runtime").Location),
            MetadataReference.CreateFromFile(typeof(Bytes32).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(TableAttribute).Assembly.Location)
        ];

        return CSharpCompilation.Create(
            assemblyName: "ContextGeneratorTestAssembly",
            syntaxTrees: syntaxTrees,
            references: references,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    [Fact]
    public void Execute_WithContextNamesDifferingOnlyInCase_GeneratesBothContexts()
    {
        const string Source = StubRuntimeAndTableSource + """

            namespace Sample
            {
                [DatabaseContext]
                public sealed partial class myCtx : Nalix.Database.DatabaseContext
                {
                    public Nalix.Database.DatabaseTable<ulong, Player> Players { get; }

                    public myCtx(Nalix.Database.DatabaseDataSource ds)
                        : base(ds)
                    {
                        this.Players = this.Set<ulong, Player>();
                    }
                }
            }
            """;

        CSharpCompilation compilation = CreateCompilation([CSharpSyntaxTree.ParseText(Source)]);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new DatabaseContextGenerator());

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
