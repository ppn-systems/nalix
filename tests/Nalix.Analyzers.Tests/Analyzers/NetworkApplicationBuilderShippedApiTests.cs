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

    private const string Configured =
        ".UseBufferPoolManager(new BufferPoolManager()).UseConnectionHub(new ConnectionHub()).MapTcp<DefaultProtocol>().Bind()";

    private const string Create = "NetworkApplication.CreateBuilder()";

    public static TheoryData<string> VisibleConfiguredSetups => new()
    {
        // Configured in the initializer of a local and built later.
        $"var builder = {Create}{Configured}; builder.Build();",
        $"var builder = {Create}; if (flag) {{ builder{Configured}; }} builder.Build();",
        $"var builder = {Create}; _ = builder{Configured}; builder.Build();",
        $"var binding = {Create}.UseBufferPoolManager(new BufferPoolManager()).UseConnectionHub(new ConnectionHub()).MapTcp<DefaultProtocol>(); binding.Bind().Build();",
        $"Action run = () => {{ var builder = {Create}; builder{Configured}; builder.Build(); }};"
    };

    public static TheoryData<string> PartlyHiddenSetups => new()
    {
        "_field.Build();",
        "this.Property.Build();",
        "parameter.Build();",
        "Factory().Build();",
        $"{Create}.UseSessions().Build();",
        $"var builder = {Create}.UseSessions(); builder.Build();",
        $"var builder = {Create}; builder.UseSessions(); builder.Build();",
        $"var builder = {Create}; Setup(builder); builder.Build();",
        $"var builder = {Create}; Setup(builder.UseLogger(null!)); builder.Build();",
        $"var builder = {Create}; Action run = () => builder{Configured}; run(); builder.Build();",
        $"var builder = {Create}; void Run() => builder{Configured}; Run(); builder.Build();",
        $"var builder = {Create}; Action run = () => builder.Build();",
        $"var builder = {Create}; builder = Factory(); builder.Build();",
        $"var builder = {Create}; Replace(ref builder); builder.Build();",
        $"var builder = {Create}; Make(out builder); builder.Build();",
        $"var builder = {Create}; _field = builder; builder.Build();",
        $"var builder = {Create}; _field = builder.UseLogger(null!); builder.Build();",
        $"var builder = {Create}; var alias = builder.UseLogger(null!); alias{Configured}; builder.Build();",
        $"var builder = {Create}; Func<object> build = builder.Build; builder.Build();",
        $"var first = {Create}; var second = first.UseLogger(null!); second.Build();",
        $"NetworkApplicationBuilder builder; builder = {Create}; builder.Build();",
        $"var builder = {Create}; builder.Build(); Setup(builder);"
    };

    [Theory]
    [MemberData(nameof(VisibleConfiguredSetups))]
    public async Task Analyze_ConfigurationVisibleAndComplete_ReportsNoDiagnostic(string body)
        => Assert.Empty(await GetDiagnosticIdsAsync(InMethod(body)));

    [Theory]
    [MemberData(nameof(PartlyHiddenSetups))]
    public async Task Analyze_ConfigurationNotFullyVisible_ReportsNoDiagnostic(string body)
        => Assert.Empty(await GetDiagnosticIdsAsync(InMethod(body)));

    [Theory]
    [InlineData("NetworkApplication.CreateBuilder().Build();")]
    [InlineData("var builder = NetworkApplication.CreateBuilder(); builder.Build();")]
    [InlineData("var builder = NetworkApplication.CreateBuilder(); builder.UseLogger(null!); var app = builder.Build();")]
    public async Task Analyze_VisibleBareBuilder_ReportsNalix040Nalix041Nalix044(string body)
        => Assert.Equal(["NALIX040", "NALIX041", "NALIX044"], await GetDiagnosticIdsAsync(InMethod(body)));

    [Fact]
    public async Task Analyze_LocalInitializerConfiguringOnlyHub_ReportsNalix040Nalix044()
    {
        const string body = "var builder = NetworkApplication.CreateBuilder().UseConnectionHub(new ConnectionHub()); builder.Build();";

        Assert.Equal(["NALIX040", "NALIX044"], await GetDiagnosticIdsAsync(InMethod(body)));
    }

    [Theory]
    [InlineData("public sealed class Host { public Host() { var builder = NetworkApplication.CreateBuilder(); builder.Build(); } }")]
    [InlineData("public sealed class Host { public object Value { get { var builder = NetworkApplication.CreateBuilder(); return builder.Build(); } } }")]
    [InlineData("var builder = NetworkApplication.CreateBuilder(); builder.Build();")]
    public async Task Analyze_BareBuilderOutsideMethodBody_ReportsNalix040Nalix041Nalix044(string declaration)
    {
        string source = "using Nalix.Hosting;\n" + declaration;
        OutputKind kind = declaration.StartsWith("var ", StringComparison.Ordinal)
            ? OutputKind.ConsoleApplication
            : OutputKind.DynamicallyLinkedLibrary;

        Assert.Equal(["NALIX040", "NALIX041", "NALIX044"], await GetDiagnosticIdsAsync(source, kind));
    }

    [Theory]
    [InlineData(".MapWebSocket<DefaultProtocol>().Bind()")]
    [InlineData(".AddListener(() => null!)")]
    [InlineData(".MapWebSocket<DefaultProtocol>().Bind().MapDatagram<DefaultProtocol>().Bind()")]
    [InlineData(".AddListener(() => null!).MapDatagram<DefaultProtocol>().Bind()")]
    public async Task Analyze_ListenerWithoutMapTcp_ReportsNeitherNalix044NorNalix045(string listener)
    {
        string body = $"{Create}{listener}.Build();";

        Assert.Equal(["NALIX040", "NALIX041"], await GetDiagnosticIdsAsync(InMethod(body)));
    }

    [Fact]
    public async Task Analyze_MapDatagramAlone_ReportsNalix044Nalix045()
    {
        const string body = "NetworkApplication.CreateBuilder().MapDatagram<DefaultProtocol>().Bind().Build();";

        Assert.Equal(["NALIX040", "NALIX041", "NALIX044", "NALIX045"], await GetDiagnosticIdsAsync(InMethod(body)));
    }

    private static string InMethod(string body) => $$"""
        using System;
        using Nalix.Framework.Memory.Buffers;
        using Nalix.Hosting;
        using Nalix.Hosting.Protocols;
        using Nalix.Network.Connections;

        public sealed class Demo
        {
            private INetworkApplicationBuilder _field = null!;

            private INetworkApplicationBuilder Property { get; } = null!;

            public void Run(INetworkApplicationBuilder parameter, bool flag)
            {
                {{body}}
            }

            private static NetworkApplicationBuilder Factory() => null!;

            private static void Setup(INetworkApplicationBuilder builder) { }

            private static void Replace(ref NetworkApplicationBuilder builder) { }

            private static void Make(out NetworkApplicationBuilder builder) => builder = null!;
        }
        """;

    private static async Task<string[]> GetDiagnosticIdsAsync(
        string source,
        OutputKind outputKind = OutputKind.DynamicallyLinkedLibrary)
    {
        SyntaxTree tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview), path: "Test0.cs");
        CSharpCompilation compilation = CSharpCompilation.Create(
            "ShippedApiTestProject",
            [tree],
            GetShippedReferences(),
            new CSharpCompilationOptions(outputKind, nullableContextOptions: NullableContextOptions.Enable));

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
