// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Threading.Tasks;
using Nalix.Analyzers.CodeFixes;
using Nalix.Analyzers.Tests.TestSupport;
using Xunit;

namespace Nalix.Analyzers.Tests.CodeFixes;

public sealed class GenericPacketHandlerCodeFixTests
{
    private const string Prefix = """
namespace Demo;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Codec.DataFrames;
using Nalix.Runtime.Dispatching;

public sealed class DemoPacket : PacketBase<DemoPacket>, IPacketStaticOpcode
{
    public static ushort StaticOpCode => 9999;

    public static new DemoPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<DemoPacket>.Deserialize(buffer);
}

""";

    [Fact]
    public async Task Fix_OpcodeListBelowDocComment_KeepsDocComment()
    {
        const string source = Prefix + """
[PacketHandler]
public sealed class Controller
{
    /// <summary>Handles the demo packet.</summary>
    [PacketOpcode(0x1246)]
    [PacketPermission]
    public void Handle<T>(PacketContext<DemoPacket> context) { }
}
""";

        const string fixedSource = Prefix + """
[PacketHandler]
public sealed class Controller
{
    /// <summary>Handles the demo packet.</summary>
    [PacketPermission]
    public void Handle<T>(PacketContext<DemoPacket> context) { }
}
""";

        await Verifier<GenericPacketHandlerCodeFixProvider>.VerifyCodeFixAsync(source, fixedSource, "NALIX058");
    }

    [Fact]
    public async Task Fix_OpcodeSharingListWithOtherAttributes_KeepsTheOthersSeparated()
    {
        const string source = Prefix + """
[PacketHandler]
public sealed class Controller
{
    /// <summary>Handles the demo packet.</summary>
    [PacketPermission, PacketOpcode(0x1246), System.Obsolete]
    public void Handle<T>(PacketContext<DemoPacket> context) { }
}
""";

        const string fixedSource = Prefix + """
[PacketHandler]
public sealed class Controller
{
    /// <summary>Handles the demo packet.</summary>
    [PacketPermission, System.Obsolete]
    public void Handle<T>(PacketContext<DemoPacket> context) { }
}
""";

        await Verifier<GenericPacketHandlerCodeFixProvider>.VerifyCodeFixAsync(source, fixedSource, "NALIX058");
    }
}
