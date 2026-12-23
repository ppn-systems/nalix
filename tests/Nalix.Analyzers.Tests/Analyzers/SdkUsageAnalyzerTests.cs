// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Threading.Tasks;
using Nalix.Analyzers.Tests.TestSupport;
using Xunit;

namespace Nalix.Analyzers.Tests.Analyzers;

public sealed class SdkUsageAnalyzerTests
{
    private const string PacketTypes = """
public sealed class PingPacket : PacketBase<PingPacket>, IPacketStaticOpcode
{
    public static ushort StaticOpCode => 9001;

    public static new PingPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<PingPacket>.Deserialize(buffer);
}

[PacketIdempotent]
public sealed class ReadPacket : PacketBase<ReadPacket>, IPacketStaticOpcode
{
    public static ushort StaticOpCode => 9002;

    public static new ReadPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<ReadPacket>.Deserialize(buffer);
}

public sealed class DerivedReadPacket : PacketBase<DerivedReadPacket>, IPacketStaticOpcode
{
    public static ushort StaticOpCode => 9003;

    public static new DerivedReadPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<DerivedReadPacket>.Deserialize(buffer);
}
""";

    private static string Source(string body) => $$"""
namespace Demo;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;

{{PacketTypes}}

public static class Usage
{
    public static async Task Run(IClientConnection client, PingPacket ping, ReadPacket read, IPacket anyPacket)
    {
        {{body}}
    }
}
""";

    // ─── NALIX115 ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("_ = await client.RequestAsync<PingPacket>(ping, RequestOptions.Default.WithRetry(2));")]
    [InlineData("_ = await client.RequestAsync<PingPacket>(ping, new RequestOptions { RetryCount = 3 });")]
    [InlineData("_ = await client.RequestAsync<PingPacket>(ping, RequestOptions.Default.WithTimeout(1000).WithRetry(1));")]
    public async Task Analyze_RetryOnNonIdempotentPacket_ReportsNalix115(string call)
    {
        await AnalyzerTestHarness.AssertDiagnosticIdsAsync([Source(call), PolicyTestSources.Stubs], "NALIX115");
    }

    [Theory]
    [InlineData("_ = await client.RequestAsync<ReadPacket>(read, RequestOptions.Default.WithRetry(2));")]
    [InlineData("_ = await client.RequestAsync<PingPacket>(ping, RequestOptions.Default.WithRetry(0));")]
    [InlineData("_ = await client.RequestAsync<PingPacket>(ping, RequestOptions.Default);")]
    [InlineData("_ = await client.RequestAsync<PingPacket>(ping);")]
    [InlineData("_ = await client.RequestAsync<PingPacket>(ping, null);")]
    [InlineData("_ = await client.RequestAsync<PingPacket>(anyPacket, RequestOptions.Default.WithRetry(2));")]
    public async Task Analyze_RequestWithoutRiskyRetry_ReportsNoDiagnostic(string call)
    {
        await AnalyzerTestHarness.AssertDiagnosticIdsAsync([Source(call), PolicyTestSources.Stubs]);
    }

    [Fact]
    public async Task Analyze_RetryWithNonConstantCount_ReportsNoDiagnostic()
    {
        const string body = """
        int retries = System.Environment.TickCount;
        _ = await client.RequestAsync<PingPacket>(ping, RequestOptions.Default.WithRetry(retries));
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsAsync([Source(body), PolicyTestSources.Stubs]);
    }

    [Fact]
    public async Task Analyze_IdempotentAttributeIsNotInherited_ReportsNalix115ForDerivedPacket()
    {
        const string body = """
        DerivedReadPacket derived = default!;
        _ = await client.RequestAsync<DerivedReadPacket>(derived, RequestOptions.Default.WithRetry(2));
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsAsync([Source(body), PolicyTestSources.Stubs], "NALIX115");
    }

    [Theory]
    [InlineData("_ = await client.TryRequestAsync<PingPacket>(ping, RequestOptions.Default.WithRetry(2));")]
    [InlineData("_ = await client.TryRequestAsync<PingPacket>(ping, new RequestOptions { RetryCount = 3 });")]
    [InlineData("_ = await client.TryRequestAsync<PingPacket>(options: RequestOptions.Default.WithRetry(2), request: ping);")]
    [InlineData("_ = await client.TryRequestAsync<PingPacket>(ping, RequestOptions.Default.WithRetry(2).WithRetryOnRejection());")]
    [InlineData("_ = await client.RequestAsync<PingPacket>(ping, new RequestOptions { RetryCount = 2, RetryOnRejection = true });")]
    public async Task Analyze_TryRequestOrRejectionRetryOnNonIdempotentPacket_ReportsNalix115(string call)
    {
        await AnalyzerTestHarness.AssertDiagnosticIdsAsync([Source(call), PolicyTestSources.Stubs], "NALIX115");
    }

