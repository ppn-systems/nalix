// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Serialization;
using Nalix.Analyzers.CodeFixes;
using Nalix.Analyzers.Tests.TestSupport;
using Xunit;
using System;
using System.Threading.Tasks;

namespace Nalix.Analyzers.Tests.Analyzers;

public sealed class PacketContextEscapeAnalyzerTests
{
    [Fact]
    public async Task Analyze_ContextAssignedToField_ReportsNalix076()
    {
        const string source = """
namespace Nalix.Runtime.Handlers;

using Nalix.Abstractions.Networking.Packets;
using Nalix.Runtime.Dispatching;

public sealed class BadHandler
{
    private PacketContext<DemoPacket>? _saved;

    public void Handle(PacketContext<DemoPacket> context)
    {
        _saved = context;
    }
}

public sealed class DemoPacket : PacketBase<DemoPacket>, IPacketStaticOpcode
{
    public static ushort StaticOpCode => 1;
    public static new DemoPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<DemoPacket>.Deserialize(buffer);
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsInAssemblyAsync(source, "Nalix.Runtime", "NALIX076");
    }

    [Fact]
    public async Task Analyze_ContextPacketAssignedToField_ReportsNalix076()
    {
        const string source = """
namespace Nalix.Runtime.Handlers;

using Nalix.Abstractions.Networking.Packets;
using Nalix.Runtime.Dispatching;

public sealed class BadHandler
{
    private DemoPacket? _savedPacket;

    public void Handle(PacketContext<DemoPacket> context)
    {
        _savedPacket = context.Packet;
    }
}

public sealed class DemoPacket : PacketBase<DemoPacket>, IPacketStaticOpcode
{
    public static ushort StaticOpCode => 1;
    public static new DemoPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<DemoPacket>.Deserialize(buffer);
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsInAssemblyAsync(source, "Nalix.Runtime", "NALIX076");
    }

    [Fact]
    public async Task Analyze_TaskRunWithContext_ReportsNalix076()
    {
        const string source = """
namespace Nalix.Runtime.Handlers;

using Nalix.Abstractions.Networking.Packets;
using Nalix.Runtime.Dispatching;

public sealed class BadHandler
{
    public void Handle(PacketContext<DemoPacket> context)
    {
        _ = System.Threading.Tasks.Task.Run(() => ProcessLater(context));
    }

    private static void ProcessLater(PacketContext<DemoPacket> ctx) { }
}

public sealed class DemoPacket : PacketBase<DemoPacket>, IPacketStaticOpcode
{
    public static ushort StaticOpCode => 1;
    public static new DemoPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<DemoPacket>.Deserialize(buffer);
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsInAssemblyAsync(source, "Nalix.Runtime", "NALIX076");
    }

    [Fact]
    public async Task Analyze_TaskRunLambdaCapturingContext_ReportsNalix076()
    {
        const string source = """
namespace Nalix.Runtime.Handlers;

using Nalix.Abstractions.Networking.Packets;
using Nalix.Runtime.Dispatching;

public sealed class BadHandler
{
    public void Handle(PacketContext<DemoPacket> context)
    {
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            await System.Threading.Tasks.Task.Delay(100);
            var p = context.Packet;
        });
    }
}

public sealed class DemoPacket : PacketBase<DemoPacket>, IPacketStaticOpcode
{
    public static ushort StaticOpCode => 1;
    public static new DemoPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<DemoPacket>.Deserialize(buffer);
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsInAssemblyAsync(source, "Nalix.Runtime", "NALIX076");
    }

