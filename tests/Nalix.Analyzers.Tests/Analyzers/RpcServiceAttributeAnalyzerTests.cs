// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Threading.Tasks;
using Nalix.Analyzers.Generators;
using Nalix.Analyzers.Tests.TestSupport;
using Xunit;

namespace Nalix.Analyzers.Tests.Analyzers;

/// <summary>NALIX103, compiled against the shipped Nalix.Abstractions and Nalix.SDK types.</summary>
public sealed class RpcServiceAttributeAnalyzerTests
{
    private const string Prelude = """
#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Rpc;
using Nalix.Codec.DataFrames;
using Nalix.SDK.Options;
using Nalix.SDK.Transport.Rpc;

public sealed class Ping : PacketBase<Ping>, IPacketStaticOpcode
{
    public static ushort StaticOpCode => 0x1201;

    public override int Length => 0;

    public static new Ping Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<Ping>.Deserialize(buffer);
}

public sealed class Chunk : PacketBase<Chunk>, IPacketStaticOpcode, IPacketStreamable
{
    public static ushort StaticOpCode => 0x1202;

    public bool IsEndOfStream { get; set; }

    public override int Length => 0;

    public static new Chunk Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<Chunk>.Deserialize(buffer);
}

""";

    // Replaced by nothing for the analyzer and by [RpcService] for the generator.
    private const string Marker = "/*rpc*/";

    public static TheoryData<string> ReportedDeclarations =>
    [
        "/*rpc*/public interface IChat { RpcCall<Ping> CallAsync(Ping request); }",
        "/*rpc*/internal interface IChat { RpcCall<Ping> CallAsync(Ping request, RequestOptions? options = null, CancellationToken ct = default); }",
        "/*rpc*/public interface IChat { RpcCall<Ping> CallAsync(Ping request); Task SendAsync(Ping request); ValueTask PushAsync(Chunk request); }",
        "/*rpc*/public interface IChat { RpcCall<Ping> CallAsync(Ping request); Task<Ping> GetAsync(Ping r); ValueTask<Ping> PeekAsync(Ping r, bool? e); }",
        "/*rpc*/public interface IChat { RpcStream<Chunk> Watch(Ping request, Func<Chunk, bool>? filter = null); }",
        "/*rpc*/public interface IChat { RpcCall<Ping> CallAsync(in Ping request, ref CancellationToken ct); }",
        "/*rpc*/public interface IChat { RpcCall<Ping> A(Ping r, Func<Ping, bool> p); RpcCall<Ping> B(Ping r, Func<object, bool> p); }",
        "/*rpc*/public interface IChat { RpcCall<Ping> CallAsync(Ping r, Func<IPacket, bool>? p = null); }",
        "/*rpc*/public interface IChat { RpcCall<Ping> CallAsync(Ping r); Task SendAsync(Ping r, Func<int, bool> p); }",
        "/*rpc*/public interface IChat { RpcCall<Ping> CallAsync(Ping r); Task<T> GetAsync<T>(Ping r) where T : class, IPacket, IPacketStaticOpcode; }",
        "public interface IBase { Task SendAsync(Ping r); } /*rpc*/public interface IChat : IBase { RpcCall<Ping> CallAsync(Ping r); }",
        "public interface IBase<T> { Task<T> GetAsync(Chunk r); } /*rpc*/public interface IChat : IBase<Ping> { RpcCall<Ping> CallAsync(Ping r); }",
        "public static class O { /*rpc*/protected internal interface IChat { RpcCall<Ping> CallAsync(Ping r); } }",
    ];

    [Theory]
    [MemberData(nameof(ReportedDeclarations))]
    public async Task Analyze_InterfaceWithRpcCallAndNoAttribute_ReportsNalix103Once(string declaration)
        => await AnalyzerTestHarness.AssertRealApiDiagnosticIdsAsync(Prelude + declaration.Replace(Marker, string.Empty), "NALIX103");

