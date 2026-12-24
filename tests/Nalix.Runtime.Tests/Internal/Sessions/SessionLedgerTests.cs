// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Sessions;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Network.Connections;
using Nalix.Runtime.Internal.Sessions;
using Nalix.Runtime.Sessions;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Internal.Sessions;

[Collection(TestCollections.ProcessWideServices)]
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class SessionLedgerTests
{
    private const int Connections = 1000;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveAsync_AfterConnectionsClose_KeepsNoEntry(bool withObserver)
    {
        InMemorySessionStore store = new();
        using SessionService service = new(store: store);
        using ConnectionHub hub = new();
        using SessionPersistenceObserver? observer = withObserver ? new SessionPersistenceObserver(hub, service) : null;
        List<ulong> tokens = [];

        for (int i = 0; i < Connections; i++)
        {
            FakeConnection connection = new()
            {
                Secret = new Bytes32([1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32]),
                Algorithm = CipherSuiteType.Chacha20Poly1305,
            };
            ConnectionRuntimeStateAccessor.SetHandshakeEstablished(connection, true);
            hub.RegisterConnection(connection);
            await SessionSaving.SaveIgnoringFailureAsync(service, connection, "test");
            tokens.Add(connection.ConnectionId);
            Assert.NotNull(SessionLedger.Find(connection.ConnectionId));

            connection.RaiseConnectionClosed();
        }

        foreach (ulong token in tokens)
        {
            Assert.Null(SessionLedger.Find(token));

            // With the observer the final state is stored; without it the older copy must not be resumed from.
            using SessionScope stored = await store.ConsumeAsync(token);
            Assert.Equal(withObserver, stored.IsValid);
        }
    }
}
