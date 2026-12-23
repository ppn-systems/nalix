// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.
using Microsoft.CodeAnalysis.CodeFixes;
using Nalix.Analyzers.CodeFixes;
using System.Threading.Tasks;

namespace Nalix.Analyzers.Tests.TestSupport;

internal static class AnalyzerTestHarness
{
    public static Task AssertDiagnosticIdsAsync(string source, params string[] expectedIds)
        => Verifier<ResetForPoolCodeFixProvider>.VerifyAnalyzerAsync(source, expectedIds);

    public static Task AssertDiagnosticIdsAsync(string[] sources, params string[] expectedIds)
        => Verifier<ResetForPoolCodeFixProvider>.VerifyAnalyzerAsync(sources, expectedIds);

    public static Task<string[]> GetDiagnosticMessagesAsync(string[] sources, string diagnosticId)
        => Verifier<ResetForPoolCodeFixProvider>.GetMessagesAsync(sources, diagnosticId);

    public static Task AssertDiagnosticIdsInAssemblyAsync(string source, string assemblyName, params string[] expectedIds)
        => Verifier<ResetForPoolCodeFixProvider>.VerifyAnalyzerInAssemblyAsync(source, assemblyName, expectedIds);

    public static Task AssertBrokenSourceDiagnosticIdsAsync(string source, params string[] expectedIds)
        => Verifier<ResetForPoolCodeFixProvider>.VerifyAnalyzerOnBrokenSourceAsync(source, expectedIds);

    public static Task AssertRealApiDiagnosticIdsAsync(string source, params string[] expectedIds)
        => Verifier<ResetForPoolCodeFixProvider>.VerifyAnalyzerAgainstRealAssembliesAsync(source, expectedIds);

    /// <summary>A project that references the lower Nalix packages but not Nalix.Codec, nor what depends on it.</summary>
    public static Task AssertDiagnosticIdsWithoutCodecAsync(string source, string assemblyName, params string[] expectedIds)
        => Verifier<ResetForPoolCodeFixProvider>.VerifyAnalyzerWithoutAssembliesAsync(
            source,
            assemblyName,
            static name => name is "Nalix.Codec" or "Nalix.Runtime" or "Nalix.SDK" or "Nalix.Hosting",
            expectedIds);

    /// <summary>A project that references no Nalix assembly at all.</summary>
    public static Task AssertDiagnosticIdsWithoutNalixAsync(string source, params string[] expectedIds)
        => Verifier<ResetForPoolCodeFixProvider>.VerifyAnalyzerWithoutAssembliesAsync(
            source,
            "TestProject",
            static name => name.StartsWith("Nalix.", System.StringComparison.Ordinal),
            expectedIds);

    public static Task AssertCodeFixAsync<TCodeFix>(
        string source,
        string expectedFixedSource,
        string diagnosticId,
        int actionIndex = 0)
        where TCodeFix : CodeFixProvider, new()
        => Verifier<TCodeFix>.VerifyCodeFixAsync(source, expectedFixedSource, diagnosticId, actionIndex);
}















