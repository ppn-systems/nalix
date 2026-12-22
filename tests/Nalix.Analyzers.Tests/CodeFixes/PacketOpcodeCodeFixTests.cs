// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Analyzers.CodeFixes;
using Nalix.Analyzers.Tests.TestSupport;
using Xunit;
using System.Threading.Tasks;

namespace Nalix.Analyzers.Tests.CodeFixes;

public sealed class PacketOpcodeCodeFixTests
{
    [Fact]
    public async Task Fix_HandlerWithoutPacketOpcode_AddsPacketOpcode()
    {
        const string source = """
namespace Demo;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;

[PacketHandler]
public sealed class ExampleController
{
    public Task Handle(Nalix.Runtime.Dispatching.PacketContext<LoginPacket> context)
    {
        return Task.CompletedTask;
    }
}

public sealed class LoginPacket : Nalix.Codec.DataFrames.PacketBase<LoginPacket>
{
    public static new LoginPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<LoginPacket>.Deserialize(buffer);
}
""";

        const string fixedSource = """
namespace Demo;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;

[PacketHandler]
public sealed class ExampleController
{
    [PacketOpcode(0x0100)]
    public Task Handle(Nalix.Runtime.Dispatching.PacketContext<LoginPacket> context)
    {
        return Task.CompletedTask;
    }
}

public sealed class LoginPacket : Nalix.Codec.DataFrames.PacketBase<LoginPacket>
{
    public static new LoginPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<LoginPacket>.Deserialize(buffer);
}
""";

        await Verifier<PacketOpcodeCodeFixProvider>.VerifyCodeFixAsync(
            source,
            fixedSource,
            "NALIX002",
            actionIndex: 0,
            expectedTitle: "Add [PacketOpcode(...)]",
            expectedEquivalenceKey: "Nalix.PacketOpcode.Add");
    }

    [Fact]
    public async Task Fix_HandlerNextToUserOpcode_SkipsReservedRangeAndUsedOpcode()
    {
        const string source = """
namespace Demo;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;

[PacketHandler]
public sealed class ExampleController
{
    [PacketOpcode(0x0100)]
    public Task Login(Nalix.Runtime.Dispatching.PacketContext<LoginPacket> context)
    {
        return Task.CompletedTask;
    }

    public Task Logout(Nalix.Runtime.Dispatching.PacketContext<LoginPacket> context)
    {
        return Task.CompletedTask;
    }
}

public sealed class LoginPacket : Nalix.Codec.DataFrames.PacketBase<LoginPacket>
{
    public static new LoginPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<LoginPacket>.Deserialize(buffer);
}
""";

        const string fixedSource = """
namespace Demo;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;

[PacketHandler]
public sealed class ExampleController
{
    [PacketOpcode(0x0100)]
    public Task Login(Nalix.Runtime.Dispatching.PacketContext<LoginPacket> context)
    {
        return Task.CompletedTask;
    }

    [PacketOpcode(0x0101)]
    public Task Logout(Nalix.Runtime.Dispatching.PacketContext<LoginPacket> context)
    {
        return Task.CompletedTask;
    }
}

public sealed class LoginPacket : Nalix.Codec.DataFrames.PacketBase<LoginPacket>
{
    public static new LoginPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<LoginPacket>.Deserialize(buffer);
}
""";

        await Verifier<PacketOpcodeCodeFixProvider>.VerifyCodeFixAsync(source, fixedSource, "NALIX002");
    }