    [Theory]
    [InlineData("RequestAsync")]
    [InlineData("TryRequestAsync")]
    public async Task Analyze_RetryOnUnreadableOptions_ReportsNalix115(string method)
    {
        string body = $"""
        RequestOptions options = RequestOptions.Default;
        _ = await client.{method}<PingPacket>(ping, options.WithTimeout(0).WithRetry(2));
""";

        // NALIX057 stays silent: the options may already retry on rejection.
        await AnalyzerTestHarness.AssertDiagnosticIdsAsync([Source(body), PolicyTestSources.Stubs], "NALIX115");
    }

    [Theory]
    [InlineData("_ = await client.TryRequestAsync<ReadPacket>(read, RequestOptions.Default.WithRetry(2));")]
    [InlineData("_ = await client.TryRequestAsync<PingPacket>(ping, RequestOptions.Default.WithRetry(0));")]
    [InlineData("_ = await client.TryRequestAsync<PingPacket>(ping);")]
    [InlineData("_ = await client.TryRequestAsync<PingPacket>(anyPacket, RequestOptions.Default.WithRetry(2));")]
    public async Task Analyze_TryRequestWithoutRiskyRetry_ReportsNoDiagnostic(string call)
    {
        await AnalyzerTestHarness.AssertDiagnosticIdsAsync([Source(call), PolicyTestSources.Stubs]);
    }

    [Theory]
    [InlineData("RequestAsync")]
    [InlineData("TryRequestAsync")]
    public async Task Analyze_RetryOnNonIdempotentPacket_NamesCalledMethodInMessage(string method)
    {
        string call = $"_ = await client.{method}<PingPacket>(ping, RequestOptions.Default.WithRetry(2));";

        string[] messages = await AnalyzerTestHarness.GetDiagnosticMessagesAsync([Source(call), PolicyTestSources.Stubs], "NALIX115");

        string message = Assert.Single(messages);
        Assert.StartsWith($"{method} retries PingPacket up to 2 time(s)", message, System.StringComparison.Ordinal);
    }

    [Fact]
    public async Task Analyze_TryRequestAsyncOnUnrelatedType_ReportsNoDiagnostic()
    {
        const string source = """
namespace Demo;
using System.Threading.Tasks;
using Nalix.SDK.Options;

public sealed class PingPacket
{
}

public static class OtherExtensions
{
    public static Task TryRequestAsync<T>(this object client, T request, RequestOptions options) => Task.CompletedTask;
}

public static class Usage
{
    public static Task Run(object client, PingPacket ping)
        => client.TryRequestAsync(ping, new RequestOptions { TimeoutMs = 0, RetryCount = 2 });
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsAsync([source, PolicyTestSources.Stubs]);
    }

    [Fact]
    public async Task Analyze_RealTryRequestAsyncRetryOnNonIdempotentPacket_ReportsNalix115()
    {
        const string source = """
namespace Demo;
using System;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Codec.DataFrames;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;

public sealed class PingPacket : PacketBase<PingPacket>, IPacketStaticOpcode
{
    public override int Length => 0;

    public static ushort StaticOpCode => 9001;

    public static new PingPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<PingPacket>.Deserialize(buffer);
}

public static class Usage
{
    public static async Task Run(ITransportSession client, PingPacket ping)
        => _ = await client.TryRequestAsync<PingPacket>(ping, RequestOptions.Default.WithRetry(2).WithRetryOnRejection());
}
""";

        await AnalyzerTestHarness.AssertRealApiDiagnosticIdsAsync(source, "NALIX115");
    }

    // ─── NALIX116 ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("client.On<PingPacket>(p => { });")]
    [InlineData("_ = client.On<PingPacket>(p => { });")]
    [InlineData("client.OnExact<PingPacket>(p => { });")]
    [InlineData("client.SubscribeTemp<PingPacket>(p => { });")]
    [InlineData("_ = client.SubscribeTemp<PingPacket>(p => { });")]
    public async Task Analyze_DiscardedSubscription_ReportsNalix116(string call)
    {
        await AnalyzerTestHarness.AssertDiagnosticIdsAsync([Source(call + "\n        await Task.CompletedTask;"), PolicyTestSources.Stubs], "NALIX116");
    }

    [Theory]
    [InlineData("using IDisposable subscription = client.On<PingPacket>(p => { });")]
    [InlineData("IDisposable subscription = client.On<PingPacket>(p => { }); subscription.Dispose();")]
    [InlineData("var subscription = client.OnExact<PingPacket>(p => { }); _ = subscription;")]
    [InlineData("client.On<PingPacket>(p => { }).Dispose();")]
    [InlineData("using (client.SubscribeTemp<PingPacket>(p => { })) { }")]
    public async Task Analyze_RetainedSubscription_ReportsNoDiagnostic(string call)
    {
        await AnalyzerTestHarness.AssertDiagnosticIdsAsync([Source(call + "\n        await Task.CompletedTask;"), PolicyTestSources.Stubs]);
    }

    [Fact]
    public async Task Analyze_OneShotSubscriptionDiscarded_ReportsNoDiagnostic()
    {
        // OnOnce removes itself after the first matching packet, so dropping the handle is by design.
        const string body = """
#pragma warning disable CS0618
        client.OnOnce<PingPacket>(p => true, p => { });
#pragma warning restore CS0618
        await Task.CompletedTask;
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsAsync([Source(body), PolicyTestSources.Stubs]);
    }

