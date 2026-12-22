// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.ProtocolFrames;
using Nalix.Codec.Transforms;
using Nalix.Environment.Memory;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Internal.Compilation;
using Nalix.Runtime.Routing;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Dispatching.Options;

[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class PacketDispatchOptionsTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(65)]
    public void WithDispatchLoopCount_WhenOutOfRange_ThrowsArgumentOutOfRangeException(int value)
    {
        PacketDispatchOptions<TestPacket> options = new();

        _ = Assert.Throws<ArgumentOutOfRangeException>(() => { options.WithDispatchLoopCount(value); });
    }

    [Fact]
    public void WithDispatchLoopCount_WithNullOrValidValue_SetsDrainCount()
    {
        PacketDispatchOptions<TestPacket> options = new();

        _ = options.WithDispatchLoopCount(null);
        Assert.Equal(0, options.Drain.Count);

        _ = options.WithDispatchLoopCount(8);
        Assert.Equal(8, options.Drain.Count);
    }

    [Fact]
    public void WithMiddleware_WhenMiddlewareIsNull_ThrowsArgumentNullException()
    {
        PacketDispatchOptions<TestPacket> options = new();

        _ = Assert.Throws<ArgumentNullException>(() => { options.WithMiddleware(null!); });
    }

    /// <summary>
    /// Area 4: a packet handler that throws synchronously (before ever returning a ValueTask)
    /// must propagate the exception directly out of ExecuteResolvedHandlerAsync — the terminal
    /// fast path (PacketDispatchOptions.Execution.cs ExecuteTerminalHandler) has no try/catch
    /// around a synchronous-throw invoker.
    /// </summary>
    [Fact]
    public async Task ExecuteResolvedHandlerAsync_WithSynchronousThrowingHandler_PropagatesException()
    {
        PacketDispatchOptions<TestPacket> options = new();
        PacketHandler<TestPacket> descriptor = PacketHandlerFactory.CreateDescriptor(
            (_, _) => throw new InvalidOperationException("sync boom"));

        FakeConnection connection = new();
        try
        {
            Func<Task> act = async () => await options.ExecuteResolvedHandlerAsync(
                descriptor, new TestPacket(), connection, encryptedOnWire: false).AsTask();

            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("sync boom");
        }
        finally
        {
            connection.Dispose();
        }
    }

    /// <summary>
    /// Area 4: a packet handler that throws asynchronously (after an await) must be caught by
    /// PacketDispatchOptions.HandleDispatchExceptionAsync and converted into a FAIL control
    /// directive sent over the connection's transport, rather than propagated to the caller.
    /// The registered WithErrorHandling callback must also fire with the original exception.
    /// </summary>
    [Fact]
    public async Task ExecuteResolvedHandlerAsync_WithAsynchronousThrowingHandler_ContainsAndReportsException()
    {
        Exception? observedException = null;
        ushort observedOpCode = 0;

        PacketDispatchOptions<TestPacket> options = new PacketDispatchOptions<TestPacket>()
            .WithErrorHandling((ex, opCode) =>
            {
                observedException = ex;
                observedOpCode = opCode;
            });

        PacketHandler<TestPacket> descriptor = PacketHandlerFactory.CreateDescriptor(async (_, _) =>
        {
            await Task.Yield();
            throw new InvalidOperationException("async boom");
        });

        FakeConnection connection = new();
        try
        {
            await options.ExecuteResolvedHandlerAsync(
                descriptor, new TestPacket(), connection, encryptedOnWire: false).AsTask();

            observedException.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be("async boom");
            observedOpCode.Should().Be(descriptor.OpCode);
            connection.FakeTcp.SentMessages.Should().NotBeEmpty(
                "an asynchronously-thrown handler exception must be converted into a sent control directive");
        }
        finally
        {
            connection.Dispose();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteResolvedHandlerAsync_WhenErrorHandlerThrows_StillSendsFailReply(bool handlerFailsAsynchronously)
    {
        int hookCalls = 0;
        PacketDispatchOptions<TestPacket> options = new PacketDispatchOptions<TestPacket>()
            .WithErrorHandling((_, _) =>
            {
                hookCalls++;
                throw new InvalidOperationException("hook boom");
            });

        PacketHandler<TestPacket> descriptor = PacketHandlerFactory.CreateDescriptor(async (_, _) =>
        {
            if (handlerFailsAsynchronously)
            {
                await Task.Yield();
            }

            throw new InvalidOperationException("handler boom");
        });

        FakeConnection connection = new();
        try
        {
            await options.ExecuteResolvedHandlerAsync(
                descriptor, new TestPacket(), connection, encryptedOnWire: false).AsTask();

            hookCalls.Should().Be(1);
            connection.FakeTcp.SentMessages.Should().NotBeEmpty(
                "a throwing error hook must not stop the FAIL reply the client is waiting for");
        }
        finally
        {
            connection.Dispose();
        }
    }

    /// <summary>
    /// An <see cref="OperationCanceledException"/> the handler raises on its own (for example an inner operation
    /// that timed out) while neither the dispatch nor the connection is shutting down is a handler failure, not a
    /// teardown: the client must get the TIMEOUT FAIL reply instead of waiting for its own request timeout.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteResolvedHandlerAsync_WhenHandlerThrowsOwnCancellation_SendsTimeoutFailReply(bool handlerFailsAsynchronously)
    {
        Exception? observedException = null;
        PacketDispatchOptions<TestPacket> options = new PacketDispatchOptions<TestPacket>()
            .WithErrorHandling((ex, _) => observedException = ex);

        PacketHandler<TestPacket> descriptor = PacketHandlerFactory.CreateDescriptor(async (_, _) =>
        {
            if (handlerFailsAsynchronously)
            {
                await Task.Yield();
            }

            throw new OperationCanceledException("inner operation timed out");
        });

        FakeConnection connection = new();
        try
        {
            using CancellationTokenSource dispatchCts = new();
            await options.ExecuteResolvedHandlerAsync(
                descriptor, new TestPacket(), connection, encryptedOnWire: false, dispatchCts.Token).AsTask();

            observedException.Should().BeOfType<OperationCanceledException>();
            connection.FakeTcp.SentMessages.Should().ContainSingle(
                "a cancellation raised by the handler itself must still produce the FAIL reply the client is waiting for");
            Directive reply = Directive.Deserialize(connection.FakeTcp.SentMessages[0]);
            reply.Reason.Should().Be(ProtocolReason.TIMEOUT);
        }
        finally
        {
            connection.Dispose();
        }
    }

    /// <summary>
    /// A cancellation raised once the connection is already disposed is part of the connection's teardown, so no
    /// FAIL reply is attempted for it.
    /// </summary>
    [Fact]
    public async Task ExecuteResolvedHandlerAsync_WhenHandlerCancelsAfterConnectionDisposed_SendsNoReply()
    {
        FakeConnection connection = new();
        PacketDispatchOptions<TestPacket> options = new();
        PacketHandler<TestPacket> descriptor = PacketHandlerFactory.CreateDescriptor(async (_, _) =>
        {
            await Task.Yield();
            connection.Dispose();
            throw new OperationCanceledException("connection closed");
        });

        await options.ExecuteResolvedHandlerAsync(
            descriptor, new TestPacket(), connection, encryptedOnWire: false).AsTask();

        connection.FakeTcp.SentMessages.Should().BeEmpty();
    }

    /// <summary>
    /// An <see cref="ObjectDisposedException"/> the handler raises while the connection is still open (for example
    /// from a service it already disposed) is a handler failure, not a teardown: the error hook must see it and the
    /// client must get its FAIL reply instead of waiting for its own request timeout.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteResolvedHandlerAsync_WhenHandlerThrowsObjectDisposedOnOpenConnection_SendsFailReply(bool handlerFailsAsynchronously)
    {
        Exception? observedException = null;
        PacketDispatchOptions<TestPacket> options = new PacketDispatchOptions<TestPacket>()
            .WithErrorHandling((ex, _) => observedException = ex);

        PacketHandler<TestPacket> descriptor = PacketHandlerFactory.CreateDescriptor(async (_, _) =>
        {
            if (handlerFailsAsynchronously)
            {
                await Task.Yield();
            }

            throw new ObjectDisposedException("service");
        });

        FakeConnection connection = new();
        try
        {
            await options.ExecuteResolvedHandlerAsync(
                descriptor, new TestPacket(), connection, encryptedOnWire: false).AsTask();

            observedException.Should().BeOfType<ObjectDisposedException>();
            connection.FakeTcp.SentMessages.Should().ContainSingle(
                "a disposed object inside the handler on an open connection must still produce the FAIL reply");
            Directive reply = Directive.Deserialize(connection.FakeTcp.SentMessages[0]);
            reply.Reason.Should().Be(ProtocolReason.NETWORK_ERROR);
        }
        finally
        {
            connection.Dispose();
        }
    }

    /// <summary>
    /// An <see cref="ObjectDisposedException"/> raised once the connection is already disposed is part of the
    /// connection's teardown, so no FAIL reply is attempted for it.
    /// </summary>
    [Fact]
    public async Task ExecuteResolvedHandlerAsync_WhenHandlerThrowsObjectDisposedAfterConnectionDisposed_SendsNoReply()
    {
        Exception? observedException = null;
        FakeConnection connection = new();
        PacketDispatchOptions<TestPacket> options = new PacketDispatchOptions<TestPacket>()
            .WithErrorHandling((ex, _) => observedException = ex);
        PacketHandler<TestPacket> descriptor = PacketHandlerFactory.CreateDescriptor(async (_, _) =>
        {
            await Task.Yield();
            connection.Dispose();
            throw new ObjectDisposedException("connection");
        });

        await options.ExecuteResolvedHandlerAsync(
            descriptor, new TestPacket(), connection, encryptedOnWire: false).AsTask();

        observedException.Should().BeNull();
        connection.FakeTcp.SentMessages.Should().BeEmpty();
    }

    /// <summary>
    /// A socket error the handler raises while the connection is still open (a database or HTTP call it made was
    /// reset) is a handler failure, not the client's teardown: the error hook must see it and the client must get its
    /// FAIL reply instead of waiting for its own request timeout.
    /// </summary>
    [Theory]
    [InlineData(false, false, ProtocolReason.CONNECTION_RESET)]
    [InlineData(true, false, ProtocolReason.CONNECTION_RESET)]
    [InlineData(false, true, ProtocolReason.INTERNAL_ERROR)]
    [InlineData(true, true, ProtocolReason.INTERNAL_ERROR)]
    public async Task ExecuteResolvedHandlerAsync_WhenHandlerThrowsSocketErrorOnOpenConnection_SendsFailReply(
        bool handlerFailsAsynchronously, bool wrapped, ProtocolReason expectedReason)
    {
        Exception? observedException = null;
        PacketDispatchOptions<TestPacket> options = new PacketDispatchOptions<TestPacket>()
            .WithErrorHandling((ex, _) => observedException = ex);

        Exception failure = new IOException("database connection reset", new SocketException((int)SocketError.ConnectionReset));
        if (wrapped)
        {
            failure = new InvalidOperationException("downstream call failed", failure);
        }

        PacketHandler<TestPacket> descriptor = PacketHandlerFactory.CreateDescriptor(async (_, _) =>
        {
            if (handlerFailsAsynchronously)
            {
                await Task.Yield();
            }

            throw failure;
        });

        FakeConnection connection = new();
        try
        {
            await options.ExecuteResolvedHandlerAsync(
                descriptor, new TestPacket(), connection, encryptedOnWire: false).AsTask();

            observedException.Should().BeSameAs(failure);
            connection.FakeTcp.SentMessages.Should().ContainSingle(
                "a socket error from the handler's own I/O on an open connection must still produce the FAIL reply");
            Directive reply = Directive.Deserialize(connection.FakeTcp.SentMessages[0]);
            reply.Type.Should().Be(ControlType.FAIL);
            reply.Reason.Should().Be(expectedReason);
        }
        finally
        {
            connection.Dispose();
        }
    }

    /// <summary>
    /// A socket error raised once the connection is already disposed is part of the connection's teardown, so no
    /// FAIL reply is attempted for it and the error hook is not called.
    /// </summary>
    [Fact]
    public async Task ExecuteResolvedHandlerAsync_WhenHandlerThrowsSocketErrorAfterConnectionDisposed_SendsNoReply()
    {
        Exception? observedException = null;
        FakeConnection connection = new();
        PacketDispatchOptions<TestPacket> options = new PacketDispatchOptions<TestPacket>()
            .WithErrorHandling((ex, _) => observedException = ex);
        PacketHandler<TestPacket> descriptor = PacketHandlerFactory.CreateDescriptor(async (_, _) =>
        {
            await Task.Yield();
            connection.Dispose();
            throw new SocketException((int)SocketError.ConnectionReset);
        });

        await options.ExecuteResolvedHandlerAsync(
            descriptor, new TestPacket(), connection, encryptedOnWire: false).AsTask();

        observedException.Should().BeNull();
        connection.FakeTcp.SentMessages.Should().BeEmpty();
    }

    /// <summary>
    /// A failure that is not a teardown signal stays a handler failure even when the connection closed meanwhile:
    /// the error hook still sees it.
    /// </summary>
    [Fact]
    public async Task ExecuteResolvedHandlerAsync_WhenHandlerFailsAfterConnectionDisposed_ReportsTheFailure()
    {
        Exception? observedException = null;
        FakeConnection connection = new();
        PacketDispatchOptions<TestPacket> options = new PacketDispatchOptions<TestPacket>()
            .WithErrorHandling((ex, _) => observedException = ex);
        PacketHandler<TestPacket> descriptor = PacketHandlerFactory.CreateDescriptor(async (_, _) =>
        {
            await Task.Yield();
            connection.Dispose();
            throw new InvalidOperationException("handler bug");
        });

        await options.ExecuteResolvedHandlerAsync(
            descriptor, new TestPacket(), connection, encryptedOnWire: false).AsTask();

        observedException.Should().BeOfType<InvalidOperationException>();
    }

    /// <summary>
    /// A connection that has not finished its handshake has no session key. When it calls a handler that requires
    /// encryption, its FAIL reply cannot be encrypted: it must go out in plain text instead of failing the dispatch
    /// (no reply, a CipherException reported to the error hook as if the handler had failed, and thrown back to the
    /// dispatcher).
    /// </summary>
    [Theory]
    [InlineData(PermissionLevel.USER, ProtocolReason.UNAUTHORIZED)]
    [InlineData(PermissionLevel.NONE, ProtocolReason.FORBIDDEN)]
    public async Task ExecuteResolvedHandlerAsync_WhenEncryptedHandlerIsCalledBeforeHandshake_SendsPlainFailReply(
        PermissionLevel required, ProtocolReason expectedReason)
    {
        Exception? observedException = null;
        PacketDispatchOptions<TestPacket> options = new PacketDispatchOptions<TestPacket>()
            .WithErrorHandling((ex, _) => observedException = ex);
        bool invoked = false;
        PacketHandler<TestPacket> descriptor = PacketHandlerFactory.CreateDescriptor(
            (_, _) =>
            {
                invoked = true;
                return new ValueTask<object?>((object?)null);
            },
            requireEncryption: true,
            permission: required);

        using FakeConnection connection = new() { Level = PermissionLevel.NONE, Algorithm = CipherSuiteType.Chacha20Poly1305 };

        await options.ExecuteResolvedHandlerAsync(
            descriptor, new TestPacket(), connection, encryptedOnWire: false).AsTask();

        invoked.Should().BeFalse();
        observedException.Should().BeNull("a denied request is not a handler failure");
        connection.ErrorCount.Should().Be(1);
        connection.FakeTcp.SentMessages.Should().ContainSingle("the client must still learn why its request was refused");
        Directive reply = Directive.Deserialize(connection.FakeTcp.SentMessages[0]);
        reply.Type.Should().Be(ControlType.FAIL);
        reply.Reason.Should().Be(expectedReason);
    }

    /// <summary>
    /// Once the handshake gave the connection a session key, the FAIL reply of a handler that requires encryption is
    /// still encrypted, like its responses.
    /// </summary>
    [Fact]
    public async Task ExecuteResolvedHandlerAsync_WhenEncryptedHandlerDeniesAKeyedConnection_SendsEncryptedFailReply()
    {
        PacketDispatchOptions<TestPacket> options = new();
        PacketHandler<TestPacket> descriptor = PacketHandlerFactory.CreateDescriptor(
            (_, _) => new ValueTask<object?>((object?)null), requireEncryption: true);

        byte[] key = new byte[32];
        for (int i = 0; i < key.Length; i++)
        {
            key[i] = (byte)(i + 1);
        }

        using FakeConnection connection = new() { Secret = new Bytes32(key), Algorithm = CipherSuiteType.Chacha20Poly1305 };

        await options.ExecuteResolvedHandlerAsync(
            descriptor, new TestPacket(), connection, encryptedOnWire: false).AsTask();

        IBufferLease frame = BufferLease.CopyFrom(connection.FakeTcp.SentMessages.Should().ContainSingle().Subject);
        IBufferLease original = frame;
        try
        {
            FramePipeline.TryProcessInbound(ref frame, connection.Secret.AsSpan(), connection.Algorithm, out uint? sequence)
                         .Should().BeTrue("the FAIL reply is sealed under the session key");
            sequence.Should().Be(1u);
            Directive.Deserialize(frame.Span).Reason.Should().Be(ProtocolReason.FORBIDDEN);
        }
        finally
        {
            if (!ReferenceEquals(frame, original))
            {
                frame.Dispose();
            }

            original.Dispose();
        }
    }

    /// <summary>
    /// A handler whose permission the connection does not hold is denied before it runs. Each denial must count
    /// toward the connection's error budget so MaxErrorThreshold can disconnect a peer that keeps probing.
    /// </summary>
    [Fact]
    public async Task ExecuteResolvedHandlerAsync_WhenPermissionDenied_CountsErrorAndSkipsHandler()
    {
        PacketDispatchOptions<TestPacket> options = new();
        bool invoked = false;
        PacketHandler<TestPacket> descriptor = PacketHandlerFactory.CreateDescriptor(
            (_, _) =>
            {
                invoked = true;
                return new ValueTask<object?>((object?)null);
            },
            permission: PermissionLevel.SYSTEM_ADMINISTRATOR);

        FakeConnection connection = new() { Level = PermissionLevel.NONE };
        try
        {
            await options.ExecuteResolvedHandlerAsync(
                descriptor, new TestPacket(), connection, encryptedOnWire: false).AsTask();

            Assert.False(invoked);
            Assert.Equal(1, connection.ErrorCount);
            Assert.NotEmpty(connection.FakeTcp.SentMessages);
        }
        finally
        {
            connection.Dispose();
        }
    }

    /// <summary>
    /// A handler the connection is allowed to run must not touch the error budget.
    /// </summary>
    [Fact]
    public async Task ExecuteResolvedHandlerAsync_WhenPermissionGranted_LeavesErrorCountUntouched()
    {
        PacketDispatchOptions<TestPacket> options = new();
        bool invoked = false;
        PacketHandler<TestPacket> descriptor = PacketHandlerFactory.CreateDescriptor(
            (_, _) =>
            {
                invoked = true;
                return new ValueTask<object?>((object?)null);
            },
            permission: PermissionLevel.ESTABLISHED);

        FakeConnection connection = new() { Level = PermissionLevel.ESTABLISHED };
        try
        {
            await options.ExecuteResolvedHandlerAsync(
                descriptor, new TestPacket(), connection, encryptedOnWire: false).AsTask();

            Assert.True(invoked);
            Assert.Equal(0, connection.ErrorCount);
        }
        finally
        {
            connection.Dispose();
        }
    }

    /// <summary>
    /// A packet that is not an instance of the handler's expected type is rejected with REQUEST_INVALID before the
    /// handler runs. Each rejection must count toward the connection's error budget.
    /// </summary>
    [Fact]
    public async Task ExecuteResolvedHandlerAsync_WhenPacketTypeMismatches_CountsErrorAndSkipsHandler()
    {
        PacketDispatchOptions<IPacket> options = new();
        bool invoked = false;
        PacketHandler<IPacket> descriptor = PacketHandlerFactory.CreateDescriptor<IPacket>(
            (_, _) =>
            {
                invoked = true;
                return new ValueTask<object?>((object?)null);
            },
            expectedPacketType: typeof(ValidatingPacket));

        FakeConnection connection = new();
        try
        {
            await options.ExecuteResolvedHandlerAsync(
                descriptor, new TestPacket(), connection, encryptedOnWire: false).AsTask();

            Assert.False(invoked);
            Assert.Equal(1, connection.ErrorCount);
            Assert.NotEmpty(connection.FakeTcp.SentMessages);
        }
        finally
        {
            connection.Dispose();
        }
    }

    /// <summary>
    /// A packet that fails <see cref="IPacketValidatable"/> is rejected with MALFORMED_PACKET before the handler runs.
    /// Each rejection must count toward the connection's error budget.
    /// </summary>
    [Fact]
    public async Task ExecuteResolvedHandlerAsync_WhenPacketValidationFails_CountsErrorAndSkipsHandler()
    {
        PacketDispatchOptions<ValidatingPacket> options = new();
        bool invoked = false;
        PacketHandler<ValidatingPacket> descriptor = PacketHandlerFactory.CreateDescriptor<ValidatingPacket>((_, _) =>
        {
            invoked = true;
            return new ValueTask<object?>((object?)null);
        });

        FakeConnection connection = new();
        try
        {
            await options.ExecuteResolvedHandlerAsync(
                descriptor, new ValidatingPacket(valid: false), connection, encryptedOnWire: false).AsTask();

            Assert.False(invoked);
            Assert.Equal(1, connection.ErrorCount);
            Assert.NotEmpty(connection.FakeTcp.SentMessages);
        }
        finally
        {
            connection.Dispose();
        }
    }

    /// <summary>
    /// A well-formed, correctly typed packet that passes validation must not touch the error budget.
    /// </summary>
    [Fact]
    public async Task ExecuteResolvedHandlerAsync_WhenPacketValid_LeavesErrorCountUntouched()
    {
        PacketDispatchOptions<ValidatingPacket> options = new();
        bool invoked = false;
        PacketHandler<ValidatingPacket> descriptor = PacketHandlerFactory.CreateDescriptor<ValidatingPacket>((_, _) =>
        {
            invoked = true;
            return new ValueTask<object?>((object?)null);
        });

        FakeConnection connection = new();
        try
        {
            await options.ExecuteResolvedHandlerAsync(
                descriptor, new ValidatingPacket(valid: true), connection, encryptedOnWire: false).AsTask();

            Assert.True(invoked);
            Assert.Equal(0, connection.ErrorCount);
        }
        finally
        {
            connection.Dispose();
        }
    }

    /// <summary>
    /// Area 4: ExecuteTerminalHandler calls ct.ThrowIfCancellationRequested() synchronously
    /// before invoking the handler — a context whose token is already cancelled must throw
    /// immediately without ever invoking the handler delegate.
    /// </summary>
    [Fact]
    public async Task ExecuteResolvedHandlerAsync_WithAlreadyCancelledToken_ThrowsWithoutInvokingHandler()
    {
        PacketDispatchOptions<TestPacket> options = new();
        bool invoked = false;
        PacketHandler<TestPacket> descriptor = PacketHandlerFactory.CreateDescriptor((_, _) =>
        {
            invoked = true;
            return new ValueTask<object?>((object?)null);
        });

        FakeConnection connection = new();
        using CancellationTokenSource cts = new();
        cts.Cancel();

        try
        {
            Func<Task> act = async () => await options.ExecuteResolvedHandlerAsync(
                descriptor, new TestPacket(), connection, encryptedOnWire: false, token: cts.Token).AsTask();

            await act.Should().ThrowAsync<OperationCanceledException>();
            invoked.Should().BeFalse("a pre-cancelled token must short-circuit before the handler runs");
        }
        finally
        {
            connection.Dispose();
        }
    }

    [Fact]
    public async Task ExecuteResolvedHandlerAsync_WithAlreadyCancelledToken_ReleasesPacket()
    {
        PacketDispatchOptions<DisposeCountingPacket> options = new();
        PacketHandler<DisposeCountingPacket> descriptor = PacketHandlerFactory.CreateDescriptor<DisposeCountingPacket>(
            (_, _) => new ValueTask<object?>((object?)null));

        DisposeCountingPacket packet = new();
        FakeConnection connection = new();
        using CancellationTokenSource cts = new();
        cts.Cancel();

        try
        {
            Func<Task> act = async () => await options.ExecuteResolvedHandlerAsync(
                descriptor, packet, connection, encryptedOnWire: false, token: cts.Token).AsTask();

            await act.Should().ThrowAsync<OperationCanceledException>();
            packet.DisposeCount.Should().Be(1, "the dispatcher owns the packet once it is handed over, even when dispatch is cancelled");
        }
        finally
        {
            connection.Dispose();
        }
    }

    [Fact]
    public async Task ExecuteResolvedHandlerAsync_WithSynchronousThrowingHandler_ReleasesPacket()
    {
        PacketDispatchOptions<DisposeCountingPacket> options = new();
        PacketHandler<DisposeCountingPacket> descriptor = PacketHandlerFactory.CreateDescriptor<DisposeCountingPacket>(
            (_, _) => throw new InvalidOperationException("sync boom"));

        DisposeCountingPacket packet = new();
        FakeConnection connection = new();

        try
        {
            Func<Task> act = async () => await options.ExecuteResolvedHandlerAsync(
                descriptor, packet, connection, encryptedOnWire: false).AsTask();

            await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("sync boom");
            packet.DisposeCount.Should().Be(1, "the dispatcher owns the packet once it is handed over, even when the handler throws");
        }
        finally
        {
            connection.Dispose();
        }
    }

    /// <summary>
    /// A handler returning <c>IAsyncEnumerable&lt;TResponse&gt;</c> must have every yielded item sent,
    /// with the LAST item (and only the last) marked <see cref="IPacketStreamable.IsEndOfStream"/> —
    /// the runtime, not the handler, owns that bookkeeping. Covers the synchronous-completion path
    /// (<c>ExecuteTerminalHandler</c>'s fast path into <c>SendHandlerResponseAsync</c>).
    /// </summary>
    [Fact]
    public async Task ExecuteResolvedHandlerAsync_WithSyncStreamHandler_SendsAllItemsAndFlagsOnlyLastAsEndOfStream()
    {
        PacketDispatchOptions<TestPacket> options = new();
        StreamTestPacket[] yielded = [new() { Value = 1 }, new() { Value = 2 }, new() { Value = 3 }];

        static async IAsyncEnumerable<StreamTestPacket> ToStream(StreamTestPacket[] items)
        {
            foreach (StreamTestPacket item in items)
            {
                yield return item;
            }

            await Task.CompletedTask;
        }

        PacketHandler<TestPacket> descriptor = PacketHandlerFactory.CreateDescriptor(
            (_, _) => new ValueTask<object?>(ToStream(yielded)));

        TestPacket request = new() { Header = new PacketHeader { SequenceId = 777 } };

        FakeConnection connection = new();
        try
        {
            await options.ExecuteResolvedHandlerAsync(
                descriptor, request, connection, encryptedOnWire: false).AsTask();

            connection.FakeTcp.SentMessages.Should().HaveCount(3,
                "every item the handler's stream yields must be sent as its own packet");
            yielded[0].IsEndOfStream.Should().BeFalse();
            yielded[1].IsEndOfStream.Should().BeFalse();
            yielded[2].IsEndOfStream.Should().BeTrue(
                "the runtime must mark the LAST yielded item as the end of the stream so the client's StreamAsync completes");

            // #392: every stream frame must go out via ReplyAsync (which echoes the request's
            // SequenceId onto response.Header in place before sending), not plain SendAsync —
            // otherwise a client's StreamAsync, which correlates replies by SequenceId, silently
            // discards every frame including the terminator. ReplyAsync mutates the same packet
            // instance that was yielded, so checking each item's Header.SequenceId after the send
            // proves which send path actually ran, without needing to decode wire bytes (this test's
            // StreamTestPacket.Serialize does not even emit a header).
            foreach (StreamTestPacket item in yielded)
            {
                item.Header.SequenceId.Should().Be(request.Header.SequenceId,
                    "every stream frame must echo the request's SequenceId so the client can correlate it");
            }
        }
        finally
        {
            connection.Dispose();
        }
    }

    /// <summary>
    /// Same contract as the synchronous test above, but for a handler that yields asynchronously
    /// (an <c>await</c> before the first item) — covers <c>AwaitHandlerAndRespondAsync</c>'s copy of
    /// the same stream branch.
    /// </summary>
    [Fact]
    public async Task ExecuteResolvedHandlerAsync_WithAsyncStreamHandler_SendsAllItemsAndFlagsOnlyLastAsEndOfStream()
    {
        PacketDispatchOptions<TestPacket> options = new();
        StreamTestPacket[] yielded = [new() { Value = 1 }, new() { Value = 2 }];

        static async IAsyncEnumerable<StreamTestPacket> ToStream(StreamTestPacket[] items)
        {
            foreach (StreamTestPacket item in items)
            {
                await Task.Yield();
                yield return item;
            }
        }

        PacketHandler<TestPacket> descriptor = PacketHandlerFactory.CreateDescriptor(async (_, _) =>
        {
            await Task.Yield();
            return (object?)ToStream(yielded);
        });

        FakeConnection connection = new();
        try
        {
            await options.ExecuteResolvedHandlerAsync(
                descriptor, new TestPacket(), connection, encryptedOnWire: false).AsTask();

            connection.FakeTcp.SentMessages.Should().HaveCount(2);
            yielded[0].IsEndOfStream.Should().BeFalse();
            yielded[1].IsEndOfStream.Should().BeTrue();
        }
        finally
        {
            connection.Dispose();
        }
    }

    /// <summary>
    /// When sending a stream item fails, the item the look-ahead already pulled from the enumerable is
    /// never sent, so the runtime must dispose it (pooled packets would otherwise leak).
    /// </summary>
    [Fact]
    public async Task ExecuteResolvedHandlerAsync_WhenStreamItemSendFails_DisposesPrefetchedItem()
    {
        PacketDispatchOptions<TestPacket> options = new();
        DisposableStreamPacket failing = new(throwOnSerialize: true);
        DisposableStreamPacket prefetched = new(throwOnSerialize: false);

        static async IAsyncEnumerable<DisposableStreamPacket> ToStream(DisposableStreamPacket first, DisposableStreamPacket second)
        {
            yield return first;
            yield return second;
            await Task.CompletedTask;
        }

        PacketHandler<TestPacket> descriptor = PacketHandlerFactory.CreateDescriptor(
            (_, _) => new ValueTask<object?>(ToStream(failing, prefetched)));

        FakeConnection connection = new();
        try
        {
            await options.ExecuteResolvedHandlerAsync(
                descriptor, new TestPacket(), connection, encryptedOnWire: false).AsTask();

            failing.SerializeAttempts.Should().BeGreaterThan(0, "the first item must have been sent");
            failing.IsDisposed.Should().BeTrue();
            prefetched.SerializeAttempts.Should().Be(0, "the stream stops at the failed send");
            prefetched.IsDisposed.Should().BeTrue(
                "the look-ahead item that will never be sent must still be released");
        }
        finally
        {
            connection.Dispose();
        }
    }

    private sealed class DisposableStreamPacket(bool throwOnSerialize) : IPacket, IPacketStreamable, IDisposable
    {
        public int Length => 1;

        public PacketHeader Header { get; set; }

        public bool IsEndOfStream { get; set; }

        public bool IsDisposed { get; private set; }

        public int SerializeAttempts { get; private set; }

        public byte[] Serialize()
        {
            this.SerializeAttempts++;
            return throwOnSerialize ? throw new InvalidOperationException("send failed") : [1];
        }

        public int Serialize(Span<byte> buffer)
        {
            this.SerializeAttempts++;
            if (throwOnSerialize)
            {
                throw new InvalidOperationException("send failed");
            }

            buffer[0] = 1;
            return 1;
        }

        public void Dispose() => this.IsDisposed = true;
    }

    private sealed class StreamTestPacket : IPacket, IPacketStreamable
    {
        public int Length => 1;

        public PacketHeader Header { get; set; }

        public bool IsEndOfStream { get; set; }

        public int Value { get; init; }

        public byte[] Serialize() => [(byte)Value];

        public int Serialize(Span<byte> buffer)
        {
            buffer[0] = (byte)Value;
            return 1;
        }
    }

    private sealed class DisposeCountingPacket : IPacket, IDisposable
    {
        private int _disposeCount;

        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public int Length => 0;
        public PacketHeader Header { get; set; }
        public byte[] Serialize() => [];
        public int Serialize(Span<byte> buffer) => 0;
        public void Dispose() => _ = Interlocked.Increment(ref _disposeCount);
    }

    private sealed class ValidatingPacket(bool valid) : IPacket, IPacketValidatable
    {
        public int Length => 0;
        public PacketHeader Header { get; set; }
        public byte[] Serialize() => [];
        public int Serialize(Span<byte> buffer) => 0;

        public bool Validate([System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out string? failureReason)
        {
            failureReason = valid ? null : "invalid";
            return valid;
        }
    }
}
