// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.ProtocolFrames;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Middleware.Standard;
using Nalix.Runtime.Tests.TestSupport;
using NSubstitute;
using Xunit;

namespace Nalix.Runtime.Tests.Middleware.Standard;

// The deny path resolves the process-wide DirectiveGuard options.
[Collection(TestCollections.ProcessWideServices)]
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class PermissionMiddlewareTests
{
    private const ushort EncryptedOpCode = 0x4D22;

    /// <summary>
    /// The UNAUTHORIZED FAIL carries the denied opcode in Arg0, like the rate-limit and dispatch FAIL senders, and
    /// leaves Arg2 (the remaining credit for RATE_LIMITED) at 0. The SDK reads Arg0 as the rejected opcode and Arg2
    /// as the credit.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_WhenDenied_SendsTheOpCodeInArg0AndNoCredit()
    {
        const ushort OpCode = 0x4D21;
        PermissionMiddleware middleware = new();

        using FakeConnection connection = new();
        uint? arg0 = null;
        ushort? arg2 = null;
        ProtocolReason? reason = null;
        IPacketSender sender = Substitute.For<IPacketSender>();
        _ = sender.SendAsync(Arg.Do<IPacket>(p =>
        {
            if (p is Directive d)
            {
                // Read now: the directive goes back to its pool once the send completes.
                arg0 = d.Arg0;
                arg2 = d.Arg2;
                reason = d.Reason;
            }
        }), Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(ValueTask.CompletedTask);

        IPacketContext<IPacket> context = Substitute.For<IPacketContext<IPacket>>();
        _ = context.Connection.Returns(connection);
        _ = context.Packet.Returns(new TestPacket { Header = new PacketHeader { OpCode = OpCode } });
        _ = context.Sender.Returns(sender);
        _ = context.Attributes.Returns(new PacketMetadata(
            new PacketOpcodeAttribute(OpCode), timeout: null, permission: null, encryption: null, rateLimit: null));
        _ = context.CancellationToken.Returns(CancellationToken.None);

        bool nextCalled = false;
        await middleware.InvokeAsync(context, _ =>
        {
            nextCalled = true;
            return ValueTask.CompletedTask;
        });

        nextCalled.Should().BeFalse("a handler without a permission attribute is denied");
        reason.Should().Be(ProtocolReason.UNAUTHORIZED);
        arg0.Should().Be(OpCode);
        arg2.Should().Be(0);
    }

    /// <summary>
    /// A connection that has not finished its handshake has no session key, so the UNAUTHORIZED reply for a handler
    /// that requires encryption cannot be encrypted. It must go out in plain text: an encrypted send is refused and the
    /// client would get no reply at all and wait for its own timeout.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_WhenEncryptedHandlerIsDeniedBeforeHandshake_SendsPlainUnauthorizedReply()
    {
        using FakeConnection connection = new() { Level = PermissionLevel.NONE, Algorithm = CipherSuiteType.Chacha20Poly1305 };

        await DenyEncryptedHandlerAsync(connection);

        connection.FakeTcp.SentMessages.Should().ContainSingle("the client must still learn why its request was refused");
        Directive reply = Directive.Deserialize(connection.FakeTcp.SentMessages[0]);
        reply.Type.Should().Be(ControlType.FAIL);
        reply.Reason.Should().Be(ProtocolReason.UNAUTHORIZED);
        reply.Arg0.Should().Be(EncryptedOpCode);
    }

    /// <summary>
    /// Once the handshake gave the connection a session key, the UNAUTHORIZED reply for a handler that requires
    /// encryption is still encrypted, like its responses.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_WhenEncryptedHandlerDeniesAKeyedConnection_SendsEncryptedUnauthorizedReply()
    {
        using FakeConnection connection = new() { Level = PermissionLevel.NONE, Algorithm = CipherSuiteType.Chacha20Poly1305 };
        SealedFrames.GiveSessionKey(connection);

        await DenyEncryptedHandlerAsync(connection);

        byte[] message = connection.FakeTcp.SentMessages.Should().ContainSingle().Subject;
        Directive? reply = SealedFrames.OpenDirective(connection, message);
        reply.Should().NotBeNull("the reply is sealed under the session key");
        reply!.Reason.Should().Be(ProtocolReason.UNAUTHORIZED);
    }

    /// <summary>
    /// Every refused request is answered, also when several are refused within one cooldown: each caller waits for the
    /// answer that carries its own sequence id.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_WhenSeveralRequestsAreDeniedAtOnce_AnswersEachSequenceId()
    {
        using FakeConnection connection = new() { Level = PermissionLevel.NONE, Algorithm = CipherSuiteType.Chacha20Poly1305 };

        await DenyEncryptedHandlerAsync(connection, sequenceId: 11);
        await DenyEncryptedHandlerAsync(connection, sequenceId: 12);
        await DenyEncryptedHandlerAsync(connection, sequenceId: 13);

        connection.FakeTcp.SentMessages.ConvertAll(static message => Directive.Deserialize(message).SequenceId)
            .Should().Equal(11, 12, 13);
    }

    private static async Task DenyEncryptedHandlerAsync(FakeConnection connection, ushort sequenceId = 0)
    {
        PermissionMiddleware middleware = new();
        using PacketContext<IPacket> context = PacketContextFactory.Create<IPacket>(
            new TestPacket { Header = new PacketHeader { OpCode = EncryptedOpCode, SequenceId = sequenceId } },
            connection,
            metadata: new PacketMetadata(
                new PacketOpcodeAttribute(EncryptedOpCode),
                timeout: null,
                permission: new PacketPermissionAttribute(PermissionLevel.USER),
                encryption: new PacketEncryptionAttribute(true),
                rateLimit: null));

        bool nextCalled = false;
        await middleware.InvokeAsync(context, _ =>
        {
            nextCalled = true;
            return ValueTask.CompletedTask;
        });

        nextCalled.Should().BeFalse("the connection does not hold the handler's permission");
    }
}
