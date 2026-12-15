// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Nalix.Analyzers.Analyzers;
using Xunit;

namespace Nalix.Analyzers.Tests.Analyzers;

/// <summary>
/// Runs the hosting rules against the shipped Nalix.Hosting assembly instead of the test prelude, whose stub
/// builder returns the concrete class from every fluent method. The shipped builder returns
/// <c>INetworkApplicationBuilder</c>, so a chained <c>Build()</c> binds to the interface.
/// </summary>
public sealed class NetworkApplicationBuilderShippedApiTests
{
    [Fact]
    public async Task Analyze_FluentChainWithoutRecommendedSetup_ReportsNalix040Nalix041Nalix044()
    {
        const string source = """
namespace Demo;
using Nalix.Hosting;

public static class Setup
{
    public static NetworkApplication Configure()
        => NetworkApplication.CreateBuilder()
            .UseLogger(Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance)
            .Build();
}
""";

        Assert.Equal(["NALIX040", "NALIX041", "NALIX044"], await GetDiagnosticIdsAsync(source));
    }

    [Fact]
    public async Task Analyze_FluentChainMappingAbstractHandler_ReportsNalix042()
    {
        const string source = """
namespace Demo;
using Nalix.Framework.Memory.Buffers;
using Nalix.Hosting;
using Nalix.Hosting.Protocols;
using Nalix.Network.Connections;

public abstract class AbstractHandlers
{
}

public static class Setup
{
    public static NetworkApplication Configure()
        => NetworkApplication.CreateBuilder()
            .UseBufferPoolManager(new BufferPoolManager())
            .UseConnectionHub(new ConnectionHub())
            .MapHandlers<AbstractHandlers>()
            .MapTcp<DefaultProtocol>().Bind()
            .Build();
}
""";

        Assert.Equal(["NALIX042"], await GetDiagnosticIdsAsync(source));
    }

    [Fact]
    public async Task Analyze_FluentChainBoundWithMapTcp_ReportsNoDiagnostic()
    {
        const string source = """
namespace Demo;
using Nalix.Framework.Memory.Buffers;
using Nalix.Hosting;
using Nalix.Hosting.Protocols;
using Nalix.Network.Connections;

public static class Setup
{
    public static NetworkApplication Configure()
        => NetworkApplication.CreateBuilder()
            .UseBufferPoolManager(new BufferPoolManager())
            .UseConnectionHub(new ConnectionHub())
            .MapTcp<DefaultProtocol>().OnPort(57206).Bind()
            .MapDatagram<DefaultProtocol>().Bind()
            .Build();
}
""";

        Assert.Empty(await GetDiagnosticIdsAsync(source));
    }

    [Fact]
    public async Task Analyze_LocalBuilderBoundWithMapTcp_ReportsNoDiagnostic()
    {
        const string source = """
namespace Demo;
using Nalix.Framework.Memory.Buffers;
using Nalix.Hosting;
using Nalix.Hosting.Protocols;
using Nalix.Network.Connections;

public static class Setup
{
    public static NetworkApplication Configure()
    {
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        _ = builder.UseBufferPoolManager(new BufferPoolManager());
        _ = builder.UseConnectionHub(new ConnectionHub());
        _ = builder.MapTcp<DefaultProtocol>().Bind();
        return builder.Build();
    }
}
""";

        Assert.Empty(await GetDiagnosticIdsAsync(source));
    }

    [Fact]
    public async Task Analyze_RateLimitedHandlerWithFluentHostWithoutMiddleware_ReportsNalix114()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Framework.Memory.Buffers;
using Nalix.Hosting;
using Nalix.Hosting.Protocols;
using Nalix.Network.Connections;

[PacketHandler]
public sealed class Handlers
{
    [PacketOpcode(0x1001)]
    [PacketPermission]
    [PacketRateLimit(10)]
    public static System.Threading.Tasks.Task Handle(IPacketContext<IPacket> context) => System.Threading.Tasks.Task.CompletedTask;
}

public static class Setup
{
    public static NetworkApplication Configure()
        => NetworkApplication.CreateBuilder()
            .UseBufferPoolManager(new BufferPoolManager())
            .UseConnectionHub(new ConnectionHub())
            .MapHandlers<Handlers>()
            .MapTcp<DefaultProtocol>().Bind()
            .Build();
}
""";

        Assert.Equal(["NALIX114"], await GetDiagnosticIdsAsync(source));
    }

    private static async Task<string[]> GetDiagnosticIdsAsync(string source)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview), path: "Test0.cs");
        CSharpCompilation compilation = CSharpCompilation.Create(
            "ShippedApiTestProject",
            [tree],
            GetShippedReferences(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        // A compile error would leave the chain unbound and make an empty result meaningless.
        Diagnostic[] errors = [.. compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)];
        Assert.True(errors.Length == 0, string.Join(System.Environment.NewLine, errors.Select(e => e.ToString())));

        ImmutableArray<Diagnostic> diagnostics = await compilation
            .WithAnalyzers([new NalixUsageAnalyzer()])
            .GetAnalyzerDiagnosticsAsync()
            .ConfigureAwait(false);

        return [.. diagnostics
            .Where(d => d.Location.SourceTree?.FilePath == "Test0.cs")
            .Select(d => d.Id)
            .OrderBy(id => id, StringComparer.Ordinal)];
    }

    private static IEnumerable<MetadataReference> GetShippedReferences()
    {
        // The test host's platform list carries the framework and every assembly the test project references,
        // including the shipped Nalix assemblies built from src/.
        string[] platform = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator);
        return platform
            .Where(path => !Path.GetFileName(path).StartsWith("Nalix.Analyzers", StringComparison.Ordinal))
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path));
    }
}
