// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Security;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Internal.Compilation;
using Nalix.Runtime.Routing;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Dispatching.Options;

/// <summary>
/// Registers controllers through stand-in compilers (the shape the source generator emits) and checks that a
/// controller whose opcodes collide with an earlier registration leaves none of its handlers behind.
/// </summary>
public sealed class PacketDispatchOptionsRegistrationTests
{
    private const ushort SharedOpCode = 0x7A01;
    private const ushort FreeOpCode = 0x7A02;
    private const ushort SecondFreeOpCode = 0x7A03;

    static PacketDispatchOptionsRegistrationTests()
    {
        PacketHandlerRegistry.Register(typeof(FirstController), new StubCompiler(SharedOpCode));
        PacketHandlerRegistry.Register(typeof(CollidingController), new StubCompiler(FreeOpCode, SecondFreeOpCode, SharedOpCode));
        PacketHandlerRegistry.Register(typeof(SelfCollidingController), new StubCompiler(FreeOpCode, FreeOpCode));
    }

    [Fact]
    public void WithHandler_WhenALaterOpcodeIsTaken_RegistersNoHandlerOfThatController()
    {
        PacketDispatchOptions<TestPacket> options = new PacketDispatchOptions<TestPacket>().WithHandler(typeof(FirstController), static () => new FirstController());

        Action register = () => options.WithHandler(typeof(CollidingController), static () => new CollidingController());

        _ = register.Should().Throw<InternalErrorException>().WithMessage($"*'{SharedOpCode}'*");
        options.TryResolveHandler(FreeOpCode, out _).Should().BeFalse("a failed registration must not leave earlier handlers of the controller behind");
        options.TryResolveHandler(SecondFreeOpCode, out _).Should().BeFalse();
        options.TryResolveHandler(SharedOpCode, out PacketHandler<TestPacket> kept).Should().BeTrue();
        kept.Instance.Should().BeOfType<FirstController>("the controller that registered the opcode first keeps it");
        options.RegisteredHandlerCount.Should().Be(1);
    }

    [Fact]
    public void WithHandler_WhenAControllerRepeatsAnOpcode_RegistersNoHandlerOfThatController()
    {
        PacketDispatchOptions<TestPacket> options = new();

        Action register = () => options.WithHandler(typeof(SelfCollidingController), static () => new SelfCollidingController());

        _ = register.Should().Throw<InternalErrorException>();
        options.TryResolveHandler(FreeOpCode, out _).Should().BeFalse();
        options.RegisteredHandlerCount.Should().Be(0);
    }

    [Fact]
    public void WithHandler_AfterAFailedRegistration_AcceptsTheFreedOpcodes()
    {
        PacketDispatchOptions<TestPacket> options = new PacketDispatchOptions<TestPacket>().WithHandler(typeof(FirstController), static () => new FirstController());
        Action register = () => options.WithHandler(typeof(CollidingController), static () => new CollidingController());
        _ = register.Should().Throw<InternalErrorException>();

        ((IPacketHandlerBuilder<TestPacket>)options).RegisterHandler(
            FreeOpCode, CreateMetadata(FreeOpCode), "Direct", null, typeof(void), null, static (_, _) => ValueTask.FromResult<object?>(null));

        options.TryResolveHandler(FreeOpCode, out PacketHandler<TestPacket> handler).Should().BeTrue();
        handler.MethodName.Should().Be("Direct");
        options.RegisteredHandlerCount.Should().Be(2);
    }

    private static PacketMetadata CreateMetadata(ushort opCode) => new(
        new PacketOpcodeAttribute(opCode), timeout: null,
        permission: new PacketPermissionAttribute(PermissionLevel.NONE),
        encryption: null, rateLimit: null);

    private sealed class FirstController;

    private sealed class CollidingController;

    private sealed class SelfCollidingController;

    private sealed class StubCompiler(params ushort[] opCodes) : IPacketHandlerCompiler
    {
        public void InitializeDependencies()
        {
        }

        public void Build<TPacket>(IPacketHandlerBuilder<TPacket> builder, Func<object> factory) where TPacket : IPacket
        {
            object controller = factory();
            foreach (ushort opCode in opCodes)
            {
                builder.RegisterHandler(
                    opCode, CreateMetadata(opCode), $"Handle{opCode:X4}", controller, typeof(void), null,
                    static (_, _) => ValueTask.FromResult<object?>(null));
            }
        }
    }
}