    [Fact]
    public async Task Analyze_ContextPassedToHelper_ReportsNoDiagnostic()
    {
        const string source = """
namespace Nalix.Runtime.Handlers;

using Nalix.Abstractions.Networking.Packets;
using Nalix.Runtime.Dispatching;

public sealed class GoodHandler
{
    public async ValueTask Handle(PacketContext<DemoPacket> context)
    {
        await ProcessAsync(context);
    }

    private static async ValueTask ProcessAsync(PacketContext<DemoPacket> ctx)
    {
        await System.Threading.Tasks.Task.CompletedTask;
    }
}

public sealed class DemoPacket : PacketBase<DemoPacket>, IPacketStaticOpcode
{
    public static ushort StaticOpCode => 1;
    public static new DemoPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<DemoPacket>.Deserialize(buffer);
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsInAssemblyAsync(source, "Nalix.Runtime");
    }

    [Fact]
    public async Task Analyze_PacketExtractedToLocal_ReportsNoDiagnostic()
    {
        const string source = """
namespace Nalix.Runtime.Handlers;

using Nalix.Abstractions.Networking.Packets;
using Nalix.Runtime.Dispatching;

public sealed class GoodHandler
{
    public void Handle(PacketContext<DemoPacket> context)
    {
        DemoPacket packet = context.Packet;
        var name = packet.GetType().Name;
    }
}

public sealed class DemoPacket : PacketBase<DemoPacket>, IPacketStaticOpcode
{
    public static ushort StaticOpCode => 1;
    public static new DemoPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<DemoPacket>.Deserialize(buffer);
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsInAssemblyAsync(source, "Nalix.Runtime");
    }

    [Fact]
    public async Task Analyze_ContextPacketEnqueuedInCoreAssembly_ReportsNalix076()
    {
        const string source = """
namespace Nalix.Runtime.Handlers;

using System.Collections.Generic;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Runtime.Dispatching;

public sealed class BadHandler
{
    private readonly Queue<DemoPacket> _queue = new();

    public void Handle(PacketContext<DemoPacket> context)
    {
        _queue.Enqueue(context.Packet);
    }
}

public sealed class DemoPacket : PacketBase<DemoPacket>, IPacketStaticOpcode
{
    public static ushort StaticOpCode => 1;
    public static new DemoPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<DemoPacket>.Deserialize(buffer);
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsInAssemblyAsync(source, "Nalix.Runtime", "NALIX076");
    }

    private static readonly string[] s_none = [];
    private static readonly string[] s_closure = ["NALIX037"];
    private static readonly string[] s_escape = ["NALIX076"];
    private static readonly string[] s_escapeAndClosure = ["NALIX037", "NALIX076"];

    public static TheoryData<string, string[]> EscapingBodies => new()
    {
        { "_saved = context;", s_escape },
        { "_packet = context.Packet;", s_escape },
        { "IPacket local = context.Packet;\n        _packet = local;", s_escape },
        { "IPacketContext<MyPacket> alias = context;\n        MyPacket local = alias.Packet;\n        _packet = local;", s_escape },
        { "_saved ??= context;", s_escape },
        { "s_map[1] = context.Packet;", s_escape },
        { "_slots[0] = context.Packet;", s_escape },
        { "_queue.Enqueue(context.Packet);", s_escape },
        { "_optional?.Enqueue(context.Packet);", s_escape },
        { "_map.Add(1, context.Packet);", s_escape },
        { "_ = Task.Run(() => Use(context));", s_escapeAndClosure },
        { "Task.Run(() => Use(context));", s_escapeAndClosure },
        { "_pending = Task.Run(() => Use(context));", s_escapeAndClosure },
        { "_ = Task.Factory.StartNew(() => Use(context));", s_escapeAndClosure },
        { "ThreadPool.QueueUserWorkItem(_ => Use(context));", s_escapeAndClosure },
        { "ThreadPool.UnsafeQueueUserWorkItem(static state => Use(state), context, false);", s_escape },
        { "this.Changed += (sender, args) => Use(context);", s_escapeAndClosure },
    };

    public static TheoryData<string, string[]> ContainedBodies => new()
    {
        { "List<IPacket> batch = [];\n        batch.Add(context.Packet);", s_none },
        { "Holder holder = CreateHolder();\n        holder.Value = context.Packet;\n        ValueHolder other = new() { Value = context.Packet };", s_none },
        { "_id = context.Packet.Id;\n        _connection = context.Connection;\n        _queueOfIds.Enqueue(context.Packet.Id);", s_none },
        { "IPacket local = context.Packet;\n        local = CreatePacket();\n        _packet = local;", s_none },
        { "this.Received += packet => _packet = packet;\n        _ = Task.Run(() => Consume((IPacket packet) => Use(packet)));", s_closure },
        { "_saved = null;\n        _packet = null;", s_none },
        { "_ = Task.Run(() => Use(nameof(context.Packet)));", s_none },
        { "this.Changed += (sender, args) => Use(nameof(context.Packet.Id));", s_none },
        { "this.Add(context.Packet);\n        Insert(context.Packet);", s_none },
        { "_wrapper = (Wrapper)context.Packet;", s_none },
        { "_queueOfWrappers.Enqueue((Wrapper)context.Packet);", s_none },
        { "Wrapper wrapper = (Wrapper)context.Packet;\n        _wrapper = wrapper;", s_none },
        { "Copy copy = context.Packet;\n        _copy = copy;", s_none },
    };

    [Theory]
    [MemberData(nameof(EscapingBodies))]
    public async Task Analyze_HandlerLetsPooledValueEscape_ReportsNalix076(string body, string[] expectedIds)
        => await AnalyzerTestHarness.AssertDiagnosticIdsInAssemblyAsync(Handler(body), "MyApp", expectedIds);

    [Theory]
    [MemberData(nameof(ContainedBodies))]
    public async Task Analyze_HandlerKeepsPooledValueContained_ReportsNoNalix076(string body, string[] expectedIds)
        => await AnalyzerTestHarness.AssertDiagnosticIdsInAssemblyAsync(Handler(body), "MyApp", expectedIds);

    [Fact]
    public async Task Analyze_HandlerAwaitsOrReturnsOffload_ReportsNoNalix076()
    {
        string source = Application("""
    [PacketOpcode(0x0101)]
    [PacketPermission(PermissionLevel.NONE)]
    public async Task Awaited(IPacketContext<MyPacket> context)
    {
        await Task.Run(() => Use(context));
        Task pending = Task.Run(() => Use(context));
        await pending;
    }

    [PacketOpcode(0x0102)]
    [PacketPermission(PermissionLevel.NONE)]
    public Task Returned(IPacketContext<MyPacket> context)
    {
        return Task.Run(() => Use(context));
    }

    [PacketOpcode(0x0103)]
    [PacketPermission(PermissionLevel.NONE)]
    public Task ReturnedByExpression(IPacketContext<MyPacket> context) => Task.Run(() => Use(context));
""");

        await AnalyzerTestHarness.AssertDiagnosticIdsInAssemblyAsync(source, "MyApp", "NALIX037", "NALIX037", "NALIX037", "NALIX037");
    }

    [Fact]
    public async Task Analyze_NonHandlerStoresItsOwnContext_ReportsNoDiagnostic()
    {
        const string source = """
namespace MyApp.Services;

using System.Collections.Generic;

public sealed class ContextRecorder
{
    private readonly Queue<IPacket> _queue = new();
    private IPacketContext<MyPacket>? _saved;

    public void Remember(IPacketContext<MyPacket> context)
    {
        _saved = context;
        _queue.Enqueue(context.Packet);
    }
}

public sealed class MyPacket : IPacket { }
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsInAssemblyAsync(source, "MyApp");
    }

    [Theory]
    [InlineData("public ValueTask InvokeAsync(")]
    [InlineData("ValueTask IPacketMiddleware<MyPacket>.InvokeAsync(")]
    public async Task Analyze_MiddlewareStoresContext_ReportsNalix076(string declaration)
    {
        string source = """
namespace MyApp.Middleware;

[MiddlewareOrder(1)]
public sealed class BadMiddleware : IPacketMiddleware<MyPacket>
{
    private IPacketContext<MyPacket>? _saved;

    DECLARATION IPacketContext<MyPacket> context, Func<CancellationToken, ValueTask> next)
    {
        _saved = context;
        return next(context.CancellationToken);
    }
}

public sealed class MyPacket : IPacket { }
""".Replace("DECLARATION ", declaration, StringComparison.Ordinal);

        await AnalyzerTestHarness.AssertDiagnosticIdsInAssemblyAsync(source, "MyApp", "NALIX076");
    }

    [Theory]
    [InlineData("queue.Enqueue(context.Packet);")]
    [InlineData("map[1] = context.Packet;")]
    [InlineData("saved = context;")]
    public async Task Analyze_HandlerEscapesIntoPrimaryConstructorParameter_ReportsNalix076(string body)
        => await AnalyzerTestHarness.AssertDiagnosticIdsInAssemblyAsync(PrimaryConstructorHandler(body), "MyApp", "NALIX076");

    [Fact]
    public async Task Analyze_HandlerAddsToMethodParameter_ReportsNoDiagnostic()
    {
        const string source = """
namespace MyApp.Handlers;

using System.Collections.Generic;
using Nalix.Abstractions.Security;

[PacketHandler]
public sealed class AppHandler(Queue<IPacket> queue)
{
    [PacketOpcode(0x0101)]
    [PacketPermission(PermissionLevel.NONE)]
    public void Handle(IPacketContext<MyPacket> context, [Nalix.Abstractions.Injection.FromScope] Queue<IPacket> batch)
    {
        batch.Enqueue(context.Packet);
        queue.Clear();
    }
}

public sealed class MyPacket : IPacket { }
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsInAssemblyAsync(source, "MyApp");
    }

    [Theory]
    [InlineData("public abstract ValueTask InvokeAsync(IPacketContext<MyPacket> context, Func<CancellationToken, ValueTask> next);")]
    [InlineData("public virtual ValueTask InvokeAsync(IPacketContext<MyPacket> context, Func<CancellationToken, ValueTask> next) => default;")]
    public async Task Analyze_MiddlewareOverrideStoresContext_ReportsNalix076(string declaration)
    {
        string source = """
namespace MyApp.Middleware;

public abstract class MiddlewareBase : IPacketMiddleware<MyPacket>
{
    DECLARATION
}

[MiddlewareOrder(1)]
public sealed class BadMiddleware : MiddlewareBase
{
    private IPacketContext<MyPacket>? _saved;

    public override ValueTask InvokeAsync(IPacketContext<MyPacket> context, Func<CancellationToken, ValueTask> next)
    {
        _saved = context;
        return next(context.CancellationToken);
    }
}

public sealed class MyPacket : IPacket { }
""".Replace("DECLARATION", declaration, StringComparison.Ordinal);

        await AnalyzerTestHarness.AssertDiagnosticIdsInAssemblyAsync(source, "MyApp", "NALIX076");
    }

    private static string PrimaryConstructorHandler(string body)
        => """
namespace MyApp.Handlers;

using System.Collections.Generic;
using Nalix.Abstractions.Security;

[PacketHandler]
public sealed class AppHandler(Queue<IPacket> queue, Dictionary<int, IPacket> map, IPacketContext<MyPacket>? saved)
{
    [PacketOpcode(0x0101)]
    [PacketPermission(PermissionLevel.NONE)]
    public void Handle(IPacketContext<MyPacket> context)
    {
        BODY
        Use(queue, map, saved);
    }

    private static void Use(object first, object second, object? third) { }
}

public sealed class MyPacket : IPacket { }
""".Replace("BODY", body, StringComparison.Ordinal);

    private static string Handler(string body)
        => Application("""
    [PacketOpcode(0x0101)]
    [PacketPermission(PermissionLevel.NONE)]
    public void Handle(IPacketContext<MyPacket> context)
    {
        BODY
    }
""".Replace("BODY", body, StringComparison.Ordinal));

    private static string Application(string members)
        => """
namespace MyApp.Handlers;

using System.Collections.Generic;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Security;

[PacketHandler]
public sealed class AppHandler
{
    private static readonly Dictionary<int, IPacket> s_map = new();
    private readonly Dictionary<int, IPacket> _map = new();
    private readonly Queue<IPacket> _queue = new();
    private readonly Queue<IPacket>? _optional;
    private readonly Queue<int> _queueOfIds = new();
    private readonly IPacket[] _slots = new IPacket[1];
    private IPacketContext<MyPacket>? _saved;
    private IPacket? _packet;
    private Wrapper _wrapper;
    private Copy _copy;
    private readonly Queue<Wrapper> _queueOfWrappers = new();
    private IConnection? _connection;
    private Task? _pending;
    private int _id;

    public event EventHandler? Changed;
    public event Action<IPacket>? Received;

MEMBERS

    private static void Use(object? value) { }
    private void Add(object value) { }
    private void Insert(object value) { }
    private static Holder CreateHolder() => new();
    private static IPacket CreatePacket() => new MyPacket();
    private static void Consume(Action<IPacket> consumer) { }
}

public sealed class Holder
{
    public IPacket? Value { get; set; }
}

public struct Wrapper
{
    public static explicit operator Wrapper(MyPacket packet) => default;
}

public struct Copy
{
    public static implicit operator Copy(MyPacket packet) => default;
}

public struct ValueHolder
{
    public IPacket? Value { get; set; }
}

public sealed class MyPacket : IPacket
{
    public int Id => 1;
}
""".Replace("MEMBERS", members, StringComparison.Ordinal);
}
