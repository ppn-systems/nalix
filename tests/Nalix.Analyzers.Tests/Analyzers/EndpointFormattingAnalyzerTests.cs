// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Serialization;
using Nalix.Analyzers.CodeFixes;
using Nalix.Analyzers.Tests.TestSupport;
using Xunit;
using System.Threading.Tasks;

namespace Nalix.Analyzers.Tests.Analyzers;

public sealed class EndpointFormattingAnalyzerTests
{
    [Fact]
    public async Task Analyze_IPAddressToStringInCoreAssembly_ReportsNalix072()
    {
        const string source = """
namespace Nalix.Network.Internal;

public static class EndpointHelper
{
    public static string Format(System.Net.IPAddress addr)
    {
        return addr.ToString();
    }
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsInAssemblyAsync(source, "Nalix.Network", "NALIX072");
    }

    [Fact]
    public async Task Analyze_NetworkEndpointAddressInCoreAssembly_ReportsNalix072()
    {
        const string source = """
namespace Nalix.Network.Internal;

using Nalix.Abstractions.Networking;

public static class EndpointHelper
{
    public static string GetAddress(INetworkEndpoint ep)
    {
        return ep.Address;
    }
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsInAssemblyAsync(source, "Nalix.Network", "NALIX072");
    }

    [Fact]
    public async Task Analyze_NetworkEndpointAddressInsideTryFormat_ReportsNalix072()
    {
        const string source = """
namespace Nalix.Network.Internal;

using Nalix.Abstractions.Networking;

public static class EndpointHelper
{
    public static bool FormatEndpoint(INetworkEndpoint ep, System.Span<char> dest)
    {
        return TryFormatAddress(ep, dest);
    }

    private static bool TryFormatAddress(INetworkEndpoint ep, System.Span<char> dest)
    {
        string addr = ep.Address;
        return addr.AsSpan().TryCopyTo(dest);
    }
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsInAssemblyAsync(source, "Nalix.Network", "NALIX072");
    }

    [Fact]
    public async Task Analyze_IPAddressInNonCoreAssembly_ReportsNoDiagnostic()
    {
        const string source = """
namespace MyApp.Network;

public static class EndpointHelper
{
    public static string Format(System.Net.IPAddress addr)
    {
        return addr.ToString();
    }
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsInAssemblyAsync(source, "MyApp");
    }

    [Fact]
    public async Task Analyze_IPAddressInTestAssembly_ReportsNoDiagnostic()
    {
        const string source = """
namespace Nalix.Network.Tests;

public static class EndpointHelper
{
    public static string Format(System.Net.IPAddress addr)
    {
        return addr.ToString();
    }
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsInAssemblyAsync(source, "Nalix.Tests");
    }

    [Fact]
    public async Task Analyze_UnrelatedToStringInCoreAssembly_ReportsNoDiagnostic()
    {
        const string source = """
namespace Nalix.Network.Internal;

public static class Helper
{
    public static string Format(int value)
    {
        return value.ToString();
    }
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsInAssemblyAsync(source, "Nalix.Network");
    }

    [Fact]
    public async Task Analyze_IPAddressInterpolationInCoreAssembly_ReportsNalix072()
    {
        const string source = """
namespace Nalix.Network.Internal;

public static class EndpointHelper
{
    public static string Format(System.Net.IPAddress addr)
    {
        return $"address={addr}";
    }
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsInAssemblyAsync(source, "Nalix.Network");
    }

    [Theory]
    [InlineData("if (DiagnosticsEvents.Source.IsEnabled(\"test\")) { USE }")]
    [InlineData("bool enabled = DiagnosticsEvents.Source.IsEnabled(\"test\"); if (enabled) { USE }")]
    [InlineData("bool enabled = other && DiagnosticsEvents.Source.IsEnabled(\"test\"); if (enabled) { USE }")]
    public async Task Analyze_EndpointFormattingBehindGuard_ReportsNoDiagnostic(string body)
    {
        await AnalyzerTestHarness.AssertDiagnosticIdsInAssemblyAsync(GuardSource(body), "Nalix.Network");
    }

    [Theory]
    [InlineData("USE")]
    [InlineData("bool enabled = DiagnosticsEvents.Source.IsEnabled(\"test\"); enabled = other; if (enabled) { USE }")]
    public async Task Analyze_EndpointFormattingWithoutGuard_ReportsNalix072(string body)
    {
        await AnalyzerTestHarness.AssertDiagnosticIdsInAssemblyAsync(GuardSource(body), "Nalix.Network", "NALIX072", "NALIX072");
    }

    [Theory]
    [InlineData("public string Address => _ip.ToString();")]
    [InlineData("public string Address { get { return _ip.ToString() + _inner.Address; } }")]
    [InlineData("public string Address => \"\"; public bool TryFormatAddress(System.Span<char> d, out int n) { n = 0; return _inner.Address.Length + _ip.ToString().Length == 0; }")]
    [InlineData("string INetworkEndpoint.Address => _ip.ToString();")]
    public async Task Analyze_EndpointImplementationMember_ReportsNoDiagnostic(string members)
    {
        await AnalyzerTestHarness.AssertDiagnosticIdsInAssemblyAsync(ImplementationSource(members), "Nalix.Network");
    }

    [Theory]
    [InlineData("public string Address => \"\"; public override string ToString() => _inner.Address;")]
    [InlineData("public string Address => \"\"; public bool Matches(INetworkEndpoint o) => o.Address == \"\";")]
    [InlineData("public string Address => \"\"; public bool TryFormatAddress(string other) => _inner.Address == other;")]
    public async Task Analyze_EndpointImplementationOtherMember_ReportsNalix072(string members)
    {
        await AnalyzerTestHarness.AssertDiagnosticIdsInAssemblyAsync(ImplementationSource(members), "Nalix.Network", "NALIX072");
    }

    private static string GuardSource(string body) => $$"""
namespace Nalix.Network.Internal;

using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Networking;

public static class LogHelper
{
    public static void Log(INetworkEndpoint ep, System.Net.IPAddress ip, bool other)
    {
        {{body.Replace("USE", "string a = ep.Address; string b = ip.ToString();", System.StringComparison.Ordinal)}}
    }
}
""";

    private static string ImplementationSource(string members) => $$"""
namespace Nalix.Network.Internal;

using Nalix.Abstractions.Networking;

public sealed class Endpoint : INetworkEndpoint
{
    private readonly System.Net.IPAddress _ip = System.Net.IPAddress.Loopback;
    private readonly INetworkEndpoint _inner = null!;

    public int Port => 0;
    public bool HasPort => false;
    public bool IsIPv6 => false;

    {{members}}
}
""";
}
