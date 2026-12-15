// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Sessions;
using Nalix.Runtime.Sessions;
using NSubstitute;
using Xunit;

namespace Nalix.Runtime.Tests.Sessions;

public sealed class SessionServiceTests
{
    private sealed class CustomPolicy : ISessionPersistencePolicy
    {
        public bool ShouldPersist(IConnection connection)
        {
            return connection.Attributes.ContainsKey(AttributeKey.FromName("should_save"));
        }
    }

    private sealed class AcceptAllPolicy : ISessionPersistencePolicy
    {
        public bool ShouldPersist(IConnection connection) => true;
    }

    private sealed class FixedEntryFactory(SessionEntry entry) : ISessionFactory
    {
        public SessionEntry CreateSession(IConnection connection) => entry;
    }

    private sealed class SynchronouslyFailingStore(Func<ValueTask> storeResult) : ISessionStore
    {
        public ValueTask StoreAsync(SessionEntry entry, CancellationToken cancellationToken = default) => storeResult();

        public ValueTask<SessionScope> ConsumeAsync(ulong sessionToken, Func<SessionEntry, bool>? predicate = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private static SessionEntry CreateEntryWithAttributes(out IObjectMap<AttributeKey, object> attributes)
    {
        attributes = Substitute.For<IObjectMap<AttributeKey, object>>();
        SessionSnapshot snapshot = new() { SessionToken = 42, Attributes = attributes };
        return new SessionEntry(snapshot, 42);
    }

    [Fact]
    public async Task SaveSessionAsync_StoreReturnsFaultedValueTask_CountsFailureAndReturnsEntry()
    {
        SessionEntry entry = CreateEntryWithAttributes(out IObjectMap<AttributeKey, object> attributes);
        SynchronouslyFailingStore store = new SynchronouslyFailingStore(() => ValueTask.FromException(new IOException("disk full")));
        SessionService service = new SessionService(new FixedEntryFactory(entry), store, new AcceptAllPolicy());
        IConnection connection = Substitute.For<IConnection>();
        connection.IsDisposed.Returns(false);

        Func<Task> act = async () => await service.SaveSessionAsync(connection);

        _ = await act.Should().ThrowAsync<IOException>();
        string report = service.GenerateReport();
        report.Should().Contain("Total Stores Succeeded  : 0");
        report.Should().Contain("Total Stores Failed     : 1");
        attributes.Received(1).Return();
        entry.Snapshot.Attributes.Should().BeNull();
    }

    [Fact]
    public async Task SaveSessionAsync_StoreReturnsCanceledValueTask_CountsFailureAndReturnsEntry()
    {
        SessionEntry entry = CreateEntryWithAttributes(out IObjectMap<AttributeKey, object> attributes);
        SynchronouslyFailingStore store = new SynchronouslyFailingStore(() => ValueTask.FromCanceled(new CancellationToken(canceled: true)));
        SessionService service = new SessionService(new FixedEntryFactory(entry), store, new AcceptAllPolicy());
        IConnection connection = Substitute.For<IConnection>();
        connection.IsDisposed.Returns(false);

        Func<Task> act = async () => await service.SaveSessionAsync(connection);

        _ = await act.Should().ThrowAsync<OperationCanceledException>();
        string report = service.GenerateReport();
        report.Should().Contain("Total Stores Succeeded  : 0");
        report.Should().Contain("Total Stores Failed     : 1");
        attributes.Received(1).Return();
        entry.Snapshot.Attributes.Should().BeNull();
    }

    [Fact]
    public async Task SaveSessionAsync_WithCustomPolicy_RespectsCustomLogic()
    {
        // Arrange
        IConnection mockConnection = Substitute.For<IConnection>();
        Nalix.Framework.Memory.Objects.ObjectMap<AttributeKey, object> attributes = Nalix.Framework.Memory.Objects.ObjectMap<AttributeKey, object>.Rent();
        mockConnection.Attributes.Returns(attributes);
        mockConnection.IsDisposed.Returns(false);

        CustomPolicy policy = new CustomPolicy();
        InMemorySessionStore store = new InMemorySessionStore();
        SessionService service = new SessionService(store: store, policy: policy);

        // Act & Assert (Should not persist because "should_save" is missing)
        await service.SaveSessionAsync(mockConnection);
        string report1 = service.GenerateReport();
        report1.Should().Contain("Total Stores Rejected   : 1");

        // Act & Assert (Should persist because "should_save" is present)
        attributes[AttributeKey.FromName("should_save")] = true;
        await service.SaveSessionAsync(mockConnection);
        string report2 = service.GenerateReport();
        report2.Should().Contain("Total Stores Succeeded  : 1");

        attributes.Return();
    }

    [Fact]
    public async Task GenerateReport_AfterRejectedStore_ContainsCorrectMetrics()
    {
        InMemorySessionStore store = new InMemorySessionStore();
        SessionService service = new SessionService(store: store);

        // Initial state check
        string initialReport = service.GenerateReport();
        initialReport.Should().Contain("Total Stores Attempted  : 0");
        initialReport.Should().Contain("Total Stores Succeeded  : 0");
        initialReport.Should().Contain("Total Stores Failed     : 0");
        initialReport.Should().Contain("Total Stores Rejected   : 0");
        initialReport.Should().Contain("Total Consumes Attempted: 0");
        initialReport.Should().Contain("Total Consumes Succeeded: 0");
        initialReport.Should().Contain("Total Consumes Failed   : 0");

        // Store with connection disposed policy violation (rejection)
        IConnection connection = Substitute.For<IConnection>();
        connection.IsDisposed.Returns(true);
        await service.SaveSessionAsync(connection);

        string reportAfterDisposed = service.GenerateReport();
        reportAfterDisposed.Should().Contain("Total Stores Attempted  : 1");
        reportAfterDisposed.Should().Contain("Total Stores Rejected   : 1");

        // JSON report testing
        using System.IO.MemoryStream ms = new System.IO.MemoryStream();
        using (System.Text.Json.Utf8JsonWriter writer = new System.Text.Json.Utf8JsonWriter(ms))
        {
            service.WriteReportData(writer);
        }
        string json = System.Text.Encoding.UTF8.GetString(ms.ToArray());
        json.Should().Contain("\"Type\":\"SessionService\"");
        json.Should().Contain("\"TotalStoresAttempted\":1");
        json.Should().Contain("\"TotalStoresRejectedByPolicy\":1");
        json.Should().Contain("\"Store\":");
        json.Should().Contain("\"Type\":\"InMemorySessionStore\"");
    }
}
