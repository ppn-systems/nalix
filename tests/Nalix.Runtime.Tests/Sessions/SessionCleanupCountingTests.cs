// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Sessions;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Environment.Sequencing;
using Nalix.Runtime.Internal.Sessions;
using Nalix.Runtime.Sessions;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Sessions;

/// <summary>The removal of a stored copy as its connection closes, and what it adds to the report.</summary>
[Collection(TestCollections.ProcessWideServices)]
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class SessionCleanupCountingTests
{
    private sealed class RecordingStore(bool fail) : ISessionStore
    {
        private readonly InMemorySessionStore _inner = new();
        private int _consumes;

        public int Consumes => Volatile.Read(ref _consumes);

        public SessionEntry? Removed { get; private set; }

        public ValueTask StoreAsync(SessionEntry entry, CancellationToken cancellationToken = default)
        {
            this.Removed = entry;
            return _inner.StoreAsync(entry, cancellationToken);
        }

        public async ValueTask<SessionScope> ConsumeAsync(
            ulong sessionToken, Func<SessionEntry, bool>? predicate = null, CancellationToken cancellationToken = default)
        {
            _ = Interlocked.Increment(ref _consumes);
            await Task.Yield();
            return fail ? throw new IOException("store down") : await _inner.ConsumeAsync(sessionToken, predicate, cancellationToken);
        }
    }

    private sealed class RecordingService(bool fail) : ISessionService
    {
        private int _consumes;

        public int Consumes => Volatile.Read(ref _consumes);

        public ValueTask SaveSessionAsync(IConnection connection, CancellationToken cancellationToken = default) => default;

        public ValueTask<SessionScope> ConsumeAsync(
            ulong sessionToken, Func<SessionEntry, bool>? predicate = null, CancellationToken cancellationToken = default)
        {
            _ = Interlocked.Increment(ref _consumes);
            return fail ? throw new IOException("store down") : ValueTask.FromResult(new SessionScope(null));
        }

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task ConnectionClosed_WithTheBuiltInStore_CountsADiscardAndNoConsume()
    {
        InMemorySessionStore store = new();
        using SessionService service = new(store: store);
        FakeConnection connection = await SaveAsync(service);

        connection.RaiseConnectionClosed();

        JsonElement report = SessionReport.Read(store);
        Assert.Equal((0L, 0L, 0L), SessionReport.Consumes(service));
        Assert.Equal(0, report.GetProperty("TotalConsumed").GetInt64());
        Assert.Equal(1, report.GetProperty("TotalDiscarded").GetInt64());
        Assert.Equal(0, report.GetProperty("ActiveSessions").GetInt64());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectionClosed_WithACustomStore_ConsumesOnceAndCountsNoConsume(bool fail)
    {
        RecordingStore store = new(fail);
        using SessionService service = new(store: store);
        FakeConnection connection = await SaveAsync(service);

        connection.RaiseConnectionClosed();
        await WaitUntilAsync(() => fail ? IsRefused(connection) : SessionLedger.Find(connection.ConnectionId) is null);

        Assert.Equal(1, store.Consumes);
        Assert.Equal((0L, 0L, 0L), SessionReport.Consumes(service));
        if (!fail)
        {
            // The removed entry went back to its pool.
            Assert.Null(store.Removed!.Snapshot.Attributes);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectionClosed_WithACustomService_ConsumesOnce(bool fail)
    {
        using RecordingService service = new(fail);
        FakeConnection connection = await SaveAsync(service);

        connection.RaiseConnectionClosed();

        Assert.Equal(1, service.Consumes);
        Assert.Equal(fail, IsRefused(connection));
    }

    [Fact]
    public async Task ConsumeAsync_WhenCalledByTheApplicationWithoutPredicate_CountsOneAttempt()
    {
        using SessionService service = new(store: new InMemorySessionStore());
        FakeConnection connection = await SaveAsync(service);

        using SessionScope first = await service.ConsumeAsync(connection.ConnectionId);
        using SessionScope second = await service.ConsumeAsync(connection.ConnectionId);

        Assert.Equal((2L, 1L, 1L), SessionReport.Consumes(service));
    }

    private static bool IsRefused(FakeConnection connection)
        => SessionLedger.Find(connection.ConnectionId) is { IsUsed: true };

    private static async Task<FakeConnection> SaveAsync(ISessionService service)
    {
        byte[] secret = new byte[Bytes32.Size];
        secret[0] = 0x42;
        FakeConnection connection = new(new FakeTransport(new SequenceCounter(), new SequenceCounter()))
        {
            Secret = new Bytes32(secret),
            Algorithm = CipherSuiteType.Chacha20Poly1305,
        };
        ConnectionRuntimeStateAccessor.SetHandshakeEstablished(connection, true);
        await SessionLedger.SaveAsync(service, connection);
        return connection;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(15));
        while (!condition())
        {
            deadline.Token.ThrowIfCancellationRequested();
            await Task.Yield();
        }
    }
}
