// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Routing;

namespace Nalix.Tunneling.Tests.TestSupport;

/// <summary>
/// Resolves handlers the way the dispatcher does: the descriptor comes from the source-generated registry
/// and the permission gate is <c>PacketHandler&lt;TPacket&gt;.CanExecute</c>.
/// </summary>
internal static class DispatchProbe
{
    public static bool TryResolve(PacketDispatchOptions<IPacket> options, ushort opCode, out ResolvedHandler handler)
    {
        MethodInfo tryResolve = typeof(PacketDispatchOptions<IPacket>).GetMethod(
            "TryResolveHandler",
            BindingFlags.Instance | BindingFlags.NonPublic)!;

        object?[] args = [opCode, null];
        bool found = (bool)tryResolve.Invoke(options, args)!;
        if (!found || args[1] is null)
        {
            handler = default;
            return false;
        }

        handler = new ResolvedHandler(args[1]!);
        return true;
    }

    public static ResolvedHandler ResolveHandler<TController>(TController controller, ushort opCode)
        where TController : class
    {
        PacketDispatchOptions<IPacket> options = new PacketDispatchOptions<IPacket>().WithHandler(controller);

        Assert.True(TryResolve(options, opCode, out ResolvedHandler handler), $"No handler registered for opcode {opCode}.");
        return handler;
    }

    public static bool CanExecute(ResolvedHandler handler, IPacket packet, IConnection connection, out ProtocolReason reason)
    {
        PacketContext<IPacket> context = CreateContext(packet, connection, handler.Metadata);
        MethodInfo canExecute = handler.Descriptor.GetType().GetMethod(
            "CanExecute",
            BindingFlags.Instance | BindingFlags.Public)!;

        object?[] args = [context, default(ProtocolReason)];
        bool allowed = (bool)canExecute.Invoke(handler.Descriptor, args)!;
        reason = (ProtocolReason)args[1]!;
        return allowed;
    }

    public static async Task ExecuteAsync(
        PacketDispatchOptions<IPacket> options,
        ResolvedHandler handler,
        IPacket packet,
        IConnection connection)
    {
        MethodInfo execute = typeof(PacketDispatchOptions<IPacket>).GetMethod(
            "ExecuteResolvedHandlerAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;

        ValueTask pending = (ValueTask)execute.Invoke(options, [handler.Descriptor, packet, connection, false, CancellationToken.None])!;
        await pending.ConfigureAwait(false);
    }

    private static PacketContext<IPacket> CreateContext(IPacket packet, IConnection connection, PacketMetadata metadata)
    {
        PacketContext<IPacket> context = new();

        MethodInfo initialize = typeof(PacketContext<IPacket>).GetMethod("Initialize", BindingFlags.Instance | BindingFlags.NonPublic)!;
        _ = initialize.Invoke(context, [packet, connection, metadata, false, false, CancellationToken.None, null]);

        return context;
    }
}
