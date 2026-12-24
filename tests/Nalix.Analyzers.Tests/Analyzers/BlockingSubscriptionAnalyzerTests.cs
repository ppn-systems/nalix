// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Nalix.Analyzers.Analyzers;
using Xunit;

namespace Nalix.Analyzers.Tests.Analyzers;

/// <summary>NALIX122, checked against the shipped Nalix.SDK assembly.</summary>
public sealed class BlockingSubscriptionAnalyzerTests
{
    private const string Types = """
#nullable enable
#pragma warning disable CS0618
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Networking.Rpc;
using Nalix.Abstractions.Security;
using Nalix.Codec.DataFrames;
using Nalix.SDK.Extensions;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;
using Nalix.SDK.Transport.Rpc;

namespace Demo;

public sealed class Ping : PacketBase<Ping>, IPacketStaticOpcode
{
    public override int Length => 0;

    public static ushort StaticOpCode => 9001;

    public static new Ping Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<Ping>.Deserialize(buffer);
}

public sealed class Item : PacketBase<Item>, IPacketStaticOpcode, IPacketStreamable
{
    public override int Length => 0;

    public bool IsEndOfStream { get; set; }

    public static ushort StaticOpCode => 9002;

    public static new Item Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<Item>.Deserialize(buffer);
}

[RpcService]
public interface IRpc
{
    Task<Ping> QueryAsync(Ping request);

    ValueTask NotifyAsync(Ping request);

    RpcCall<Ping> CallAsync(Ping request);

    ValueTask<Ping> FetchAsync(Ping request);

    Task PublishAsync(Ping request);
}

public interface IPlain
{
    Task<Ping> QueryAsync(Ping request);
}
""";

    private const string Blocking = "client.RequestAsync<Ping>(ping).AsTask().Result";

    private static string InMethod(string body, string members = "") => $$"""
{{Types}}

public static class Usage
{
    {{members}}

    public static void Run(ITransportSession client, Ping ping, IRpc rpc, IPlain plain)
    {
        {{body}}
    }
}
""";

    private static string InCallback(string statement) => InMethod($$"""client.On<Ping>(p => { {{statement}} });""");

    private static string InAsyncCallback(string statements) => InMethod(
        $$"""client.On<Ping>(async p => { {{statements.Replace("BLOCK", Blocking, StringComparison.Ordinal)}} });""",
        """
    private static async IAsyncEnumerable<int> Stream()
    {
        await Task.Yield();
        yield return 0;
    }

    private sealed class Resource : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => default;
    }
""");

    // ─── Blocking forms ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("client.RequestAsync<Ping>(ping).Result")]
    [InlineData("client.RequestAsync<Ping>(ping).AsTask().Result")]
    [InlineData("client.RequestAsync<Ping>(ping).AsTask().Wait()")]
    [InlineData("client.RequestAsync<Ping>(ping).AsTask().Wait(1000)")]
    [InlineData("client.RequestAsync<Ping>(ping).AsTask().Wait(CancellationToken.None)")]
    [InlineData("client.RequestAsync<Ping>(ping).GetAwaiter().GetResult()")]
    [InlineData("client.RequestAsync<Ping>(ping).AsTask().GetAwaiter().GetResult()")]
    [InlineData("client.RequestAsync<Ping>(ping).ConfigureAwait(false).GetAwaiter().GetResult()")]
    [InlineData("client.RequestAsync<Ping>(ping).AsTask().ConfigureAwait(false).GetAwaiter().GetResult()")]
    [InlineData("((Task)client.RequestAsync<Ping>(ping).AsTask()).Wait()")]
    [InlineData("(client.RequestAsync<Ping>(ping).AsTask()).Result")]
    public async Task Analyze_BlockingFormInCallback_ReportsNalix122OnExpression(string expression)
    {
        string statement = expression.EndsWith(".Result", StringComparison.Ordinal) ? $"_ = {expression};" : $"{expression};";

        Assert.Equal([expression], await ReportedAsync(InCallback(statement)));
    }

