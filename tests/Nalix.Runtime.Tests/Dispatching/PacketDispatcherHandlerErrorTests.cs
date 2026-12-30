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
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Primitives;
using Nalix.Codec.ProtocolFrames;
using Nalix.Environment.Memory;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Internal.Compilation;
using Nalix.Runtime.Routing;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Dispatching;

/// <summary>
/// An exception that escapes around the handler, for example from a middleware, is reported only by the dispatcher's
/// "handler-error" entry, so the entry must say what failed and for which opcode. The client is told with a FAIL directive.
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
        PacketHandler<IPacket> handler = CreateFailingHandler(failure);
        using LogCapture capture = new(failure);
        using IDisposable dispatcher = CreateDispatcher(dispatcherType, handler, inMiddleware ? new ThrowingMiddleware(failure) : null);
        using FakeConnection connection = new();

        await ExecuteAsync(dispatcher, connection, handler.OpCode);

        DiagnosticLog log = await capture.Entry.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(expectedTag, log.Tag);
        Assert.StartsWith($"handler-error opcode={handler.OpCode} ", log.Message, StringComparison.Ordinal);
        Assert.Same(failure, log.Exception);
    }

    [Theory]
    [InlineData(typeof(PacketDispatchChannel), false)]
    [InlineData(typeof(PacketDispatchChannel), true)]
    [InlineData(typeof(InlinePacketDispatcher), false)]
    [InlineData(typeof(InlinePacketDispatcher), true)]
    public async Task ExecutePacketAsync_WhenExceptionEscapesPipeline_AnswersTheRequestWithFail(Type dispatcherType, bool inMiddleware)
    {
        InvalidOperationException failure = new("nobody answered this one");
        PacketHandler<IPacket> handler = CreateFailingHandler(failure);
        using LogCapture capture = new(failure);
        using IDisposable dispatcher = CreateDispatcher(dispatcherType, handler, inMiddleware ? new ThrowingMiddleware(failure) : null);
        using FakeConnection connection = new();

        await ExecuteAsync(dispatcher, connection, handler.OpCode, sequenceId: 77);

        // The error is logged after the answer was sent.
        _ = await capture.Entry.WaitAsync(TimeSpan.FromSeconds(10));
        Directive answer = Directive.Deserialize(Assert.Single(connection.FakeTcp.SentMessages));
        Assert.Equal(ControlType.FAIL, answer.Type);
        Assert.Equal(ProtocolReason.INTERNAL_ERROR, answer.Reason);
        Assert.Equal(77, answer.SequenceId);
        Assert.Equal(handler.OpCode, answer.Arg0);
        Assert.Equal(1, connection.ErrorCount);
    }

    [Fact]
    public async Task ExecutePacketAsync_WhenExceptionFollowsTheResponse_SendsNoSecondAnswer()
    {
        InvalidOperationException failure = new("after the response");
        PacketHandler<IPacket> handler = PacketHandlerFactory.CreateDescriptor<IPacket>(
            static (_, _) => ValueTask.FromResult<object?>(new Control()), expectedPacketType: typeof(MemoryPacket));
        using LogCapture capture = new(failure);
        using IDisposable dispatcher = CreateDispatcher(typeof(PacketDispatchChannel), handler, new ThrowingOutboundMiddleware(failure));
        using FakeConnection connection = new();

        await ExecuteAsync(dispatcher, connection, handler.OpCode, sequenceId: 78);

        _ = await capture.Entry.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(78, Control.Deserialize(Assert.Single(connection.FakeTcp.SentMessages)).SequenceId);
    }

    [Theory]
    [InlineData(typeof(PacketDispatchChannel))]
    [InlineData(typeof(InlinePacketDispatcher))]
    public async Task ExecutePacketAsync_WhenAnOpCodeWithoutHandlerCameFirst_StillLogsTheException(Type dispatcherType)
    {
        InvalidOperationException failure = new("hidden by the first one");
        PacketHandler<IPacket> handler = CreateFailingHandler(failure);
        using LogCapture capture = new(failure);
        using IDisposable dispatcher = CreateDispatcher(dispatcherType, handler, middleware: null);
        using FakeConnection connection = new();

        await ExecuteAsync(dispatcher, connection, unchecked((ushort)(handler.OpCode + 1)));
        await ExecuteAsync(dispatcher, connection, handler.OpCode);

        DiagnosticLog log = await capture.Entry.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Same(failure, log.Exception);
    }

    // Without middleware the handler runs inline, so its exception escapes synchronously; a middleware's exception
    // comes back through the awaited task.
    private static PacketHandler<IPacket> CreateFailingHandler(Exception failure)
        => PacketHandlerFactory.CreateDescriptor<IPacket>((_, _) => throw failure, expectedPacketType: typeof(MemoryPacket));

    private static IDisposable CreateDispatcher(Type dispatcherType, PacketHandler<IPacket> handler, IPacketMiddleware<IPacket>? middleware)
    {
        MethodInfo addHandler = typeof(PacketDispatchOptions<IPacket>).GetMethod("ADD_HANDLER", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Action<PacketDispatchOptions<IPacket>> configure = options =>
        {
            _ = addHandler.Invoke(options, [handler]);
            if (middleware is not null)
            {
                _ = options.WithMiddleware(middleware);
            }
        };

        return (IDisposable)Activator.CreateInstance(dispatcherType, configure)!;
    }

    private static async Task ExecuteAsync(IDisposable dispatcher, FakeConnection connection, ushort opCode, ushort sequenceId = 0)
    {
        byte[] frame = new byte[PacketHeader.Size];
        MemoryMarshal.Write(frame, new PacketHeader { OpCode = opCode, SequenceId = sequenceId });
        BufferLease lease = BufferLease.CopyFrom(frame);

        MethodInfo execute = dispatcher.GetType().GetMethod("ExecutePacketAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await (ValueTask)execute.Invoke(dispatcher, [connection, lease, CancellationToken.None])!;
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

    [MiddlewareOrder(0)]
    [MiddlewareStage(MiddlewareStage.Outbound)]
    private sealed class ThrowingOutboundMiddleware(Exception failure) : IPacketMiddleware<IPacket>
    {
        public ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next)
            => ValueTask.FromException(failure);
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