    [Fact]
    public async Task FixAll_SeveralHandlersWithoutPacketOpcode_AssignsDistinctOpcodes()
    {
        const string source = """
namespace Demo;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;

[PacketHandler]
public sealed class ExampleController
{
    public Task Login(Nalix.Runtime.Dispatching.PacketContext<LoginPacket> context)
    {
        return Task.CompletedTask;
    }

    public Task Logout(Nalix.Runtime.Dispatching.PacketContext<LoginPacket> context)
    {
        return Task.CompletedTask;
    }
}

public sealed class LoginPacket : Nalix.Codec.DataFrames.PacketBase<LoginPacket>
{
    public static new LoginPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<LoginPacket>.Deserialize(buffer);
}
""";

        const string fixedSource = """
namespace Demo;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;

[PacketHandler]
public sealed class ExampleController
{
    [PacketOpcode(0x0100)]
    public Task Login(Nalix.Runtime.Dispatching.PacketContext<LoginPacket> context)
    {
        return Task.CompletedTask;
    }

    [PacketOpcode(0x0101)]
    public Task Logout(Nalix.Runtime.Dispatching.PacketContext<LoginPacket> context)
    {
        return Task.CompletedTask;
    }
}

public sealed class LoginPacket : Nalix.Codec.DataFrames.PacketBase<LoginPacket>
{
    public static new LoginPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<LoginPacket>.Deserialize(buffer);
}
""";

        await Verifier<PacketOpcodeCodeFixProvider>.VerifyFixAllAsync(source, fixedSource, "NALIX002", actionIndex: 0);
        // Only the missing-permission warnings remain: no duplicate opcode (NALIX001) or cross-controller clash (NALIX036).
        await Verifier<PacketOpcodeCodeFixProvider>.VerifyAnalyzerAsync(fixedSource, "NALIX111", "NALIX111");
    }

    [Fact]
    public async Task Fix_HandlerWithOpcodeUsedInOtherPartialPart_AssignsOpcodeUnusedInController()
    {
        const string source = """
namespace Demo;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;

[PacketHandler]
public sealed partial class ExampleController
{
    [PacketOpcode(0x0100)]
    public Task Login(Nalix.Runtime.Dispatching.PacketContext<LoginPacket> context)
    {
        return Task.CompletedTask;
    }
}

public sealed partial class ExampleController
{
    public Task Logout(Nalix.Runtime.Dispatching.PacketContext<LoginPacket> context)
    {
        return Task.CompletedTask;
    }
}

public sealed class LoginPacket : Nalix.Codec.DataFrames.PacketBase<LoginPacket>
{
    public static new LoginPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<LoginPacket>.Deserialize(buffer);
}
""";

        const string fixedSource = """
namespace Demo;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;

[PacketHandler]
public sealed partial class ExampleController
{
    [PacketOpcode(0x0100)]
    public Task Login(Nalix.Runtime.Dispatching.PacketContext<LoginPacket> context)
    {
        return Task.CompletedTask;
    }
}

public sealed partial class ExampleController
{
    [PacketOpcode(0x0101)]
    public Task Logout(Nalix.Runtime.Dispatching.PacketContext<LoginPacket> context)
    {
        return Task.CompletedTask;
    }
}

public sealed class LoginPacket : Nalix.Codec.DataFrames.PacketBase<LoginPacket>
{
    public static new LoginPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<LoginPacket>.Deserialize(buffer);
}
""";

        await Verifier<PacketOpcodeCodeFixProvider>.VerifyCodeFixAsync(source, fixedSource, "NALIX002");
        // Only the missing-permission warnings remain: no duplicate opcode (NALIX001) or cross-controller clash (NALIX036).
        await Verifier<PacketOpcodeCodeFixProvider>.VerifyAnalyzerAsync(fixedSource, "NALIX111", "NALIX111");
    }

