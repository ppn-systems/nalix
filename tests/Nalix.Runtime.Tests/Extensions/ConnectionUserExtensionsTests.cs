// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Runtime.Extensions;
using Nalix.Runtime.Groups;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Extensions;

[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class ConnectionUserExtensionsTests
{
    [Fact]
    public async Task MapToUserAsync_WhenConnectionIsRemappedToAnotherUser_LeavesThePreviousUsersGroup()
    {
        InMemoryGroupStore store = new();
        using FakeConnection connection = new();

        await store.MapToUserAsync("alice", connection);
        await store.MapToUserAsync("bob", connection);

        connection.UserId.Should().Be("bob");
        store.GetGroupMembers("__user_:bob").Should().ContainSingle().Which.Should().BeSameAs(connection);
        store.GetGroupMembers("__user_:alice").Should().BeEmpty(
            "a connection now owned by bob must no longer receive packets sent to alice");
    }

    [Fact]
    public async Task MapToUserAsync_WhenMappedToTheSameUserTwice_StaysInThatUsersGroup()
    {
        InMemoryGroupStore store = new();
        using FakeConnection connection = new();

        await store.MapToUserAsync("alice", connection);
        await store.MapToUserAsync("alice", connection);

        store.GetGroupMembers("__user_:alice").Should().ContainSingle().Which.Should().BeSameAs(connection);
    }
}
