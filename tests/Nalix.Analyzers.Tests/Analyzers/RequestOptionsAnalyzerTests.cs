// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Serialization;
using Nalix.Analyzers.CodeFixes;
using Nalix.Analyzers.Tests.TestSupport;
using Xunit;
using System.Threading.Tasks;

namespace Nalix.Analyzers.Tests.Analyzers;

public sealed class RequestOptionsAnalyzerTests
{
    [Fact]
    public async Task Analyze_RequestOptionsWithNegativeRetry_ReportsNalix027()
    {
        const string source = """
namespace Demo;
using Nalix.SDK.Options;

public static class RequestOptionUsage
{
    public static void Build()
    {
        _ = RequestOptions.Default.WithRetry(-1);
    }
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsAsync(source, "NALIX027");
    }

    [Fact]
    public async Task Analyze_RequestOptionsWithNegativeTimeout_ReportsNalix028()
    {
        const string source = """
namespace Demo;
using Nalix.SDK.Options;

public static class RequestOptionUsage
{
    public static void Build()
    {
        _ = RequestOptions.Default.WithTimeout(-10);
    }
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsAsync(source, "NALIX028");
    }

    [Fact]
    public async Task Analyze_RequestAsyncInfiniteTimeoutWithRetry_ReportsNalix057()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Codec.DataFrames;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;

[PacketIdempotent]
public sealed class DemoPacket : PacketBase<DemoPacket>, IPacketStaticOpcode
{
    public static ushort StaticOpCode => 9999;

    public static new DemoPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<DemoPacket>.Deserialize(buffer);
}

public static class RequestUsage
{
    public static void Call(IClientConnection client, DemoPacket packet)
    {
        _ = client.RequestAsync<DemoPacket>(
            packet,
            RequestOptions.Default
                .WithTimeout(0)
                .WithRetry(2));
    }
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsAsync(source, "NALIX057");
    }

    // [PacketIdempotent] keeps NALIX115 out of the NALIX057 cases.
    private static string RetrySource(string method, string arguments) => $$"""
namespace Demo;
using System;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Codec.DataFrames;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;

[PacketIdempotent]
public sealed class DemoPacket : PacketBase<DemoPacket>, IPacketStaticOpcode
{
    public static ushort StaticOpCode => 9999;

    public static new DemoPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<DemoPacket>.Deserialize(buffer);
}

public static class RequestUsage
{
    private static readonly RequestOptions s_options = RequestOptions.Default;

    public static void Call(IClientConnection client, DemoPacket packet, bool flag, RequestOptions parameter)
    {
        RequestOptions local = RequestOptions.Default;
        _ = client.{{method}}<DemoPacket>({{arguments}});
    }
}
""";

    [Theory]
    [InlineData("packet, new RequestOptions { TimeoutMs = 0, RetryCount = 2 }")]
    [InlineData("packet, RequestOptions.Default.WithTimeout(0).WithRetry(2)")]
    [InlineData("options: RequestOptions.Default.WithTimeout(0).WithRetry(2), request: packet")]
    [InlineData("packet, RequestOptions.Default.WithTimeout(0).WithRetry(2).WithDeadline(1000)")]
    public async Task Analyze_TryRequestAsyncInfiniteTimeoutWithRetry_ReportsNalix057(string arguments)
    {
        await AnalyzerTestHarness.AssertDiagnosticIdsAsync(RetrySource("TryRequestAsync", arguments), "NALIX057");
    }

    [Theory]
    [InlineData("RequestAsync", "new RequestOptions { TimeoutMs = 0, RetryCount = 2, RetryOnRejection = true }")]
    [InlineData("TryRequestAsync", "new RequestOptions { TimeoutMs = 0, RetryCount = 2, RetryOnRejection = flag }")]
    [InlineData("RequestAsync", "new RequestOptions { RetryOnRejection = true }.WithTimeout(0).WithRetry(2)")]
    [InlineData("RequestAsync", "RequestOptions.Default.WithRetryOnRejection().WithTimeout(0).WithRetry(2)")]
    [InlineData("TryRequestAsync", "RequestOptions.Default.WithTimeout(0).WithRetry(2).WithRetryOnRejection()")]
    [InlineData("RequestAsync", "RequestOptions.Default.WithTimeout(0).WithRetry(2).WithRetryOnRejection(true)")]
    [InlineData("RequestAsync", "RequestOptions.Default.WithRetryOnRejection(flag).WithTimeout(0).WithRetry(2)")]
    [InlineData("TryRequestAsync", "RequestOptions.Default.WithTimeout(0).WithRetry(2).WithRetryOnRejection(enabled: flag)")]
    public async Task Analyze_InfiniteTimeoutWithRejectionRetry_ReportsNoDiagnostic(string method, string options)
    {
        await AnalyzerTestHarness.AssertDiagnosticIdsAsync(RetrySource(method, "packet, " + options));
    }

    [Theory]
    [InlineData("RequestAsync", "parameter")]
    [InlineData("RequestAsync", "s_options")]
    [InlineData("RequestAsync", "local")]
    [InlineData("TryRequestAsync", "parameter")]
    [InlineData("TryRequestAsync", "s_options")]
    [InlineData("TryRequestAsync", "local")]
    public async Task Analyze_InfiniteTimeoutWithRetryOnUnreadableOptions_ReportsNoDiagnostic(string method, string options)
    {
        await AnalyzerTestHarness.AssertDiagnosticIdsAsync(RetrySource(method, $"packet, {options}.WithTimeout(0).WithRetry(2)"));
    }

    [Theory]
    [InlineData("RequestAsync", "parameter.WithRetryOnRejection(false).WithTimeout(0).WithRetry(2)")]
    [InlineData("RequestAsync", "local.WithTimeout(0).WithRetry(2).WithRetryOnRejection(false)")]
    [InlineData("TryRequestAsync", "s_options.WithRetryOnRejection(false).WithTimeout(0).WithRetry(2)")]
    [InlineData("TryRequestAsync", "parameter.WithTimeout(0).WithRetry(2).WithRetryOnRejection(false)")]
    public async Task Analyze_UnreadableOptionsWithRejectionRetryDisabled_ReportsNalix057(string method, string options)
    {
        await AnalyzerTestHarness.AssertDiagnosticIdsAsync(RetrySource(method, "packet, " + options), "NALIX057");
    }

    [Theory]
    [InlineData("new RequestOptions { TimeoutMs = 0, RetryCount = 2, RetryOnRejection = false }")]
    [InlineData("RequestOptions.Default.WithRetryOnRejection(false).WithTimeout(0).WithRetry(2)")]
    [InlineData("RequestOptions.Default.WithTimeout(0).WithRetry(2).WithRetryOnRejection(false)")]
    [InlineData("RequestOptions.Default.WithRetryOnRejection().WithTimeout(0).WithRetry(2).WithRetryOnRejection(false)")]
    public async Task Analyze_InfiniteTimeoutWithRejectionRetryDisabled_ReportsNalix057(string options)
    {
        await AnalyzerTestHarness.AssertDiagnosticIdsAsync(RetrySource("RequestAsync", "packet, " + options), "NALIX057");
    }

    [Theory]
    [InlineData("RequestOptions.Default.WithTimeout(0).WithRetry(2)", "NALIX057")]
    [InlineData("RequestOptions.Default.WithTimeout(0).WithRetry(2).WithRetryOnRejection()", null)]
    public async Task Analyze_RealTryRequestAsyncInfiniteTimeoutWithRetry_ReportsOnlyWithoutRejectionRetry(string options, string? expectedId)
    {
        string source = $$"""
namespace Demo;
using System;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Codec.DataFrames;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;

[PacketIdempotent]
public sealed class DemoPacket : PacketBase<DemoPacket>, IPacketStaticOpcode
{
    public override int Length => 0;

    public static ushort StaticOpCode => 9999;

    public static new DemoPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<DemoPacket>.Deserialize(buffer);
}

public static class RequestUsage
{
    public static async Task Call(ITransportSession client, DemoPacket packet)
        => _ = await client.TryRequestAsync<DemoPacket>(packet, {{options}});
}
""";

        await AnalyzerTestHarness.AssertRealApiDiagnosticIdsAsync(source, expectedId is null ? [] : [expectedId]);
    }

    [Fact]
    public async Task Analyze_RequestAsyncEncryptOnTcpSession_ReportsNoDiagnostic()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Codec.DataFrames;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;

public sealed class DemoPacket : PacketBase<DemoPacket>, IPacketStaticOpcode
{
    public static ushort StaticOpCode => 9999;

    public static new DemoPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<DemoPacket>.Deserialize(buffer);
}

public sealed class DemoTcpSession : TcpSession
{
}

public static class RequestUsage
{
    public static void Call(DemoTcpSession client, DemoPacket packet)
    {
        _ = client.RequestAsync<DemoPacket>(packet, RequestOptions.Default.WithEncrypt(true));
    }
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsAsync(source);
    }

    [Fact]
    public async Task Analyze_WithRetryNegativeValue_ReportsNalix027()
    {
        const string source = """
namespace Demo;
using Nalix.SDK.Options;

public sealed class Example
{
    public void Run()
    {
        _ = RequestOptions.Default.WithRetry(-1);
    }
}
""";

        await Verifier<ConfigurationIgnoreCodeFixProvider>.VerifyAnalyzerAsync(source, "NALIX027");
    }

    [Fact]
    public async Task Analyze_WithTimeoutNegativeValue_ReportsNalix028()
    {
        const string source = """
namespace Demo;
using Nalix.SDK.Options;

public sealed class Example
{
    public void Run()
    {
        _ = RequestOptions.Default.WithTimeout(-500);
    }
}
""";

        await Verifier<ConfigurationIgnoreCodeFixProvider>.VerifyAnalyzerAsync(source, "NALIX028");
    }
}
