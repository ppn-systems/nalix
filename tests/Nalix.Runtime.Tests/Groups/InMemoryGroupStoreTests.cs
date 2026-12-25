// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Network.Connections;
using Nalix.Runtime.Groups;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Groups;

[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class InMemoryGroupStoreTests
{
    [Fact]
    public void GenerateReport_WhenEmpty_IncludesZeroCounts()
    {
        InMemoryGroupStore store = new();

        store.Should().BeAssignableTo<IReportable>();
        string report = store.GenerateReport();

        report.Should().Contain("InMemoryGroupStore Status:");
        report.Should().Contain("Active Groups      : 0");
        report.Should().Contain("Tracked Connections: 0");
        report.Should().Contain("Total Memberships  : 0");
    }

    [Fact]
    public async Task GenerateReport_WithMembers_ReportsAccurateCounts()
    {
        InMemoryGroupStore store = new();
        using FakeConnection conn1 = new();
        using FakeConnection conn2 = new();

        await store.AddToGroupAsync("alpha", conn1);
        await store.AddToGroupAsync("alpha", conn2);
        await store.AddToGroupAsync("beta", conn1);

        string report = store.GenerateReport();
        report.Should().Contain("Active Groups      : 2");
        report.Should().Contain("Tracked Connections: 2");
        report.Should().Contain("Total Memberships  : 3");

        using MemoryStream ms = new();
        using (Utf8JsonWriter writer = new(ms))
        {
            store.WriteReportData(writer);
        }

        using JsonDocument doc = JsonDocument.Parse(ms.ToArray());
        doc.RootElement.GetProperty("Type").GetString().Should().Be(nameof(InMemoryGroupStore));
        doc.RootElement.GetProperty("ActiveGroups").GetInt32().Should().Be(2);
        doc.RootElement.GetProperty("TrackedConnections").GetInt32().Should().Be(2);
        doc.RootElement.GetProperty("TotalMemberships").GetInt32().Should().Be(3);
    }

    [Fact]
    public async Task AddToGroupAsync_WhenConnectionAlreadyClosed_DoesNotAddMembership()
    {
        InMemoryGroupStore store = new();
        FakeConnection closed = new();
        closed.Dispose();

        await store.AddToGroupAsync("room", closed);

        store.GetGroupMembers("room").Should().BeEmpty();
        store.GenerateReport().Should().Contain("Tracked Connections: 0");
    }

    [Fact]
    public async Task GetGroupMembers_AfterEachMembershipChange_ReturnsTheCurrentMembers()
    {
        InMemoryGroupStore store = new();
        using FakeConnection first = new();
        using FakeConnection second = new();

        await store.AddToGroupAsync("room", first);
        IReadOnlyCollection<IConnection> alone = store.GetGroupMembers("room");
        await store.AddToGroupAsync("room", second);
        store.GetGroupMembers("room").Should().BeEquivalentTo([first, second]);
        await store.RemoveFromGroupAsync("room", first);
        store.GetGroupMembers("room").Should().Equal(second);
        await store.AddToGroupAsync("room", first);
        await store.RemoveFromAllGroupsAsync(second);
        store.GetGroupMembers("room").Should().Equal(first);

        alone.Should().Equal([first], "a list already handed out does not change");
    }

    [Fact]
    public async Task GetGroupMembers_WhenNothingChanged_ReturnsTheSameReadOnlyList()
    {
        InMemoryGroupStore store = new();
        using FakeConnection connection = new();
        await store.AddToGroupAsync("room", connection);

        IReadOnlyCollection<IConnection> members = store.GetGroupMembers("room");

        store.GetGroupMembers("room").Should().BeSameAs(members);
        members.Should().NotBeAssignableTo<IConnection[]>("a caller must not be able to change the list the others use");
    }

    [Fact]
    public async Task GetGroupMembers_WhileMembersJoin_NeverKeepsAStaleList()
    {
        using FakeConnection first = new();
        using FakeConnection second = new();

        // The race window is small, so repeat the overlap many times.
        for (int i = 0; i < 2000; i++)
        {
            InMemoryGroupStore store = new();
            await store.AddToGroupAsync("room", first);

            using Barrier start = new(2);
            Task read = Task.Run(() =>
            {
                start.SignalAndWait();
                _ = store.GetGroupMembers("room");
            });
            Task join = Task.Run(async () =>
            {
                start.SignalAndWait();
                await store.AddToGroupAsync("room", second);
            });
            await Task.WhenAll(read, join);

            store.GetGroupMembers("room").Should().HaveCount(2);
        }
    }

    [Fact]
    public void WriteReportData_WhenWriterIsNull_ThrowsArgumentNullException()
    {
        InMemoryGroupStore store = new();

        Action act = () => store.WriteReportData(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public async Task AddToGroupAsync_WhileLastMemberLeavesSameGroup_KeepsNewMember()
    {
        using FakeConnection leaving = new();
        using FakeConnection joining = new();

        // The race window is small, so repeat the overlap many times.
        for (int i = 0; i < 2000; i++)
        {
            InMemoryGroupStore store = new();
            await store.AddToGroupAsync("room", leaving);

            using Barrier start = new(2);
            Task remove = Task.Run(async () =>
            {
                start.SignalAndWait();
                await store.RemoveFromGroupAsync("room", leaving);
            });
            Task add = Task.Run(async () =>
            {
                start.SignalAndWait();
                await store.AddToGroupAsync("room", joining);
            });
            await Task.WhenAll(remove, add);

            store.GetGroupMembers("room").Should().ContainSingle().Which.Should().BeSameAs(joining);
        }
    }

    [Fact]
    public async Task RemoveFromAllGroupsAsync_AfterLeavingAndJoiningGroupsAtOnce_LeavesNoMembership()
    {
        using FakeConnection connection = new();

        // The race window is small, so repeat the overlap many times.
        for (int i = 0; i < 2000; i++)
        {
            InMemoryGroupStore store = new();
            await store.AddToGroupAsync("old", connection);

            using Barrier start = new(2);
            Task leave = Task.Run(async () =>
            {
                start.SignalAndWait();
                await store.RemoveFromGroupAsync("old", connection);
            });
            Task join = Task.Run(async () =>
            {
                start.SignalAndWait();
                await store.AddToGroupAsync("new", connection);
            });
            await Task.WhenAll(leave, join);

            await store.RemoveFromAllGroupsAsync(connection);

            store.GetGroupMembers("new").Should().BeEmpty();
        }
    }

    [Fact]
    public void AddToGroupAsync_WhileTheConnectionIsUnregistered_AddsNoMember()
    {
        InMemoryGroupStore store = new();
        using ConnectionHub hub = new();
        using GroupMembershipObserver observer = new(hub, store);
        using FakeConnection connection = new();
        hub.RegisterConnection(connection);

        // Runs after the observer has taken the connection out of its groups; the connection is not disposed yet.
        hub.ConnectionUnregistered += closing => _ = store.AddToGroupAsync("room", closing);

        connection.Dispose();

        store.GetGroupMembers("room").Should().BeEmpty();
        store.GenerateReport().Should().Contain("Total Memberships  : 0");
    }
}