    [Fact]
    public async Task Fix_HandlerWithOpcodeUsedByOtherControllerInNamespace_AssignsOpcodeUnusedInNamespace()
    {
        const string source = """
namespace Demo;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;

[PacketHandler]
public sealed class AccountController
{
    [PacketOpcode(0x0100)]
    public Task Login(Nalix.Runtime.Dispatching.PacketContext<LoginPacket> context)
    {
        return Task.CompletedTask;
    }
}

[PacketHandler]
public sealed class ChatController
{
    public Task Send(Nalix.Runtime.Dispatching.PacketContext<LoginPacket> context)
    {
        return Task.CompletedTask;
    }
}

public sealed class LoginPacket : Nalix.Codec.DataFrames.PacketBase<LoginPacket>
{
    public static new LoginPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<LoginPacket>.Deserialize(buffer);
}
""";

        const string fixedSource = """
namespace Demo;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;

[PacketHandler]
public sealed class AccountController
{
    [PacketOpcode(0x0100)]
    public Task Login(Nalix.Runtime.Dispatching.PacketContext<LoginPacket> context)
    {
        return Task.CompletedTask;
    }
}

[PacketHandler]
public sealed class ChatController
{
    [PacketOpcode(0x0101)]
    public Task Send(Nalix.Runtime.Dispatching.PacketContext<LoginPacket> context)
    {
        return Task.CompletedTask;
    }
}

public sealed class LoginPacket : Nalix.Codec.DataFrames.PacketBase<LoginPacket>
{
    public static new LoginPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<LoginPacket>.Deserialize(buffer);
}
""";

        await Verifier<PacketOpcodeCodeFixProvider>.VerifyCodeFixAsync(source, fixedSource, "NALIX002");
        // Only the missing-permission warnings remain: no duplicate opcode (NALIX001) or cross-controller clash (NALIX036).
        await Verifier<PacketOpcodeCodeFixProvider>.VerifyAnalyzerAsync(fixedSource, "NALIX111", "NALIX111");
    }

    [Fact]
    public async Task Fix_DocumentedHandlerWithoutPacketOpcode_KeepsDocCommentAboveAttribute()
    {
        const string source = """
namespace Demo;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Packets;

[PacketHandler]
public sealed class ExampleController
{
    private int _count;

    /// <summary>Handles a login.</summary>
    public Task Handle(Nalix.Runtime.Dispatching.PacketContext<LoginPacket> context)
    {
        return Task.CompletedTask;
    }
}

public sealed class LoginPacket : Nalix.Codec.DataFrames.PacketBase<LoginPacket>
{
    public static new LoginPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<LoginPacket>.Deserialize(buffer);
}
""";

        const string fixedSource = """
namespace Demo;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Packets;

[PacketHandler]
public sealed class ExampleController
{
    private int _count;

    /// <summary>Handles a login.</summary>
    [PacketOpcode(0x0100)]
    public Task Handle(Nalix.Runtime.Dispatching.PacketContext<LoginPacket> context)
    {
        return Task.CompletedTask;
    }
}

public sealed class LoginPacket : Nalix.Codec.DataFrames.PacketBase<LoginPacket>
{
    public static new LoginPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<LoginPacket>.Deserialize(buffer);
}
""";

        await Verifier<PacketOpcodeCodeFixProvider>.VerifyCodeFixAsync(source, fixedSource, "NALIX002");
    }

    [Fact]
    public async Task FixAll_DocumentedHandlersWithoutPacketOpcode_KeepDocCommentsAboveAttributes()
    {
        const string source = """
namespace Demo;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Packets;

[PacketHandler]
public sealed class ExampleController
{
    /// <summary>Handles a login.</summary>
    public Task Login(Nalix.Runtime.Dispatching.PacketContext<LoginPacket> context) => Task.CompletedTask;

    /// <summary>Handles a logout.</summary>
    public Task Logout(Nalix.Runtime.Dispatching.PacketContext<LoginPacket> context) => Task.CompletedTask;
}

public sealed class LoginPacket : Nalix.Codec.DataFrames.PacketBase<LoginPacket>
{
    public static new LoginPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<LoginPacket>.Deserialize(buffer);
}
""";

        const string fixedSource = """
namespace Demo;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Packets;

[PacketHandler]
public sealed class ExampleController
{
    /// <summary>Handles a login.</summary>
    [PacketOpcode(0x0100)]
    public Task Login(Nalix.Runtime.Dispatching.PacketContext<LoginPacket> context) => Task.CompletedTask;

    /// <summary>Handles a logout.</summary>
    [PacketOpcode(0x0101)]
    public Task Logout(Nalix.Runtime.Dispatching.PacketContext<LoginPacket> context) => Task.CompletedTask;
}

public sealed class LoginPacket : Nalix.Codec.DataFrames.PacketBase<LoginPacket>
{
    public static new LoginPacket Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<LoginPacket>.Deserialize(buffer);
}
""";

        await Verifier<PacketOpcodeCodeFixProvider>.VerifyFixAllAsync(source, fixedSource, "NALIX002", actionIndex: 0);
    }
}
