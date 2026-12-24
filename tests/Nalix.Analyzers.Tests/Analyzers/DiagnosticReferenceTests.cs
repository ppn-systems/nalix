// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeFixes;
using Nalix.Analyzers.Analyzers;
using Nalix.Analyzers.CodeFixes;
using Nalix.Analyzers.Generators;
using Xunit;

namespace Nalix.Analyzers.Tests.Analyzers;

/// <summary>
/// Keeps <c>docs/analyzers/diagnostics.md</c> in step with the diagnostic descriptors and code fixes.
/// </summary>
public sealed class DiagnosticReferenceTests
{
    private const string ReferencePath = "docs/analyzers/diagnostics.md";
    private const string ReferenceUrl = "https://github.com/ppn-systems/nalix/blob/master/" + ReferencePath;

    private static readonly string[] s_retiredIds = 
        ["NALIX007", "NALIX009", "NALIX018", "NALIX019", "NALIX025", "NALIX026", "NALIX029", "NALIX031", "NALIX043", "NALIX053"];

    private static readonly DiagnosticDescriptor[] s_analyzerDescriptors =
        ReadDescriptors(typeof(NalixUsageAnalyzer).Assembly, "Nalix.Analyzers.Diagnostics.DiagnosticDescriptors");

    private static readonly DiagnosticDescriptor[] s_generatorDescriptors =
        ReadDescriptors(typeof(PacketRegistryGenerator).Assembly, "Nalix.Analyzers.Generators.Internal.GeneratorDiagnosticDescriptors");

    private static IEnumerable<DiagnosticDescriptor> AllDescriptors => s_analyzerDescriptors.Concat(s_generatorDescriptors);

    [Fact]
    public void Reference_LiveDescriptors_HaveExactlyOneMatchingEntry()
    {
        ILookup<string, string> entries = ReadEntries().ToLookup(static e => e.Heading, static e => e.Summary, StringComparer.Ordinal);
        List<string> failures = [];

        foreach (DiagnosticDescriptor descriptor in AllDescriptors)
        {
            string[] summaries = [.. entries[descriptor.Id]];
            if (summaries.Length != 1)
            {
                failures.Add($"{descriptor.Id}: expected one '### {descriptor.Id}' heading, found {summaries.Length}.");
                continue;
            }

            string expected = $"Title: `{descriptor.Title.ToString(CultureInfo.InvariantCulture)}` · " +
                $"Severity: `{descriptor.DefaultSeverity}` · Category: `{descriptor.Category}`";

            if (!string.Equals(summaries[0], expected, StringComparison.Ordinal))
            {
                failures.Add($"{descriptor.Id}: the line below the heading is '{summaries[0]}', expected '{expected}'.");
            }
        }

        AssertNone(failures);
    }

    [Fact]
    public void Reference_Headings_NameOnlyLiveDescriptors()
    {
        HashSet<string> live = [.. AllDescriptors.Select(static d => d.Id)];

        AssertNone([.. ReadEntries()
            .Where(e => !live.Contains(e.Heading))
            .Select(static e => $"{e.Heading}: heading has no live descriptor.")]);
    }

    [Fact]
    public void Reference_RemovedTable_ListsEachRetiredIdOnce()
    {
        string[] listed = [.. File.ReadAllLines(Path.Combine(FindRepositoryRoot(), ReferencePath))
            .SkipWhile(static l => l != "## Removed diagnostics")
            .Skip(1)
            .TakeWhile(static l => !l.StartsWith("## ", StringComparison.Ordinal))
            .Select(static l => Regex.Match(l, @"^\|\s*(NALIX\d+)\s*\|"))
            .Where(static m => m.Success)
            .Select(static m => m.Groups[1].Value)];

        List<string> failures = [.. s_retiredIds
            .Where(id => listed.Count(l => l == id) != 1)
            .Select(id => $"{id}: expected one row in the removed table, found {listed.Count(l => l == id)}.")];

        failures.AddRange(listed
            .Where(static id => !s_retiredIds.Contains(id, StringComparer.Ordinal))
            .Distinct()
            .Select(static id => $"{id}: in the removed table but not a retired ID."));

        AssertNone(failures);
    }

