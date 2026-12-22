// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Middleware;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Security;
using Nalix.Codec.ProtocolFrames;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Internal.Compilation;
using Nalix.Runtime.Middleware.Standard;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;
using Nalix.Runtime.Routing;

namespace Nalix.Runtime.Tests.Middleware.Standard;

[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class TimeoutMiddlewareTests
{
    /// <summary>
    /// A handler exceeding the configured <see cref="PacketTimeoutAttribute"/>
    /// timeout must be interrupted and cause a TIMEOUT directive to be sent.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_WhenHandlerExceedsTimeout_SendsTimeoutDirective()
    {
        PacketDispatchOptions<IPacket> options = new PacketDispatchOptions<IPacket>()
            .WithMiddleware(new TimeoutMiddleware());

        // The handler only finishes once the test has seen the directive. A fixed delay (it was 5 s) raced the 50 ms
        // timer: with the thread pool starved by the rest of the suite, both callbacks ran late and the handler
        // could complete first, so no timeout was reported.
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PacketHandler<IPacket> descriptor = PacketHandlerFactory.CreateDescriptor<IPacket>(
            async (_, _) =>
            {
                await gate.Task;
                return (object?)null;
            },
            timeoutMs: 50);

        FakeConnection connection = new();
        try
        {
            Task dispatch = options.ExecuteResolvedHandlerAsync(
                descriptor, new TestPacket(), connection, encryptedOnWire: false).AsTask();

            long deadline = System.Environment.TickCount64 + 30_000;
            while (connection.FakeTcp.SentMessages.Count == 0 && System.Environment.TickCount64 < deadline)
            {
                await Task.Delay(10);
            }

            connection.FakeTcp.SentMessages.Should().NotBeEmpty(
                "a handler exceeding its configured timeout must cause a TIMEOUT directive to be sent");

            gate.SetResult();
            await dispatch.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            gate.TrySetResult();
            connection.Dispose();
        }
    }

    /// <summary>
    /// A handler only gets the context, so once its <see cref="PacketTimeoutAttribute"/> timeout expires it must see
    /// that through <see cref="IPacketContext{TPacket}.CancellationToken"/>. Otherwise it keeps running, and the
    /// dispatch, which waits for it before recycling the context, never finishes.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_WhenHandlerExceedsTimeout_HandlerSeesCancellationThroughContextToken()
    {
        PacketDispatchOptions<IPacket> options = new PacketDispatchOptions<IPacket>()
            .WithMiddleware(new TimeoutMiddleware());

        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> observed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PacketHandler<IPacket> descriptor = PacketHandlerFactory.CreateDescriptor<IPacket>(
            async (_, ctx) =>
            {
                Task cancelled = Task.Delay(Timeout.Infinite, ctx.CancellationToken);
                Task done = await Task.WhenAny(cancelled, release.Task);
                _ = observed.TrySetResult(ReferenceEquals(done, cancelled));
                ctx.CancellationToken.ThrowIfCancellationRequested();
                return (object?)null;
            },
            timeoutMs: 50);

        FakeConnection connection = new();
        try
        {
            Task dispatch = options.ExecuteResolvedHandlerAsync(
                descriptor, new TestPacket(), connection, encryptedOnWire: false).AsTask();

            Task first = await Task.WhenAny(observed.Task, Task.Delay(TimeSpan.FromSeconds(30)));
            first.Should().BeSameAs(observed.Task, "the handler must learn that its timeout expired");
            (await observed.Task).Should().BeTrue();

            await dispatch.WaitAsync(TimeSpan.FromSeconds(30));
            connection.FakeTcp.SentMessages.Should().NotBeEmpty("the TIMEOUT directive is still sent");
        }
        finally
        {
            _ = release.TrySetResult();
            connection.Dispose();
        }
    }

    /// <summary>
    /// Cancellation of the caller-supplied root token (not the internal timeout CTS) must propagate
    /// as <see cref="OperationCanceledException"/> to the caller, and must not be misreported as a
    /// TIMEOUT directive.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_WhenOuterTokenCancelled_DoesNotSendTimeoutDirective()
    {
        PacketDispatchOptions<IPacket> options = new PacketDispatchOptions<IPacket>()
            .WithMiddleware(new TimeoutMiddleware());

        using CancellationTokenSource outerCts = new();

        PacketHandler<IPacket> descriptor = PacketHandlerFactory.CreateDescriptor<IPacket>(
            async (_, _) =>
            {
                outerCts.Cancel();
                await Task.Delay(TimeSpan.FromSeconds(5), outerCts.Token);
                return (object?)null;
            },
            timeoutMs: 60_000);

        FakeConnection connection = new();
        try
        {
            Func<Task> act = async () => await options.ExecuteResolvedHandlerAsync(
                descriptor, new TestPacket(), connection, encryptedOnWire: false, token: outerCts.Token).AsTask();

            await act.Should().ThrowAsync<OperationCanceledException>();
            connection.FakeTcp.SentMessages.Should().BeEmpty(
                "cancellation of the outer context token (not the internal timeout CTS) must not be reported as a TIMEOUT directive");
        }
        finally
        {
            connection.Dispose();
        }
    }

    /// <summary>
    /// A middleware ordered after <see cref="TimeoutMiddleware"/> can only continue with the context token, as the
    /// built-in ones do. The timeout must still reach the handler through it.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_WhenLaterMiddlewareForwardsContextToken_StillSendsTimeoutDirective()
    {
        PacketDispatchOptions<IPacket> options = new PacketDispatchOptions<IPacket>()
            .WithMiddleware(new TimeoutMiddleware())
            .WithMiddleware(new LatePassThroughMiddleware());

        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        PacketHandler<IPacket> descriptor = PacketHandlerFactory.CreateDescriptor<IPacket>(
            async (_, _) =>
            {
                await gate.Task;
                return (object?)null;
            },
            timeoutMs: 50);

        FakeConnection connection = new();
        try
        {
            Task dispatch = options.ExecuteResolvedHandlerAsync(
                descriptor, new TestPacket(), connection, encryptedOnWire: false).AsTask();

            long deadline = System.Environment.TickCount64 + 30_000;
            while (connection.FakeTcp.SentMessages.Count == 0 && System.Environment.TickCount64 < deadline)
            {
                await Task.Delay(10);
            }

            connection.FakeTcp.SentMessages.Should().NotBeEmpty(
                "a middleware after TimeoutMiddleware must not drop the timeout token on its way to the handler");

            gate.SetResult();
            await dispatch.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            gate.TrySetResult();
            connection.Dispose();
        }
    }

    /// <summary>
    /// A connection that has not finished its handshake has no session key, so the TIMEOUT reply for a handler that
    /// requires encryption (here held up by a slow later middleware, before the dispatcher's own encryption check)
    /// cannot be encrypted. It must go out in plain text instead of throwing the refused encrypted send out of the
    /// middleware, which left the client with no reply.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_WhenEncryptedHandlerTimesOutBeforeHandshake_SendsPlainTimeoutReply()
    {
        using FakeConnection connection = new() { Algorithm = CipherSuiteType.Chacha20Poly1305 };

        await TimeOutEncryptedHandlerAsync(connection);

        connection.FakeTcp.SentMessages.Should().ContainSingle("the client must still learn that its request timed out");
        Directive reply = Directive.Deserialize(connection.FakeTcp.SentMessages[0]);
        reply.Type.Should().Be(ControlType.TIMEOUT);
        reply.Reason.Should().Be(ProtocolReason.TIMEOUT);
    }

    /// <summary>
    /// Once the handshake gave the connection a session key, the TIMEOUT reply for a handler that requires encryption
    /// is still encrypted, like its responses.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_WhenEncryptedHandlerTimesOutOnAKeyedConnection_SendsEncryptedTimeoutReply()
    {
        using FakeConnection connection = new() { Algorithm = CipherSuiteType.Chacha20Poly1305 };
        SealedFrames.GiveSessionKey(connection);

        await TimeOutEncryptedHandlerAsync(connection);

        byte[] message = connection.FakeTcp.SentMessages.Should().ContainSingle().Subject;
        Directive? reply = SealedFrames.OpenDirective(connection, message);
        reply.Should().NotBeNull("the reply is sealed under the session key");
        reply!.Reason.Should().Be(ProtocolReason.TIMEOUT);
    }

    private static async Task TimeOutEncryptedHandlerAsync(FakeConnection connection)
    {
        using PacketContext<IPacket> context = PacketContextFactory.Create<IPacket>(
            new TestPacket(),
            connection,
            metadata: new PacketMetadata(
                new PacketOpcodeAttribute(1),
                timeout: new PacketTimeoutAttribute(50),
                permission: null,
                encryption: new PacketEncryptionAttribute(true),
                rateLimit: null));

        await new TimeoutMiddleware().InvokeAsync(
            context, static token => new ValueTask(Task.Delay(Timeout.Infinite, token))).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
    }

    [MiddlewareOrder(100)]
    [MiddlewareStage(MiddlewareStage.Inbound)]
    private sealed class LatePassThroughMiddleware : IPacketMiddleware<IPacket>
    {
        public ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next)
            => next(context.CancellationToken);
    }
}
