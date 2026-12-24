// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Middleware;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Security;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Internal.Compilation;

namespace Nalix.Runtime.Tests.TestSupport;

/// <summary>Builds the handlers and middleware of tests that drive a middleware pipeline directly.</summary>
internal static class PipelineFactory
{
    public static PacketHandler<IPacket> Handler(Func<PacketContext<IPacket>, ValueTask<object?>> invoker)
    {
        PacketMetadata metadata = new(
            new PacketOpcodeAttribute(0x0001), timeout: null,
            permission: new PacketPermissionAttribute(PermissionLevel.NONE),
            encryption: null, rateLimit: null);

        return new PacketHandler<IPacket>(0x0001, metadata, null, "TestHandler", typeof(void), (_, context) => invoker(context), null);
    }

    public static PacketContext<IPacket> Context()
        => PacketContextFactory.Create<IPacket>(new Nalix.Codec.ProtocolFrames.SessionResume(), new FakeConnection());

    /// <summary>Keeps the thread busy, so that a measured time holds at least <paramref name="duration"/>.</summary>
    public static void Spin(TimeSpan duration)
    {
        long start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start) < duration)
        {
            Thread.SpinWait(64);
        }
    }

    [MiddlewareOrder(100)]
    [MiddlewareStage(MiddlewareStage.Inbound)]
    public sealed class Inbound(Func<IPacketContext<IPacket>, Func<CancellationToken, ValueTask>, ValueTask> body) : IPacketMiddleware<IPacket>
    {
        public ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next) => body(context, next);
    }

    [MiddlewareOrder(100)]
    [MiddlewareStage(MiddlewareStage.Outbound)]
    public sealed class Outbound(Func<IPacketContext<IPacket>, Func<CancellationToken, ValueTask>, ValueTask> body) : IPacketMiddleware<IPacket>
    {
        public ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next) => body(context, next);
    }

    public static Inbound Pass() => new(static (context, next) => next(context.CancellationToken));
}
