// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.
using Nalix.Abstractions.Serialization;

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Nalix.Analyzers.Analyzers;
using Xunit;

namespace Nalix.Analyzers.Tests.TestSupport;

internal static class Verifier<TCodeFix>
    where TCodeFix : CodeFixProvider, new()
{
    public static async Task VerifyAnalyzerAsync(string source, params string[] expectedDiagnosticIds)
        => await VerifyAnalyzerAsync([source], expectedDiagnosticIds).ConfigureAwait(false);

    public static async Task VerifyAnalyzerInAssemblyAsync(string source, string assemblyName, params string[] expectedDiagnosticIds)
        => await VerifyAnalyzerInAssemblyAsync([source], assemblyName, expectedDiagnosticIds).ConfigureAwait(false);

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Globalization", "CA1310:Specify StringComparison for correctness", Justification = "<Pending>")]
    public static async Task VerifyAnalyzerAsync(string[] sources, params string[] expectedDiagnosticIds)
    {
        Project project = CreateProject(sources);
        Document document = project.Documents.First(d => d.Name != "Prelude.cs");
        ImmutableArray<Diagnostic> diagnostics = await GetDiagnosticsAsync(document).ConfigureAwait(false);

        // Filter diagnostics to only those in TestX.cs files
        string[] actual = [.. diagnostics
            .Where(d => d.Location.SourceTree?.FilePath?.StartsWith("Test") == true)
            .Select(d => d.Id)
            .OrderBy(x => x)];

        string[] expected = [.. expectedDiagnosticIds.OrderBy(x => x)];
        Assert.Equal(expected, actual);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Globalization", "CA1310:Specify StringComparison for correctness", Justification = "<Pending>")]
    public static async Task VerifyAnalyzerInAssemblyAsync(string[] sources, string assemblyName, params string[] expectedDiagnosticIds)
    {
        Project project = CreateProject(sources, assemblyName);
        Document document = project.Documents.First(d => d.Name != "Prelude.cs");
        ImmutableArray<Diagnostic> diagnostics = await GetDiagnosticsAsync(document).ConfigureAwait(false);

        string[] actual = [.. diagnostics
            .Where(d => d.Location.SourceTree?.FilePath?.StartsWith("Test") == true)
            .Select(d => d.Id)
            .OrderBy(x => x)];

        string[] expected = [.. expectedDiagnosticIds.OrderBy(x => x)];
        Assert.Equal(expected, actual);
    }

    /// <summary>Returns the messages of every <paramref name="diagnosticId"/> diagnostic reported in the test sources.</summary>
    public static async Task<string[]> GetMessagesAsync(string[] sources, string diagnosticId)
    {
        Project project = CreateProject(sources);
        Document document = project.Documents.First(d => d.Name != "Prelude.cs");
        ImmutableArray<Diagnostic> diagnostics = await GetDiagnosticsAsync(document).ConfigureAwait(false);

        return [.. diagnostics
            .Where(d => d.Id == diagnosticId)
            .Select(static d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture))];
    }

    /// <summary>
    /// Runs the analyzer over <paramref name="source"/> compiled against the real Nalix assemblies only, without the
    /// stub prelude, so the analyzer has to resolve the shipped type names.
    /// </summary>
    public static async Task VerifyAnalyzerAgainstRealAssembliesAsync(string source, params string[] expectedDiagnosticIds)
    {
        string[] trustedAssemblies = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))?
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            ?? [];

        SyntaxTree tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview), path: "Test0.cs");
        CSharpCompilation compilation = CSharpCompilation.Create(
            "RealApiTestProject",
            [tree],
            [.. trustedAssemblies.Distinct(StringComparer.OrdinalIgnoreCase).Select(static path => MetadataReference.CreateFromFile(path))],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        Diagnostic[] compilationErrors = [.. compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)];
        Assert.True(compilationErrors.Length == 0, string.Join(System.Environment.NewLine, compilationErrors.Select(static d => d.ToString())));

        ImmutableArray<Diagnostic> diagnostics = await compilation
            .WithAnalyzers([new NalixUsageAnalyzer()])
            .GetAnalyzerDiagnosticsAsync()
            .ConfigureAwait(false);

        string[] actual = [.. diagnostics
            .Where(d => d.Location.SourceTree == tree)
            .Select(d => d.Id)
            .OrderBy(x => x, StringComparer.Ordinal)];

        string[] expected = [.. expectedDiagnosticIds.OrderBy(x => x, StringComparer.Ordinal)];
        Assert.Equal(expected, actual);
    }

    /// <summary>
    /// Runs the analyzer over <paramref name="source"/> compiled against the real assemblies, leaving out those that
    /// <paramref name="isExcluded"/> matches by simple name. Every analyzer diagnostic is compared, including the ones
    /// without a location such as NALIX105.
    /// </summary>
    public static async Task VerifyAnalyzerWithoutAssembliesAsync(
        string source,
        string assemblyName,
        Func<string, bool> isExcluded,
        params string[] expectedDiagnosticIds)
    {
        string[] trustedAssemblies = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))?
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            ?? [];

        SyntaxTree tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview), path: "Test0.cs");
        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName,
            [tree],
            [.. trustedAssemblies
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(path => !isExcluded(Path.GetFileNameWithoutExtension(path)))
                .Select(static path => MetadataReference.CreateFromFile(path))],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        Diagnostic[] compilationErrors = [.. compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)];
        Assert.True(compilationErrors.Length == 0, string.Join(System.Environment.NewLine, compilationErrors.Select(static d => d.ToString())));
        Assert.Null(compilation.GetTypeByMetadataName("Nalix.Codec.DataFrames.PacketBase`1"));

        ImmutableArray<Diagnostic> diagnostics = await compilation
            .WithAnalyzers([new NalixUsageAnalyzer()])
            .GetAnalyzerDiagnosticsAsync()
            .ConfigureAwait(false);

        string[] actual = [.. diagnostics.Select(d => d.Id).OrderBy(x => x, StringComparer.Ordinal)];
        string[] expected = [.. expectedDiagnosticIds.OrderBy(x => x, StringComparer.Ordinal)];
        Assert.Equal(expected, actual);
    }

    /// <summary>
    /// Runs the analyzer over a <paramref name="source"/> that does not compile, as happens while it is being typed.
    /// </summary>
    public static async Task VerifyAnalyzerOnBrokenSourceAsync(string source, params string[] expectedDiagnosticIds)
    {
        Project project = CreateProject([source]);
        Compilation compilation = (await project.GetCompilationAsync().ConfigureAwait(false))!;
        Assert.Contains(compilation.GetDiagnostics(), static d => d.Severity == DiagnosticSeverity.Error);

        ImmutableArray<Diagnostic> diagnostics = await compilation
            .WithAnalyzers([new NalixUsageAnalyzer()])
            .GetAnalyzerDiagnosticsAsync()
            .ConfigureAwait(false);

        string[] actual = [.. diagnostics
            .Where(static d => d.Location.SourceTree?.FilePath == "Test0.cs" || d.Id == "AD0001")
            .Select(static d => d.Id)
            .OrderBy(x => x, StringComparer.Ordinal)];

        Assert.Equal(expectedDiagnosticIds, actual);
    }

    public static async Task VerifyCodeFixAsync(string source, string fixedSource, string diagnosticId)
        => await VerifyCodeFixAsync(source, fixedSource, diagnosticId, 0).ConfigureAwait(false);

    public static async Task VerifyCodeFixAsync(string source, string fixedSource, string diagnosticId, int actionIndex)
        => await VerifyCodeFixAsync(source, fixedSource, diagnosticId, actionIndex, expectedTitle: null, expectedEquivalenceKey: null).ConfigureAwait(false);

    public static async Task VerifyCodeFixAsync(
        string source,
        string fixedSource,
        string diagnosticId,
        int actionIndex,
        string? expectedTitle,
        string? expectedEquivalenceKey)
    {
        Document document = CreateDocument(source);
        ImmutableArray<Diagnostic> diagnostics = await GetDiagnosticsAsync(document).ConfigureAwait(false);
        Diagnostic diagnostic = diagnostics.First(d => d.Id == diagnosticId);
        await VerifyCodeFixCoreAsync(document, diagnostic, fixedSource, actionIndex, expectedTitle, expectedEquivalenceKey).ConfigureAwait(false);
    }

    public static async Task VerifyCodeFixWithSyntheticDiagnosticAsync(
        string source,
        string fixedSource,
        string diagnosticId,
        string diagnosticMessage,
        string locateText,
        int actionIndex = 0)
        => await VerifyCodeFixWithSyntheticDiagnosticAsync(
            source,
            fixedSource,
            diagnosticId,
            diagnosticMessage,
            locateText,
            actionIndex,
            expectedTitle: null,
            expectedEquivalenceKey: null).ConfigureAwait(false);

    public static async Task VerifyCodeFixWithSyntheticDiagnosticAsync(
        string source,
        string fixedSource,
        string diagnosticId,
        string diagnosticMessage,
        string locateText,
        int actionIndex,
        string? expectedTitle,
        string? expectedEquivalenceKey)
    {
        Document document = CreateDocument(source);
        int start = source.IndexOf(locateText, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Could not find text '{locateText}' in source.");
        SyntaxTree syntaxTree = (await document.GetSyntaxTreeAsync().ConfigureAwait(false))!;
        FileLinePositionSpan lineSpan = syntaxTree.GetLineSpan(new TextSpan(start, locateText.Length));

        DiagnosticDescriptor descriptor = new(
            diagnosticId,
            diagnosticId,
            "{0}",
            "Test",
            DiagnosticSeverity.Warning,
            isEnabledByDefault: true);

        Diagnostic diagnostic = Diagnostic.Create(
            descriptor,
            Location.Create(
                document.FilePath ?? "Test.cs",
                new TextSpan(start, locateText.Length),
                lineSpan.Span),
            diagnosticMessage);
        await VerifyCodeFixCoreAsync(document, diagnostic, fixedSource, actionIndex, expectedTitle, expectedEquivalenceKey).ConfigureAwait(false);
    }

    /// <summary>
    /// Applies the code action at <paramref name="actionIndex"/> to every <paramref name="diagnosticId"/> diagnostic in
    /// the document at once, through the provider's Fix All provider, and compares the result.
    /// </summary>
    public static async Task VerifyFixAllAsync(string source, string fixedSource, string diagnosticId, int actionIndex)
    {
        Document document = CreateDocument(source);
        ImmutableArray<Diagnostic> diagnostics = [.. (await GetDiagnosticsAsync(document).ConfigureAwait(false))
            .Where(d => d.Id == diagnosticId && d.Location.SourceTree?.FilePath == document.Name)];
        Assert.NotEmpty(diagnostics);

        CodeFixProvider codeFix = new TCodeFix();
        List<CodeAction> actions = [];
        await codeFix.RegisterCodeFixesAsync(new CodeFixContext(
            document,
            diagnostics[0],
            (action, _) => actions.Add(action),
            CancellationToken.None)).ConfigureAwait(false);
        Assert.True(actions.Count > actionIndex, $"Expected at least {actionIndex + 1} code fix action(s), got {actions.Count}.");

        FixAllProvider fixAllProvider = codeFix.GetFixAllProvider()
            ?? throw new InvalidOperationException("The code fix provider has no Fix All provider.");
        FixAllContext fixAllContext = new(
            document,
            codeFix,
            FixAllScope.Document,
            actions[actionIndex].EquivalenceKey,
            [diagnosticId],
            new FixedDiagnosticProvider(diagnostics),
            CancellationToken.None);

        CodeAction fixAll = await fixAllProvider.GetFixAsync(fixAllContext).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The Fix All provider returned no code action.");
        ImmutableArray<CodeActionOperation> operations = await fixAll.GetOperationsAsync(CancellationToken.None).ConfigureAwait(false);
        ApplyChangesOperation applyChanges = operations.OfType<ApplyChangesOperation>().Single();
        Document updatedDocument = applyChanges.ChangedSolution.GetDocument(document.Id)!;
        string actual = (await updatedDocument.GetTextAsync().ConfigureAwait(false)).ToString();
        Assert.Equal(Normalize(fixedSource), Normalize(actual));
    }

    /// <summary>
    /// Applies every code action the provider offers for the first <paramref name="diagnosticId"/> diagnostic and
    /// asserts that each changed document still compiles.
    /// </summary>
    public static async Task VerifyCodeFixesCompileAsync(string source, string diagnosticId)
    {
        Document document = CreateDocument(source);
        ImmutableArray<Diagnostic> diagnostics = await GetDiagnosticsAsync(document).ConfigureAwait(false);
        Diagnostic diagnostic = diagnostics.First(d => d.Id == diagnosticId);

        CodeFixProvider codeFix = new TCodeFix();
        List<CodeAction> actions = [];
        await codeFix.RegisterCodeFixesAsync(new CodeFixContext(
            document,
            diagnostic,
            (action, _) => actions.Add(action),
            CancellationToken.None)).ConfigureAwait(false);
        Assert.NotEmpty(actions);

        foreach (CodeAction action in actions)
        {
            ImmutableArray<CodeActionOperation> operations = await action.GetOperationsAsync(CancellationToken.None).ConfigureAwait(false);
            ApplyChangesOperation applyChanges = operations.OfType<ApplyChangesOperation>().Single();
            Compilation compilation = (await applyChanges.ChangedSolution.GetProject(document.Project.Id)!
                .GetCompilationAsync().ConfigureAwait(false))!;
            Diagnostic[] errors = [.. compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)];
            Assert.True(errors.Length == 0, $"'{action.Title}' produced code that does not compile: " + string.Join(System.Environment.NewLine, errors.Select(static d => d.ToString())));
        }
    }

    private static async Task VerifyCodeFixCoreAsync(
        Document document,
        Diagnostic diagnostic,
        string fixedSource,
        int actionIndex,
        string? expectedTitle,
        string? expectedEquivalenceKey)
    {
        CodeFixProvider codeFix = new TCodeFix();
        List<CodeAction> actions = [];
        CodeFixContext context = new(
            document,
            diagnostic,
            (action, _) => actions.Add(action),
            CancellationToken.None);

        await codeFix.RegisterCodeFixesAsync(context).ConfigureAwait(false);
        Assert.True(actions.Count > actionIndex, $"Expected at least {actionIndex + 1} code fix action(s), got {actions.Count}.");

        CodeAction action = actions[actionIndex];
        if (expectedTitle is not null)
        {
            Assert.Equal(expectedTitle, action.Title);
        }

        if (expectedEquivalenceKey is not null)
        {
            Assert.Equal(expectedEquivalenceKey, action.EquivalenceKey);
        }

        ImmutableArray<CodeActionOperation> operations = await action.GetOperationsAsync(CancellationToken.None).ConfigureAwait(false);
        ApplyChangesOperation applyChanges = operations.OfType<ApplyChangesOperation>().Single();
        Document updatedDocument = applyChanges.ChangedSolution.GetDocument(document.Id)!;
        string actual = (await updatedDocument.GetTextAsync().ConfigureAwait(false)).ToString();
        Assert.Equal(Normalize(fixedSource), Normalize(actual));
    }

    private static async Task<ImmutableArray<Diagnostic>> GetDiagnosticsAsync(Document document)
    {
        Compilation compilation = await document.Project.GetCompilationAsync().ConfigureAwait(false)
            ?? throw new InvalidOperationException("Compilation could not be created.");
        Diagnostic[] compilationErrors = [.. compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)];
        Assert.True(compilationErrors.Length == 0, string.Join(System.Environment.NewLine, compilationErrors.Select(static d => d.ToString())));
        string[] requiredMetadataNames =
        [
            "Nalix.Abstractions.Networking.Packets.PacketOpcodeAttribute",
            "Nalix.Abstractions.Networking.Packets.PacketHandlerAttribute",
            "Nalix.Abstractions.Networking.Packets.IPacket",
            "Nalix.Codec.DataFrames.PacketBase`1",
            "Nalix.Abstractions.Serialization.SerializeHeaderAttribute",
            "Nalix.Abstractions.Serialization.SerializePackableAttribute",
            "Nalix.Abstractions.Serialization.SerializeIgnoreAttribute",
            "Nalix.Abstractions.Serialization.SerializeDynamicSizeAttribute",
            "Nalix.Abstractions.Serialization.SerializeLayout",
            "Nalix.Abstractions.Networking.Packets.PacketHeaderOffset",
            "Nalix.Runtime.Dispatching.PacketContext`1",
            "Nalix.Abstractions.Networking.IConnection",
            "Nalix.Network.Routing.PacketDispatchOptions`1",
            "Nalix.Codec.DataFrames.PacketRegistryFactory",
            "Nalix.Abstractions.Networking.Packets.IPacketDeserializer`1",
            "Nalix.Abstractions.Middleware.IPacketMiddleware`1",
            "Nalix.Abstractions.Serialization.SerializeOrderAttribute",
            "Nalix.Abstractions.Middleware.MiddlewareOrderAttribute",
            "Nalix.Abstractions.Middleware.MiddlewareStageAttribute",
            "Nalix.Abstractions.Middleware.MiddlewareStage",
            "Nalix.Environment.Configuration.Binding.ConfigurationLoader",
            "Nalix.Abstractions.ConfigurationIgnoreAttribute",
            "Nalix.SDK.Options.RequestOptions",
            "Nalix.SDK.Transport.Extensions.RequestExtensions",
            "Nalix.SDK.Transport.TcpSession",
            "Nalix.Hosting.NetworkApplicationBuilder",
            "Nalix.Abstractions.Serialization.IFixedSizeSerializable",
            "Nalix.Abstractions.Networking.Packets.IPacketContext`1",
            "Nalix.Abstractions.IBufferLease",
            "Nalix.Runtime.Dispatching.IPacketDispatch",
            "Nalix.Abstractions.Exceptions.ExceptionClassifier",
            "Nalix.Codec.Pooling.PacketScope`1"
        ];
        string[] missingMetadata = [.. requiredMetadataNames.Where(name => compilation.GetTypeByMetadataName(name) is null)];
        Assert.True(missingMetadata.Length == 0, "Missing metadata: " + string.Join(", ", missingMetadata));

        CompilationWithAnalyzers withAnalyzers = compilation.WithAnalyzers(
            [new NalixUsageAnalyzer()]);

        return await withAnalyzers.GetAnalyzerDiagnosticsAsync().ConfigureAwait(false);
    }

    private static Document CreateDocument(string source) => CreateProject([source]).Documents.First(d => d.Name == "Test0.cs");

    private static Project CreateProject(string[] sources, string? assemblyName = null)
    {
        ProjectId projectId = ProjectId.CreateNewId();
        string[] trustedAssemblies = ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))?
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            ?? [];

        string effectiveAssemblyName = assemblyName ?? "TestProject";

        Solution solution = new AdhocWorkspace().CurrentSolution
            .AddProject(projectId, "TestProject", effectiveAssemblyName, LanguageNames.CSharp)
            .WithProjectCompilationOptions(projectId, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary))
            .WithProjectParseOptions(projectId, new CSharpParseOptions(LanguageVersion.Preview, documentationMode: DocumentationMode.Parse))
            .AddDocument(DocumentId.CreateNewId(projectId), "Prelude.cs", SourceText.From(TestSources.Prelude));

        for (int i = 0; i < sources.Length; i++)
        {
            solution = solution.AddDocument(DocumentId.CreateNewId(projectId), $"Test{i}.cs", SourceText.From(sources[i]));
        }

        foreach (string assemblyPath in trustedAssemblies.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            solution = solution.AddMetadataReference(projectId, MetadataReference.CreateFromFile(assemblyPath));
        }

        return solution.GetProject(projectId)!;
    }

    private static string Normalize(string text) => text.Replace("\r\n", "\n").Trim();

    private sealed class FixedDiagnosticProvider(ImmutableArray<Diagnostic> diagnostics) : FixAllContext.DiagnosticProvider
    {
        public override Task<IEnumerable<Diagnostic>> GetAllDiagnosticsAsync(Project project, CancellationToken cancellationToken)
            => Task.FromResult<IEnumerable<Diagnostic>>(diagnostics);

        public override Task<IEnumerable<Diagnostic>> GetDocumentDiagnosticsAsync(Document document, CancellationToken cancellationToken)
            => Task.FromResult(diagnostics.Where(d => d.Location.SourceTree?.FilePath == document.Name));

        public override Task<IEnumerable<Diagnostic>> GetProjectDiagnosticsAsync(Project project, CancellationToken cancellationToken)
            => Task.FromResult<IEnumerable<Diagnostic>>([]);
    }
}

















