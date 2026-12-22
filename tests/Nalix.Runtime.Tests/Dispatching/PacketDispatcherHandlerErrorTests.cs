// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Middleware;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Primitives;
using Nalix.Environment.Memory;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Internal.Compilation;
using Nalix.Runtime.Routing;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Dispatching;

/// <summary>
/// An exception that escapes around the handler, for example from a middleware, is reported only by the dispatcher's
/// "handler-error" entry, so the entry must say what failed and for which opcode.
/// </summary>
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class PacketDispatcherHandlerErrorTests
{
    [Theory]
    [InlineData(typeof(PacketDispatchChannel), false, "RT.PacketDispatchChannel:ExecutePacketAsync")]
    [InlineData(typeof(PacketDispatchChannel), true, "RT.AsyncPacketContinuation:ExecuteAsync")]
    [InlineData(typeof(InlinePacketDispatcher), false, "RT.InlinePacketDispatcher:ExecutePacketAsync")]
    [InlineData(typeof(InlinePacketDispatcher), true, "RT.InlinePacketDispatcher:ExecutePacketAsync")]
    public async Task ExecutePacketAsync_WhenExceptionEscapesPipeline_LogsExceptionAndOpcode(Type dispatcherType, bool inMiddleware, string expectedTag)
    {
        InvalidOperationException failure = new("which one was it?");
        // Without middleware the handler runs inline, so its exception escapes synchronously; a middleware's exception
        // comes back through the awaited task.
        PacketHandler<IPacket> handler = PacketHandlerFactory.CreateDescriptor<IPacket>(
            (_, _) => throw failure, expectedPacketType: typeof(MemoryPacket));
        MethodInfo addHandler = typeof(PacketDispatchOptions<IPacket>).GetMethod("ADD_HANDLER", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Action<PacketDispatchOptions<IPacket>> configure = options =>
        {
            _ = addHandler.Invoke(options, [handler]);
            if (inMiddleware)
            {
                _ = options.WithMiddleware(new ThrowingMiddleware(failure));
            }
        };

        using LogCapture capture = new(failure);
        using IDisposable dispatcher = (IDisposable)Activator.CreateInstance(dispatcherType, configure)!;
        using FakeConnection connection = new();
        byte[] frame = new byte[PacketHeader.Size];
        MemoryMarshal.Write(frame, new PacketHeader { OpCode = handler.OpCode });
        BufferLease lease = BufferLease.CopyFrom(frame);

        MethodInfo execute = dispatcherType.GetMethod("ExecutePacketAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (ValueTask)execute.Invoke(dispatcher, [connection, lease, CancellationToken.None])!;

        DiagnosticLog log = await capture.Entry.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(expectedTag, log.Tag);
        Assert.StartsWith($"handler-error opcode={handler.OpCode} ", log.Message, StringComparison.Ordinal);
        Assert.Same(failure, log.Exception);
    }

    [MiddlewareOrder(0)]
    [MiddlewareStage(MiddlewareStage.Inbound)]
    private sealed class ThrowingMiddleware(Exception failure) : IPacketMiddleware<IPacket>
    {
        public async ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next)
        {
            await Task.Yield();
            throw failure;
        }
    }

    /// <summary>Waits for the entry that carries one exception; the listener is process-wide.</summary>
    private sealed class LogCapture : IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly TaskCompletionSource<DiagnosticLog> _entry = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Exception _exception;
        private readonly IDisposable _subscription;

        public LogCapture(Exception exception)
        {
            _exception = exception;
            _subscription = DiagnosticsEvents.Source.Subscribe(this);
        }

        public Task<DiagnosticLog> Entry => _entry.Task;

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Value is DiagnosticLog log && ReferenceEquals(log.Exception, _exception))
            {
                _ = _entry.TrySetResult(log);
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void Dispose() => _subscription.Dispose();
    }
}