    [Fact]
    public async Task Analyze_ResultThroughConditionalAccess_ReportsNalix122()
        => Assert.Single(await ReportedAsync(InCallback("client?.HandshakeAsync().AsTask().Wait();")));

    [Fact]
    public async Task Analyze_BlockingInArgumentOfAnotherCall_ReportsNalix122()
        => Assert.Equal([Blocking], await ReportedAsync(InCallback($"if (p != null) {{ Console.WriteLine({Blocking}); }}")));

    // ─── Waits for the peer ──────────────────────────────────────────────────

    [Theory]
    [InlineData("client.RequestAsync<Ping>(ping).AsTask()", "RequestAsync")]
    [InlineData("client.TryRequestAsync<Ping>(ping).AsTask()", "TryRequestAsync")]
    [InlineData("client.RequestWithStreamAsync<Ping, Item>(ping, i => true)", "RequestWithStreamAsync")]
    [InlineData("client.CollectStreamAsync<Item>(() => ping)", "CollectStreamAsync")]
    [InlineData("client.StreamIntoAsync<Item, int>(() => ping, new List<Item>(), i => 0, () => { })", "StreamIntoAsync")]
    [InlineData("client.PingAsync().AsTask()", "PingAsync")]
    [InlineData("client.SyncTimeAsync().AsTask()", "SyncTimeAsync")]
    [InlineData("client.HandshakeAsync().AsTask()", "HandshakeAsync")]
    [InlineData("client.RekeyAsync().AsTask()", "RekeyAsync")]
    [InlineData("client.UpdateCipherAsync(CipherSuiteType.Chacha20Poly1305).AsTask()", "UpdateCipherAsync")]
    [InlineData("client.ResumeSessionAsync().AsTask()", "ResumeSessionAsync")]
    [InlineData("client.ConnectWithResumeAsync().AsTask()", "ConnectWithResumeAsync")]
    [InlineData("client.ConnectWithResumeDetailedAsync().AsTask()", "ConnectWithResumeDetailedAsync")]
    [InlineData("client.AwaitPacketAsync<Ping>(x => true, 100).AsTask()", "AwaitPacketAsync")]
    [InlineData("client.AwaitControlAsync(x => true, 100).AsTask()", "AwaitControlAsync")]
    [InlineData("rpc.QueryAsync(ping)", "QueryAsync")]
    [InlineData("rpc.FetchAsync(ping).AsTask()", "FetchAsync")]
    public async Task Analyze_PeerWaitInCallback_NamesBlockedMethod(string call, string method)
    {
        Diagnostic diagnostic = Assert.Single(await AnalyzeAsync(InCallback($"{call}.Wait();")));

        Assert.Equal(
            $"The subscription callback blocks on '{method}', so the response cannot be read while it blocks; " +
            "use the asynchronous handler overload (On<T>(async p => ...)) and await",
            diagnostic.GetMessage(CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Analyze_GetResultOnRpcCall_ReportsNalix122()
        => Assert.Single(await ReportedAsync(InCallback("_ = rpc.CallAsync(ping).GetAwaiter().GetResult();")));

    // ─── Subscription methods and handler kinds ──────────────────────────────

    [Theory]
    [InlineData("client.On<Ping>(p => { _ = BLOCK; });")]
    [InlineData("client.On<Ping>(p => _ = BLOCK, disposeAfter: false);")]
    [InlineData("client.OnExact<Ping>(p => { _ = BLOCK; });")]
    [InlineData("client.OnOnce<Ping>(p => true, p => { _ = BLOCK; });")]
    [InlineData("client.SubscribeTemp<Ping>(p => { _ = BLOCK; });")]
    [InlineData("client.SubscribeTemp<Ping>(p => true, p => { _ = BLOCK; });")]
    [InlineData("client.SubscribeTemp<Ping>(onDisconnected: e => { }, onMessage: p => { _ = BLOCK; });")]
    [InlineData("client.On(x => true, x => { _ = BLOCK; });")]
    [InlineData("client.On(x => true, async x => { _ = BLOCK; await Task.Yield(); });")]
    [InlineData("((TcpSession)client).SubscribeTemp((s, lease) => { _ = BLOCK; }, (s, e) => { });")]
    [InlineData("TransportSessionSubscriptions.On<Ping>(client, p => { _ = BLOCK; });")]
    [InlineData("client.On<Ping>(delegate (Ping p) { _ = BLOCK; });")]
    [InlineData("client.On<Ping>(new Action<Ping>(p => { _ = BLOCK; }));")]
    [InlineData("client.On<Ping>(p => { _ = BLOCK; return Task.CompletedTask; });")]
    public async Task Analyze_SubscriptionHandlerBlocks_ReportsNalix122(string statement)
        => Assert.Equal([Blocking], await ReportedAsync(InMethod(statement.Replace("BLOCK", Blocking, StringComparison.Ordinal))));

    [Theory]
    [InlineData("static void Handle(Ping p) { _ = s_client.RequestAsync<Ping>(p).Result; } client.On<Ping>(Handle);")]
    [InlineData("void Handle(Ping p) => _ = s_client.RequestAsync<Ping>(p).Result; client.On<Ping>(Handle);")]
    [InlineData("async Task Handle(Ping p) { _ = s_client.RequestAsync<Ping>(p).Result; await Task.Yield(); } client.On<Ping>(Handle);")]
    [InlineData("client.On<Ping>(OnPing);")]
    public async Task Analyze_MethodGroupOrLocalFunctionHandlerBlocks_ReportsNalix122(string body)
    {
        const string members = """
    private static ITransportSession s_client = null!;

    private static void OnPing(Ping p) { _ = s_client.RequestAsync<Ping>(p).Result; }
""";

        // OnPing is reported only when it is passed to a subscription.
        Assert.Equal(["s_client.RequestAsync<Ping>(p).Result"], await ReportedAsync(body.Contains("Handle", StringComparison.Ordinal)
            ? InMethod(body, "private static ITransportSession s_client = null!;")
            : InMethod(body, members)));
    }

    [Fact]
    public async Task Analyze_MethodGroupDeclaredInAnotherFile_ReportsNoDiagnostic()
    {
        const string handlers = """
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;

namespace Demo;

public sealed class Handlers
{
    private ITransportSession _client = null!;

    public void OnPing(Ping p) => _ = _client.RequestAsync<Ping>(p).Result;
}
""";

        string usage = InMethod("client.On<Ping>(new Handlers().OnPing);");

        Assert.Empty(await ReportedAsync(usage, handlers));
    }

    [Fact]
    public async Task Analyze_PartialMethodImplementedInAnotherFile_ReportsNoDiagnostic()
    {
        const string declaration = """
namespace Demo;

public static partial class Handlers
{
    public static partial void OnPing(Ping p);
}
""";
        const string implementation = """
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;

namespace Demo;

public static partial class Handlers
{
    private static ITransportSession s_client = null!;

    public static partial void OnPing(Ping p) => _ = s_client.RequestAsync<Ping>(p).Result;
}
""";

        string usage = InMethod("client.On<Ping>(Handlers.OnPing);");

        Assert.Empty(await ReportedAsync(usage, declaration, implementation));
    }

    [Fact]
    public async Task Analyze_PartialMethodImplementedInTheSameFile_ReportsNalix122()
    {
        const string handlers = """
public static partial class Handlers
{
    private static ITransportSession s_client = null!;

    public static partial void OnPing(Ping p);

    public static partial void OnPing(Ping p) => _ = s_client.RequestAsync<Ping>(p).Result;
}
""";

        Assert.Equal(["s_client.RequestAsync<Ping>(p).Result"], await ReportedAsync(InMethod("client.On<Ping>(Handlers.OnPing);") + handlers));
    }

    [Theory]
    [InlineData("client.On<Ping>(Handle); client.OnExact<Ping>(Handle);")]
    [InlineData("client.On<Ping>(Handle); client.On<Ping>(Handle);")]
    [InlineData("client.On<Ping>(Handle); client.SubscribeTemp<Ping>(Handle);")]
    public async Task Analyze_HandlerUsedByTwoSubscriptions_ReportsOnce(string subscriptions)
    {
        string body = "void Handle(Ping p) => _ = client.RequestAsync<Ping>(p).Result; " + subscriptions;

        Assert.Single(await ReportedAsync(InMethod(body)));
    }

    [Fact]
    public async Task Analyze_VeryDeepExpressionInHandler_ReportsNalix122()
    {
        string chain = string.Join(" + ", Enumerable.Repeat("p.ToString()", 20000));

        Assert.Equal([Blocking], await ReportedAsync(InCallback($"_ = \"a\" + {chain}; _ = {Blocking};")));
    }

    // ─── After an await ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("await Task.Yield(); _ = BLOCK;")]
    [InlineData("var a = client.RequestAsync<Ping>(p).AsTask(); var b = Task.Delay(1); await Task.WhenAll(a, b); _ = a.Result;")]
    [InlineData("var t = client.RequestAsync<Ping>(p).AsTask(); await t; _ = t.Result;")]
    [InlineData("await foreach (int i in Stream()) { } _ = BLOCK;")]
    [InlineData("await using (new Resource()) { } _ = BLOCK;")]
    [InlineData("await using Resource r = new(); _ = BLOCK;")]
    public async Task Analyze_BlockingAfterAwait_ReportsNoDiagnostic(string statements)
        => Assert.Empty(await ReportedAsync(InAsyncCallback(statements)));

    [Theory]
    [InlineData("_ = BLOCK; await Task.Yield();")]
    [InlineData("await Task.FromResult(BLOCK);")]
    [InlineData("_ = Task.Run(async () => await Task.Yield()); _ = BLOCK;")]
    [InlineData("async Task Later() { await Task.Yield(); } _ = BLOCK; await Later();")]
    [InlineData("await using (new Resource()) { _ = BLOCK; }")]
    public async Task Analyze_BlockingBeforeAnyAwaitEnds_ReportsNalix122(string statements)
        => Assert.Equal([Blocking], await ReportedAsync(InAsyncCallback(statements)));

    // ─── Locals ──────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Task<Ping> t = client.RequestAsync<Ping>(ping).AsTask(); _ = t.Result;")]
    [InlineData("ValueTask<Ping> t = client.RequestAsync<Ping>(ping); _ = t.AsTask().Result;")]
    [InlineData("var t = rpc.QueryAsync(ping); _ = t.Result; _ = t.IsCompleted;")]
    [InlineData("var t = rpc.QueryAsync(ping); var u = rpc.QueryAsync(ping); if (u.IsCompleted) { _ = t.Result; }")]
    public async Task Analyze_LocalInitialisedOnceWithRequest_ReportsNalix122(string statements)
        => Assert.Single(await ReportedAsync(InCallback(statements)));

    [Fact]
    public async Task Analyze_LocalBlockedOnTwice_ReportsTheFirstWaitOnly()
        => Assert.Equal(["t.Wait()"], await ReportedAsync(InCallback("var t = rpc.QueryAsync(ping); t.Wait(); _ = t.Result;")));

    [Theory]
    [InlineData("t.IsCompleted")]
    [InlineData("t.IsCompletedSuccessfully")]
    [InlineData("t.IsFaulted")]
    [InlineData("t.IsCanceled")]
    [InlineData("t.Status")]
    public async Task Analyze_LocalWhoseStateWasRead_ReportsNoDiagnostic(string read)
        => Assert.Empty(await ReportedAsync(InCallback($"var t = rpc.QueryAsync(ping); _ = {read}; _ = t.Result;")));

    [Fact]
    public async Task Analyze_LocalDeclaredOutsideTheCallback_ReportsNalix122()
        => Assert.Equal(["t.Result"], await ReportedAsync(InMethod(
            "Task<Ping> t = client.RequestAsync<Ping>(ping).AsTask(); client.On<Ping>(p => { _ = t.Result; });")));

    [Theory]
    [InlineData("Task<Ping> t = client.RequestAsync<Ping>(ping).AsTask(); t = Task.FromResult(ping); _ = t.Result;")]
    [InlineData("Task<Ping> t = client.RequestAsync<Ping>(ping).AsTask(); (t, _) = (Task.FromResult(ping), 0); _ = t.Result;")]
    [InlineData("Task<Ping> t = client.RequestAsync<Ping>(ping).AsTask(); (t) = Task.FromResult(ping); _ = t.Result;")]
    [InlineData("Task<Ping> t = client.RequestAsync<Ping>(ping).AsTask(); Replace(ref t); _ = t.Result;")]
    [InlineData("Task<Ping> t = client.RequestAsync<Ping>(ping).AsTask(); Create(out t); _ = t.Result;")]
    [InlineData("Task<Ping> t = client.RequestAsync<Ping>(ping).AsTask(); ref Task<Ping> alias = ref t; alias = Task.FromResult(ping); _ = t.Result;")]
    [InlineData("Task<Ping> t; t = client.RequestAsync<Ping>(ping).AsTask(); _ = t.Result;")]
    [InlineData("Task<Ping> t = Task.FromResult(ping); _ = t.Result;")]
    [InlineData("Task<Ping> t = client.RequestAsync<Ping>(ping).AsTask(); _ = nameof(t.Result);")]
    public async Task Analyze_LocalNotKnownToHoldRequest_ReportsNoDiagnostic(string statements)
    {
        const string members = """
    private static void Replace(ref Task<Ping> task) { }

    private static void Create(out Task<Ping> task) => task = null!;
""";

        Assert.Empty(await ReportedAsync(InMethod($$"""client.On<Ping>(p => { {{statements}} });""", members)));
    }

    // ─── Silent cases ────────────────────────────────────────────────────────

    [Theory]
    [InlineData("client.On<Ping>(async p => { _ = await client.RequestAsync<Ping>(ping); });")]
    [InlineData("client.On<Ping>(p => { _ = client.RequestAsync<Ping>(ping); });")]
    [InlineData("client.On<Ping>(p => { _ = Task.Run(() => BLOCK); });")]
    [InlineData("client.On<Ping>(p => { void Later() => _ = BLOCK; _ = Task.Run(Later); });")]
    [InlineData("_ = BLOCK; client.On<Ping>(p => { });")]
    [InlineData("client.On(x => BLOCK != null, x => { });")]
    [InlineData("client.OnOnce<Ping>(p => BLOCK != null, p => { });")]
    [InlineData("client.SubscribeTemp<Ping>(p => BLOCK != null, p => { });")]
    [InlineData("client.SubscribeTemp<Ping>(p => { }, e => { _ = BLOCK; });")]
    [InlineData("client.On<Ping>(p => Helper(client, p));")]
    [InlineData("client.On<Ping>(p => { Task.Delay(1).Wait(); Task.FromResult(p).Result.ToString(); Thread.Sleep(1); });")]
    [InlineData("client.On<Ping>(p => { client.SendAsync(p, CancellationToken.None).Wait(); client.ConnectAsync().Wait(); });")]
    [InlineData("client.On<Ping>(p => { _ = plain.QueryAsync(p).Result; });")]
    [InlineData("client.On<Ping>(p => { Task.WhenAll(client.RequestAsync<Ping>(p).AsTask()).Wait(); });")]
    [InlineData("client.OnMessageReceived += (s, lease) => { _ = BLOCK; };")]
    [InlineData("client.On<Ping>(p => { rpc.NotifyAsync(p).AsTask().Wait(); });")]
    [InlineData("client.On<Ping>(p => { rpc.PublishAsync(p).Wait(); });")]
    public async Task Analyze_NoBlockingWaitInHandler_ReportsNoDiagnostic(string statement)
    {
        const string members = """
    private static void Helper(ITransportSession client, Ping ping) => _ = client.RequestAsync<Ping>(ping).Result;
""";

        Assert.Empty(await ReportedAsync(InMethod(statement.Replace("BLOCK", Blocking, StringComparison.Ordinal), members)));
    }

    [Fact]
    public async Task Analyze_OverridableMethodHandler_ReportsNoDiagnostic()
    {
        const string handlers = """
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;

namespace Demo;

public class Handlers
{
    private ITransportSession _client = null!;

    public virtual void OnPing(Ping p) => _ = _client.RequestAsync<Ping>(p).Result;
}
""";

        Assert.Empty(await ReportedAsync(InMethod("client.On<Ping>(new Handlers().OnPing);"), handlers));
    }

    [Fact]
    public async Task Analyze_UnsealedOverrideHandler_ReportsNoDiagnostic()
    {
        const string handlers = """
public abstract class Base
{
    public abstract void OnPing(Ping p);
}

public class Derived : Base
{
    private ITransportSession _client = null!;

    public override void OnPing(Ping p) => _ = _client.RequestAsync<Ping>(p).Result;
}
""";

        Assert.Empty(await ReportedAsync(InMethod("client.On<Ping>(new Derived().OnPing);") + handlers));
    }

    [Fact]
    public async Task Analyze_ServerHandlerAndMiddlewareBlock_ReportsNoDiagnostic()
    {
        const string server = """
using System;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Middleware;
using Nalix.Abstractions.Networking.Packets;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;

namespace Demo;

[PacketHandler("Demo.Server")]
public sealed class ServerHandlers
{
    private ITransportSession _upstream = null!;

    [PacketOpcode(0x0100)]
    public void Handle(IPacketContext<Ping> context) => _ = _upstream.RequestAsync<Ping>(context.Packet).Result;
}

public sealed class BlockingMiddleware : IPacketMiddleware<IPacket>
{
    private ITransportSession _upstream = null!;

    public ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next)
    {
        _upstream.PingAsync().AsTask().Wait();
        return next(context.CancellationToken);
    }
}
""";

        Assert.Empty(await ReportedAsync(InMethod(""), server));
    }

    [Fact]
    public async Task Analyze_UserTypeWithItsOwnOnAndRequestAsync_ReportsNoDiagnostic()
    {
        const string source = """
using System;
using System.Threading.Tasks;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;

namespace Demo;

public sealed class Bus
{
    public void On(Action<Ping> handler) { }

    public Task<Ping> RequestAsync(Ping ping) => Task.FromResult(ping);
}

public static class OwnUsage
{
    public static void Run(Bus bus, ITransportSession client)
    {
        bus.On(p => { _ = client.RequestAsync<Ping>(p).Result; });
        client.On<Ping>(p => { _ = bus.RequestAsync(p).Result; });
    }
}
""";

        Assert.Empty(await ReportedAsync(InMethod(""), source));
    }

    // ─── Helpers ─────────────────────────────────────────────────────────────

    private static async Task<string[]> ReportedAsync(params string[] sources)
        => [.. (await AnalyzeAsync(sources)).Select(static d => d.Location.SourceTree!.GetText().ToString(d.Location.SourceSpan))];

    private static async Task<List<Diagnostic>> AnalyzeAsync(params string[] sources)
    {
        // A second source sees the packet types of the first one, which is why it repeats only the usings it needs.
        CSharpParseOptions parseOptions = new(LanguageVersion.Preview);
        SyntaxTree[] trees = [.. sources.Select((source, i) => CSharpSyntaxTree.ParseText(source, parseOptions, path: $"Test{i}.cs"))];
        string[] assemblies = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);

        CSharpCompilation compilation = CSharpCompilation.Create(
            "BlockingSubscriptionTestProject",
            trees,
            [.. assemblies.Distinct(StringComparer.OrdinalIgnoreCase).Select(static path => MetadataReference.CreateFromFile(path))],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        Assert.Empty(compilation.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error));

        ImmutableArray<Diagnostic> diagnostics = await compilation
            .WithAnalyzers([new NalixUsageAnalyzer()])
            .GetAnalyzerDiagnosticsAsync();

        Assert.DoesNotContain(diagnostics, static d => d.Id == "AD0001");

        return [.. diagnostics.Where(static d => d.Id == "NALIX122")];
    }
}
