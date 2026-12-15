// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Threading.Tasks;
using Nalix.Analyzers.CodeFixes;
using Nalix.Analyzers.Tests.TestSupport;
using Xunit;

namespace Nalix.Analyzers.Tests.CodeFixes;

public sealed class NullMiddlewareCodeFixTests
{
    private const string Header = """
namespace Demo;
using System;
using Nalix.Codec.DataFrames;
using Nalix.Network.Routing;

public sealed class DemoPacket : PacketBase<DemoPacket>
{
    public static new DemoPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<DemoPacket>.Deserialize(buffer);
}

""";

    [Fact]
    public async Task Fix_NullMiddlewareAtEndOfChain_RemovesOnlyTheNullRegistration()
    {
        const string source = Header + """
public static class DispatchSetup
{
    public static void Configure(PacketDispatchOptions<DemoPacket> options)
    {
        options.WithDispatchLoopCount(4).WithMiddleware(null);
    }
}
""";

        const string fixedSource = Header + """
public static class DispatchSetup
{
    public static void Configure(PacketDispatchOptions<DemoPacket> options)
    {
        options.WithDispatchLoopCount(4);
    }
}
""";

        await Verifier<NullMiddlewareCodeFixProvider>.VerifyCodeFixAsync(
            source,
            fixedSource,
            "NALIX056",
            actionIndex: 0,
            expectedTitle: "Remove null middleware registration",
            expectedEquivalenceKey: "Nalix.Middleware.Null.RemoveStatement");
    }

    [Fact]
    public async Task Fix_NullMiddlewareInsideChain_KeepsTheRestOfTheChain()
    {
        const string source = Header + """
public static class DispatchSetup
{
    public static void Configure(PacketDispatchOptions<DemoPacket> options)
    {
        options.WithMiddleware(null!).WithDispatchLoopCount(4);
    }
}
""";

        const string fixedSource = Header + """
public static class DispatchSetup
{
    public static void Configure(PacketDispatchOptions<DemoPacket> options)
    {
        options.WithDispatchLoopCount(4);
    }
}
""";

        await Verifier<NullMiddlewareCodeFixProvider>.VerifyCodeFixAsync(source, fixedSource, "NALIX056", actionIndex: 0);
    }

    [Fact]
    public async Task Fix_StandaloneNullMiddlewareStatement_RemovesTheStatement()
    {
        const string source = Header + """
public static class DispatchSetup
{
    public static void Configure(PacketDispatchOptions<DemoPacket> options)
    {
        options.WithMiddleware(null);
        options.WithDispatchLoopCount(4);
    }
}
""";

        const string fixedSource = Header + """
public static class DispatchSetup
{
    public static void Configure(PacketDispatchOptions<DemoPacket> options)
    {
        options.WithDispatchLoopCount(4);
    }
}
""";

        await Verifier<NullMiddlewareCodeFixProvider>.VerifyCodeFixAsync(source, fixedSource, "NALIX056", actionIndex: 0);
    }

    [Fact]
    public async Task Fix_NullMiddlewareArgument_EveryOfferedFixCompiles()
    {
        const string source = Header + """
public static class DispatchSetup
{
    public static PacketDispatchOptions<DemoPacket> Configure(PacketDispatchOptions<DemoPacket> options)
        => options.WithMiddleware(null);
}
""";

        await Verifier<NullMiddlewareCodeFixProvider>.VerifyCodeFixesCompileAsync(source, "NALIX056");
    }
}
