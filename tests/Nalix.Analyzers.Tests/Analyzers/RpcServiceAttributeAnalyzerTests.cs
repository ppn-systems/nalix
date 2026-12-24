// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Threading.Tasks;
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

""";

    [Theory]
    [InlineData("public interface IChat { RpcCall<Ping> CallAsync(Ping request); }")]
    [InlineData("public interface IChat { RpcCall<Ping> CallAsync(Ping request, RequestOptions? options = null, CancellationToken ct = default); }")]
    [InlineData("public interface IChat { RpcCall<Ping> CallAsync(Ping request); Task SendAsync(Ping request); }")]
    public async Task Analyze_InterfaceWithRpcCallAndNoAttribute_ReportsNalix103Once(string declaration)
        => await AnalyzerTestHarness.AssertRealApiDiagnosticIdsAsync(Prelude + declaration, "NALIX103");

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
    public async Task Analyze_TypeNoClientCanBeSuggestedFor_DoesNotReportNalix103(string declaration)
        => await AnalyzerTestHarness.AssertRealApiDiagnosticIdsAsync(Prelude + declaration);
}
