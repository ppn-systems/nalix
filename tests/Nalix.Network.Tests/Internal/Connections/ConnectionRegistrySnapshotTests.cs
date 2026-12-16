// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers;
using System.Reflection;
using FluentAssertions;
using Nalix.Abstractions.Networking;
using Nalix.Network.Internal.Connections;
using NSubstitute;
using Xunit;

namespace Nalix.Network.Tests.Internal.Connections;

public sealed class ConnectionRegistrySnapshotTests
{
    // ArrayPool<T>.Shared rents at least 16 slots, so a stale count of 0 sizes the first buffer at 16.
    private const int FirstBufferLength = 16;
    private const int ConnectionCount = FirstBufferLength + 1;

    [Fact]
    public void CaptureConnectionSnapshot_WhenTheBufferOutgrowsTheCount_ReturnsTheOutgrownBufferCleared()
    {
        ConnectionRegistry registry = CreateRegistryWithStaleCount(out IConnection[] connections);

        IConnection[] snapshot = registry.CaptureConnectionSnapshot();

        snapshot.Should().BeEquivalentTo(connections);
        AssertOutgrownBufferHoldsNoConnection();
    }

    [Fact]
    public void CaptureConnectionSnapshotRented_WhenTheBufferOutgrowsTheCount_ReturnsTheOutgrownBufferCleared()
    {
        ConnectionRegistry registry = CreateRegistryWithStaleCount(out IConnection[] connections);

        using RentedConnectionSnapshot snapshot = registry.CaptureConnectionSnapshotRented();

        snapshot.Span.ToArray().Should().BeEquivalentTo(connections);
        AssertOutgrownBufferHoldsNoConnection();
    }

    /// <summary>
    /// Builds a registry whose count lags behind its shards, as it does when connections are added while a
    /// snapshot is being taken, so the snapshot has to grow the buffer it sized from the count.
    /// </summary>
    private static ConnectionRegistry CreateRegistryWithStaleCount(out IConnection[] connections)
    {
        ConnectionRegistry registry = new(4, 8);
        connections = new IConnection[ConnectionCount];
        for (int i = 0; i < connections.Length; i++)
        {
            connections[i] = Substitute.For<IConnection>();
            registry.TryAdd((ulong)(i + 1), connections[i]).Should().BeTrue();
        }

        FieldInfo countField = typeof(ConnectionRegistry).GetField("_count", BindingFlags.Instance | BindingFlags.NonPublic)!;
        countField.SetValue(registry, 0);
        return registry;
    }

    private static void AssertOutgrownBufferHoldsNoConnection()
    {
        // The pool hands the array returned last on this thread back first: the buffer the snapshot outgrew.
        IConnection[] outgrown = ArrayPool<IConnection>.Shared.Rent(FirstBufferLength);
        try
        {
            outgrown.Should().HaveCount(FirstBufferLength);
            outgrown.Should().OnlyContain(c => c == null, "the shared pool must not keep closed connections reachable");
        }
        finally
        {
            ArrayPool<IConnection>.Shared.Return(outgrown, clearArray: true);
        }
    }
}
