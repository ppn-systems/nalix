// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Security;
using Nalix.Codec.ProtocolFrames;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Handlers;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Handlers;

[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class SystemControlHandlersTests
{
    [Fact]
    public async Task HandleAsync_WithNullContext_ThrowsArgumentNullException()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(async () => await SystemControlHandlers.HandleAsync(null!).AsTask());
    }

    [Fact]
    public async Task HandleAsync_WithUnencryptedCipherUpdate_DisconnectsWithoutUpdatingAlgorithm()
    {
        using FakeConnection connection = new()
        {
            Algorithm = CipherSuiteType.Chacha20Poly1305,
            Level = PermissionLevel.ESTABLISHED
        };
        ConnectionRuntimeStateAccessor.SetHandshakeEstablished(connection, true);

        Control packet = new();
        packet.Initialize(ControlType.CIPHER_UPDATE, sequenceId: 1, reasonCode: (ProtocolReason)CipherSuiteType.Salsa20Poly1305);

        PacketContext<Control> context = PacketContextFactory.Create(packet, connection, encryptedOnWire: false);
        try
        {
            await SystemControlHandlers.HandleAsync(context);

            connection.Disconnected.Should().BeTrue("plaintext CIPHER_UPDATE must be rejected and disconnect the connection");
            connection.Algorithm.Should().Be(CipherSuiteType.Chacha20Poly1305, "algorithm must not be mutated by unencrypted CIPHER_UPDATE");
        }
        finally
        {
            context.Dispose();
        }
    }

    [Fact]
    public async Task HandleAsync_WithCipherUpdateToNoneSuite_DisconnectsWithoutUpdatingAlgorithm()
    {
        using FakeConnection connection = new()
        {
            Algorithm = CipherSuiteType.Chacha20Poly1305,
            Level = PermissionLevel.ESTABLISHED
        };
        ConnectionRuntimeStateAccessor.SetHandshakeEstablished(connection, true);

        Control packet = new();
        packet.Initialize(ControlType.CIPHER_UPDATE, sequenceId: 1, reasonCode: (ProtocolReason)CipherSuiteType.None);

        PacketContext<Control> context = PacketContextFactory.Create(packet, connection, encryptedOnWire: true);
        try
        {
            await SystemControlHandlers.HandleAsync(context);

            connection.Disconnected.Should().BeTrue("downgrade to CipherSuiteType.None must disconnect the connection");
            connection.Algorithm.Should().Be(CipherSuiteType.Chacha20Poly1305, "algorithm must not be downgraded to None");
        }
        finally
        {
            context.Dispose();
        }
    }

    [Theory]
    [InlineData(CipherSuiteType.Salsa20)]
    [InlineData(CipherSuiteType.Chacha20)]
    public async Task HandleAsync_WithCipherUpdateToNonAeadSuite_DisconnectsWithoutUpdatingAlgorithm(CipherSuiteType requested)
    {
        using FakeConnection connection = new()
        {
            Algorithm = CipherSuiteType.Chacha20Poly1305,
            Level = PermissionLevel.ESTABLISHED
        };
        ConnectionRuntimeStateAccessor.SetHandshakeEstablished(connection, true);

        Control packet = new();
        packet.Initialize(ControlType.CIPHER_UPDATE, sequenceId: 1, reasonCode: (ProtocolReason)requested);

        PacketContext<Control> context = PacketContextFactory.Create(packet, connection, encryptedOnWire: true);
        try
        {
            await SystemControlHandlers.HandleAsync(context);

            connection.Disconnected.Should().BeTrue("a non-AEAD suite carries no integrity protection and must be refused");
            connection.Algorithm.Should().Be(CipherSuiteType.Chacha20Poly1305, "algorithm must not be downgraded to a non-AEAD suite");
        }
        finally
        {
            context.Dispose();
        }
    }

    [Fact]
    public async Task HandleAsync_WithUnencryptedSessionRekey_DisconnectsWithoutSendingKeyAgreement()
    {
        using FakeConnection connection = new()
        {
            Algorithm = CipherSuiteType.Chacha20Poly1305,
            Level = PermissionLevel.ESTABLISHED
        };
        ConnectionRuntimeStateAccessor.SetHandshakeEstablished(connection, true);

        Control packet = new();
        packet.Initialize(ControlType.SESSION_REKEY, sequenceId: 1);

        PacketContext<Control> context = PacketContextFactory.Create(packet, connection, encryptedOnWire: false);
        try
        {
            await SystemControlHandlers.HandleAsync(context);

            connection.Disconnected.Should().BeTrue("unencrypted SESSION_REKEY must disconnect the connection");
            connection.FakeTcp.SentMessages.Should().BeEmpty("unencrypted SESSION_REKEY must not trigger key agreement");
        }
        finally
        {
            context.Dispose();
        }
    }

    [Fact]
    public async Task HandleAsync_WithRapidDuplicatePowAndPublicKeyRequests_RateLimitsDuplicatesViaDirectiveGuard()
    {
        using FakeConnection connection = new();

        Control powReq = new();
        powReq.Initialize(ControlType.POW_REQUEST, sequenceId: 1);

        using (PacketContext<Control> ctx1 = PacketContextFactory.Create(powReq, connection, encryptedOnWire: false))
        using (PacketContext<Control> ctx2 = PacketContextFactory.Create(powReq, connection, encryptedOnWire: false))
        {
            await SystemControlHandlers.HandleAsync(ctx1);
            await SystemControlHandlers.HandleAsync(ctx2);
        }

        connection.FakeTcp.SentMessages.Should().HaveCount(1, "rapid duplicate POW_REQUEST on the same connection must be rate-limited");

        Control pubKeyReq = new();
        pubKeyReq.Initialize(ControlType.PUBLIC_KEY_REQUEST, sequenceId: 2);

        using (PacketContext<Control> ctx3 = PacketContextFactory.Create(pubKeyReq, connection, encryptedOnWire: false))
        using (PacketContext<Control> ctx4 = PacketContextFactory.Create(pubKeyReq, connection, encryptedOnWire: false))
        {
            await SystemControlHandlers.HandleAsync(ctx3);
            await SystemControlHandlers.HandleAsync(ctx4);
        }

        connection.FakeTcp.SentMessages.Should().HaveCount(2,
            "first PUBLIC_KEY_REQUEST must succeed after POW_REQUEST, while rapid duplicate PUBLIC_KEY_REQUEST must be rate-limited");
    }

    [Fact]
    public async Task DatagramTicketHandlers_WhenRequestIsPlaintext_RefusesEvenWhenAuthenticated()
    {
        byte[] secretBytes = new byte[32];
        secretBytes[0] = 0x99;
        using FakeConnection connection = new()
        {
            Secret = new Nalix.Abstractions.Primitives.Bytes32(secretBytes),
            Level = PermissionLevel.ESTABLISHED
        };
        ConnectionRuntimeStateAccessor.SetHandshakeEstablished(connection, true);

        NSubstitute.Substitute.For<Nalix.Abstractions.Networking.Datagrams.IDatagramTicketIssuer>();
        var issuer = NSubstitute.Substitute.For<Nalix.Abstractions.Networking.Datagrams.IDatagramTicketIssuer>();
        Nalix.Framework.Injection.InstanceManager.Instance.Register<Nalix.Abstractions.Networking.Datagrams.IDatagramTicketIssuer>(issuer);

        try
        {
            DatagramTicket packet = new();
            packet.InitializeRequest();

            using PacketContext<DatagramTicket> context = PacketContextFactory.Create(packet, connection, encryptedOnWire: false);
            await DatagramTicketHandlers.HandleAsync(context);

            Assert.Single(connection.FakeTcp.SentMessages);
            using DatagramTicket reply = DatagramTicket.Deserialize(connection.FakeTcp.SentMessages[0]);
            Assert.Equal(DatagramTicketStage.RESPONSE, reply.Stage);
            Assert.NotEqual(ProtocolReason.NONE, reply.Reason);
        }
        finally
        {
            _ = Nalix.Framework.Injection.InstanceManager.Instance.RemoveInstance(
                typeof(Nalix.Abstractions.Networking.Datagrams.IDatagramTicketIssuer));
        }
    }

    [Fact]
    public async Task DatagramTicketHandlers_WhenEncryptedAndAuthenticated_IssuesEncryptedTicket()
    {
        byte[] secretBytes = new byte[32];
        secretBytes[0] = 0x55;
        using FakeConnection connection = new()
        {
            Secret = new Nalix.Abstractions.Primitives.Bytes32(secretBytes),
            Algorithm = CipherSuiteType.Chacha20Poly1305,
            Level = PermissionLevel.ESTABLISHED
        };
        ConnectionRuntimeStateAccessor.SetHandshakeEstablished(connection, true);

        var expectedTicket = new Nalix.Abstractions.Networking.Datagrams.DatagramTicketInfo
        {
            ConnectionId = 42,
            Port = 5555,
            ExpiresInSeconds = 30
        };
        var issuer = NSubstitute.Substitute.For<Nalix.Abstractions.Networking.Datagrams.IDatagramTicketIssuer>();
        _ = NSubstitute.SubstituteExtensions.Returns(
            issuer.IssueTicket(connection, NSubstitute.Arg.Any<Action<Nalix.Abstractions.Networking.IConnection>>()),
            expectedTicket);
        Nalix.Framework.Injection.InstanceManager.Instance.Register<Nalix.Abstractions.Networking.Datagrams.IDatagramTicketIssuer>(issuer);

        try
        {
            DatagramTicket packet = new();
            packet.InitializeRequest();

            using PacketContext<DatagramTicket> context = PacketContextFactory.Create(packet, connection, encryptedOnWire: true);
            await DatagramTicketHandlers.HandleAsync(context);

            Assert.Single(connection.FakeTcp.SentMessages);
            using var lease = Nalix.Environment.Memory.BufferLease.CopyFrom(connection.FakeTcp.SentMessages[0]);
            Nalix.Abstractions.IBufferLease current = lease;
            Assert.True(Nalix.Codec.Transforms.FramePipeline.TryProcessInbound(
                ref current, secretBytes, CipherSuiteType.Chacha20Poly1305, out _));
            try
            {
                using DatagramTicket reply = DatagramTicket.Deserialize(current.Span);
                Assert.Equal(DatagramTicketStage.RESPONSE, reply.Stage);
                Assert.Equal(ProtocolReason.NONE, reply.Reason);
                Assert.Equal((uint)42, reply.ToTicketInfo().ConnectionId);
            }
            finally
            {
                if (!ReferenceEquals(current, lease))
                {
                    current.Dispose();
                }
            }
        }
        finally
        {
            _ = Nalix.Framework.Injection.InstanceManager.Instance.RemoveInstance(
                typeof(Nalix.Abstractions.Networking.Datagrams.IDatagramTicketIssuer));
        }
    }

    [Fact]
    public async Task HandleAsync_RekeyAndCipherUpdate_WaitsForSendLockBeforeMutatingState()
    {
        byte[] initialSecret = new byte[32];
        initialSecret[0] = 0x11;
        using FakeConnection connection = new()
        {
            Secret = new Nalix.Abstractions.Primitives.Bytes32(initialSecret),
            Algorithm = CipherSuiteType.Chacha20Poly1305,
            Level = PermissionLevel.ESTABLISHED
        };
        ConnectionRuntimeStateAccessor.SetHandshakeEstablished(connection, true);
        _ = connection.Transport.NextSendSequence();

        IAsyncDisposable heldLock = await connection.Transport.AcquireSendLockAsync();
        ValueTask rekeyTask;
        try
        {
            Control rekey = new();
            rekey.Initialize(ControlType.SESSION_REKEY, sequenceId: 7);
            using PacketContext<Control> context = PacketContextFactory.Create(rekey, connection, encryptedOnWire: true);

            rekeyTask = SystemControlHandlers.HandleAsync(context);
            await Task.Delay(50);

            // While another outbound send owns the send lock, Secret and SendSequence must NOT mutate yet.
            Assert.Equal(initialSecret, connection.Secret.ToByteArray());
            Assert.Equal((uint)1, connection.Transport.CurrentSendSequence);
        }
        finally
        {
            await heldLock.DisposeAsync();
        }

        await rekeyTask;
        Assert.NotEqual(initialSecret, connection.Secret.ToByteArray());
        Assert.Equal((uint)0, connection.Transport.CurrentSendSequence);
        Assert.Single(connection.FakeTcp.SentMessages);

        // Also cover CIPHER_UPDATE send-lock synchronization.
        IAsyncDisposable lock2 = await connection.Transport.AcquireSendLockAsync();
        ValueTask cipherTask;
        try
        {
            Control update = new();
            update.Initialize(ControlType.CIPHER_UPDATE, sequenceId: 8, reasonCode: (ProtocolReason)CipherSuiteType.Salsa20Poly1305);
            using PacketContext<Control> updateCtx = PacketContextFactory.Create(update, connection, encryptedOnWire: true);

            cipherTask = SystemControlHandlers.HandleAsync(updateCtx);
            await Task.Delay(40);
            Assert.Equal(CipherSuiteType.Chacha20Poly1305, connection.Algorithm);
        }
        finally
        {
            await lock2.DisposeAsync();
        }

        await cipherTask;
        Assert.Equal(CipherSuiteType.Salsa20Poly1305, connection.Algorithm);
        Assert.Equal(2, connection.FakeTcp.SentMessages.Count);
    }
}
