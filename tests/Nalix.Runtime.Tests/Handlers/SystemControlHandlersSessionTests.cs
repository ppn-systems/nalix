// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Networking.Sessions;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.ProtocolFrames;
using Nalix.Framework.Injection;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Handlers;
using Nalix.Runtime.Sessions;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Handlers;

[Collection(TestCollections.ProcessWideServices)]
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class SystemControlHandlersSessionTests : IDisposable
{
    private readonly InMemorySessionStore _store = new();
    private readonly SessionService _sessionService;

    public SystemControlHandlersSessionTests()
    {
        _sessionService = new SessionService(store: _store);
        InstanceManager.Instance.Register<ISessionService>(_sessionService);
        SystemControlHandlers.__InitializeDependencies();
    }

    public void Dispose()
    {
        _ = InstanceManager.Instance.RemoveInstance(typeof(ISessionService));
        SystemControlHandlers.__InitializeDependencies();
        _sessionService.Dispose();
    }

    [Fact]
    public async Task HandleAsync_WhenSessionRekeyed_SavesSessionWithNewSecret()
    {
        using FakeConnection connection = await CreateSavedConnectionAsync(0x31);
        Bytes32 handshakeSecret = connection.Secret;

        Control rekey = new();
        rekey.Initialize(ControlType.SESSION_REKEY, sequenceId: 3);
        using (PacketContext<Control> context = PacketContextFactory.Create(rekey, connection, encryptedOnWire: true))
        {
            await SystemControlHandlers.HandleAsync(context);
        }

        Assert.NotEqual(handshakeSecret, connection.Secret);

        // A resume is checked against the stored snapshot, so it must hold the key the client now uses.
        using SessionScope scope = await _sessionService.ConsumeAsync(connection.ConnectionId);
        Assert.NotNull(scope.Value);
        Assert.Equal(connection.Secret, scope.Value.Snapshot.Secret);
    }

    [Fact]
    public async Task HandleAsync_WhenCipherUpdated_SavesSessionWithNewAlgorithm()
    {
        using FakeConnection connection = await CreateSavedConnectionAsync(0x32);

        Control update = new();
        update.Initialize(ControlType.CIPHER_UPDATE, sequenceId: 4, reasonCode: (ProtocolReason)CipherSuiteType.Salsa20Poly1305);
        using (PacketContext<Control> context = PacketContextFactory.Create(update, connection, encryptedOnWire: true))
        {
            await SystemControlHandlers.HandleAsync(context);
        }

        using SessionScope scope = await _sessionService.ConsumeAsync(connection.ConnectionId);
        Assert.NotNull(scope.Value);
        Assert.Equal(CipherSuiteType.Salsa20Poly1305, scope.Value.Snapshot.Algorithm);
    }

    [Fact]
    public async Task HandleAsync_WhenAckSendIsPending_SavesSessionAfterAck()
    {
        using FakeConnection connection = await CreateSavedConnectionAsync(0x33);

        // Hold the send lock so the acknowledgement, and the save after it, complete asynchronously.
        IAsyncDisposable heldLock = await connection.Transport.AcquireSendLockAsync();
        ValueTask pending;
        Control rekey = new();
        rekey.Initialize(ControlType.SESSION_REKEY, sequenceId: 5);
        using PacketContext<Control> context = PacketContextFactory.Create(rekey, connection, encryptedOnWire: true);
        try
        {
            pending = SystemControlHandlers.HandleAsync(context);
            Assert.False(pending.IsCompleted);
        }
        finally
        {
            await heldLock.DisposeAsync();
        }

        await pending;

        using SessionScope scope = await _sessionService.ConsumeAsync(connection.ConnectionId);
        Assert.NotNull(scope.Value);
        Assert.Equal(connection.Secret, scope.Value.Snapshot.Secret);
    }

    private async Task<FakeConnection> CreateSavedConnectionAsync(byte seed)
    {
        byte[] secret = new byte[32];
        secret[0] = seed;

        FakeConnection connection = new()
        {
            Secret = new Bytes32(secret),
            Algorithm = CipherSuiteType.Chacha20Poly1305,
            Level = PermissionLevel.ESTABLISHED
        };
        ConnectionRuntimeStateAccessor.SetHandshakeEstablished(connection, true);

        // The handshake saves the session once it is established.
        await _sessionService.SaveSessionAsync(connection);
        return connection;
    }
}
