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
using Nalix.Codec.ProtocolFrames;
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
        }), Arg.Any<CancellationToken>()).Returns(ValueTask.CompletedTask);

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
}