    [Fact]
    public async Task Analyze_UnrelatedMethodNamedOn_ReportsNoDiagnostic()
    {
        const string source = """
namespace Demo;

public sealed class Bus
{
    public IDisposable On(Action handler) => new Handle();

    private sealed class Handle : IDisposable
    {
        public void Dispose() { }
    }
}

public static class Usage
{
    public static void Run(Bus bus) => bus.On(() => { });
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsAsync([source, PolicyTestSources.Stubs]);
    }

    // ─── NALIX100 ────────────────────────────────────────────────────────────

    [Fact]
    public async Task Analyze_RpcServiceSupportedReturnTypes_ReportsNoNalix100()
    {
        const string source = """
namespace Nalix.Abstractions.Networking.Rpc
{
    using System;

    [AttributeUsage(AttributeTargets.Interface)]
    public sealed class RpcServiceAttribute : Attribute { }
}

namespace Nalix.SDK.Transport.Rpc
{
    public readonly struct RpcCall<T> { }
    public readonly struct RpcStream<T> { }
}

namespace Demo
{
    using System.Threading.Tasks;
    using Nalix.Abstractions.Networking.Packets;
    using Nalix.Abstractions.Networking.Rpc;
    using Nalix.SDK.Transport.Rpc;

    public sealed class ReqPacket : IPacket { }
    public sealed class RespPacket : IPacket { }

    [RpcService]
    public interface IValidRpc
    {
        Task NotifyAsync(ReqPacket req);
        Task<RespPacket> QueryTaskAsync(ReqPacket req);
        ValueTask NotifyFastAsync(ReqPacket req);
        ValueTask<RespPacket> QueryFastAsync(ReqPacket req);
        RpcCall<RespPacket> CallAsync(ReqPacket req);
        RpcStream<RespPacket> StreamAsync(ReqPacket req);
    }
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsAsync(source);
    }

    [Theory]
    [InlineData("void Ping(ReqPacket req);")]
    [InlineData("int Count(ReqPacket req);")]
    [InlineData("string Name(ReqPacket req);")]
    public async Task Analyze_RpcServiceUnsupportedReturnType_ReportsNalix100(string signature)
    {
        string source = $$"""
namespace Nalix.Abstractions.Networking.Rpc
{
    using System;

    [AttributeUsage(AttributeTargets.Interface)]
    public sealed class RpcServiceAttribute : Attribute { }
}

namespace Nalix.SDK.Transport.Rpc
{
    public readonly struct RpcCall<T> { }
    public readonly struct RpcStream<T> { }
}

namespace Demo
{
    using Nalix.Abstractions.Networking.Packets;
    using Nalix.Abstractions.Networking.Rpc;
    using Nalix.SDK.Transport.Rpc;

    public sealed class ReqPacket : IPacket { }

    [RpcService]
    public interface IInvalidRpc
    {
        {{signature}}
    }
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsAsync(source, "NALIX100");
    }
}