    [Fact]
    public void HelpLinkUri_LiveDescriptors_PointToTheirOwnEntry()
    {
        AssertNone([.. AllDescriptors
            .Where(static d => !string.Equals(d.HelpLinkUri, $"{ReferenceUrl}#{d.Id.ToLowerInvariant()}", StringComparison.Ordinal))
            .Select(static d => $"{d.Id}: help link is '{d.HelpLinkUri}'.")]);
    }

    [Fact]
    public void FixableDiagnosticIds_AllProviders_NameLiveDescriptors()
    {
        HashSet<string> live = [.. s_analyzerDescriptors.Select(static d => d.Id)];
        CodeFixProvider[] providers = [.. typeof(MiddlewareCodeFixProvider).Assembly.GetTypes()
            .Where(static t => !t.IsAbstract && typeof(CodeFixProvider).IsAssignableFrom(t))
            .Select(static t => (CodeFixProvider)Activator.CreateInstance(t)!)];

        Assert.NotEmpty(providers);
        AssertNone([.. providers.SelectMany(p => p.FixableDiagnosticIds
            .Where(id => !live.Contains(id))
            .Select(id => $"{id}: fixed by {p.GetType().Name} but has no live descriptor."))]);
    }

    [Fact]
    public void Descriptors_Ids_AreUniqueAndNeverRetired()
    {
        List<string> failures = [.. AllDescriptors
            .GroupBy(static d => d.Id, StringComparer.Ordinal)
            .Where(static g => g.Count() > 1)
            .Select(static g => $"{g.Key}: declared by {g.Count()} descriptors.")];

        failures.AddRange(AllDescriptors
            .Where(static d => s_retiredIds.Contains(d.Id, StringComparer.Ordinal))
            .Select(static d => $"{d.Id}: retired ID is used again."));

        AssertNone(failures);
    }

    [Fact]
    public void SupportedDiagnostics_AnalyzerDescriptors_AreAllListed()
    {
        HashSet<string> supported = [.. new NalixUsageAnalyzer().SupportedDiagnostics.Select(static d => d.Id)];

        AssertNone([.. s_analyzerDescriptors
            .Where(d => !supported.Contains(d.Id))
            .Select(static d => $"{d.Id}: descriptor is not in SupportedDiagnostics.")]);
    }

    private static void AssertNone(IReadOnlyCollection<string> failures)
        => Assert.True(failures.Count == 0, string.Join(System.Environment.NewLine, failures));

    private static DiagnosticDescriptor[] ReadDescriptors(Assembly assembly, string typeName)
        => [.. assembly.GetType(typeName, throwOnError: true)!
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(static f => f.FieldType == typeof(DiagnosticDescriptor))
            .Select(static f => (DiagnosticDescriptor)f.GetValue(null)!)];

    // An entry is a level-3 heading and the first non-blank line below it.
    private static List<(string Heading, string Summary)> ReadEntries()
    {
        string[] lines = File.ReadAllLines(Path.Combine(FindRepositoryRoot(), ReferencePath));
        List<(string Heading, string Summary)> entries = [];

        for (int i = 0; i < lines.Length; i++)
        {
            Match match = Regex.Match(lines[i], "^### (.*)$");
            if (match.Success)
            {
                string summary = lines.Skip(i + 1).FirstOrDefault(static l => l.Length > 0) ?? string.Empty;
                entries.Add((match.Groups[1].Value, summary));
            }
        }

        return entries;
    }

    private static string FindRepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "src", "Nalix.sln")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException($"No repository root above '{AppContext.BaseDirectory}'.");
    }
}