    [Theory]
    [MemberData(nameof(ReportedDeclarations))]
    public void Generate_ReportedInterfaceWithAttributeAdded_CompilesWithoutErrors(string declaration)
    {
        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(
            new RpcClientGenerator(),
            Prelude + declaration.Replace(Marker, "[RpcService] "));

        Assert.Empty(result.GeneratorDiagnostics);
        Assert.Single(result.GeneratedSources);
        GeneratorDriverHarness.AssertNoCompileErrors(result);
    }

    [Theory]
    [InlineData("[RpcService] public interface IChat { RpcCall<Ping> CallAsync(Ping request); }")]
    [InlineData("public interface IChat { Task<Ping> CallAsync(Ping request); ValueTask SendAsync(Ping request); }")]
    [InlineData("public interface IChat { RpcCall<Ping> CallAsync(Ping request); int Count { get; } }")]
    [InlineData("public interface IChat { RpcCall<Ping> CallAsync(Ping request, int retries); }")]
    [InlineData("public interface IChat { RpcCall<Ping> CallAsync(); }")]
    [InlineData("public interface IChat { RpcCall<Ping> CallAsync(Ping request); void Send(Ping request); }")]
    [InlineData("public interface IChat { RpcCall<Ping> CallAsync(Ping request); static void Reset() { } }")]
    [InlineData("public interface IChat<T> { RpcCall<Ping> CallAsync(Ping request); }")]
    [InlineData("public static class Outer<T> { public interface IChat { RpcCall<Ping> CallAsync(Ping request); } }")]
    [InlineData("public interface IBase { int Count { get; } } public interface IChat : IBase { RpcCall<Ping> CallAsync(Ping request); }")]
    [InlineData("public interface IChat { }")]
    [InlineData("public sealed class Chat { public RpcCall<Ping> CallAsync(Ping request) => default; }")]
    [InlineData("class O { private interface IChat { RpcCall<Ping> C(Ping r); } }")]
    [InlineData("class O { protected interface IChat { RpcCall<Ping> C(Ping r); } }")]
    [InlineData("class O { private protected interface IChat { RpcCall<Ping> C(Ping r); } }")]
    [InlineData("class O { private class P { public interface IChat { RpcCall<Ping> C(Ping r); } } }")]
    [InlineData("file interface IChat { RpcCall<Ping> C(Ping r); }")]
    [InlineData("file class O { public interface IChat { RpcCall<Ping> C(Ping r); } }")]
    [InlineData("public interface IBase { Task C(Ping r); } public interface IChat : IBase { new RpcCall<Ping> C(Ping r); }")]
    [InlineData("public interface IA { Task S(Ping r); } public interface IB { ValueTask S(Ping r); } "
        + "public interface IChat : IA, IB { RpcCall<Ping> C(Ping r); }")]
    [InlineData("public interface IBase { Task S(in Ping r); } public interface IChat : IBase { Task S(Ping r); RpcCall<Ping> C(Ping r); }")]
    [InlineData("public interface IChat { Task S(Ping r); RpcCall<Ping> S<T>(Ping r); }")]
    [InlineData("public interface IChat { RpcCall<Ping> C(Ping r, out CancellationToken ct); }")]
    [InlineData("public interface IChat { RpcCall<Ping> C(Ping r, out RequestOptions o); }")]
    [InlineData("public interface IChat { RpcCall<Ping> C(out Ping r); }")]
    [InlineData("public interface IChat { ref RpcCall<Ping> C(Ping r); }")]
    [InlineData("public interface IChat { ref readonly RpcCall<Ping> C(Ping r); }")]
    [InlineData("public interface IChat { RpcCall<Ping> C(Ping r, Func<int, bool> p); }")]
    [InlineData("public interface IChat { RpcCall<Ping> C(Ping r, Func<Chunk, bool> p); }")]
    [InlineData("public interface IChat { RpcCall<Ping> C(Ping r); Task<int> G(Ping r); }")]
    [InlineData("public interface IChat { RpcCall<Ping> C(Ping r); ValueTask<IPacket> G(Ping r); }")]
    public async Task Analyze_TypeNoClientCanBeSuggestedFor_DoesNotReportNalix103(string declaration)
        => await AnalyzerTestHarness.AssertRealApiDiagnosticIdsAsync(Prelude + declaration);
}
