// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;

namespace Nalix.Runtime.Groups;

/// <summary>
/// An in-memory implementation of <see cref="IConnectionGroupRegistry"/> that uses concurrent collections.
/// </summary>
public sealed class InMemoryGroupStore : IConnectionGroupRegistry, IReportable
{
    // groupName -> (connectionId -> connection)
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<ulong, IConnection>> _groups;

    // connectionId -> set of groupNames
    private readonly ConcurrentDictionary<ulong, ConcurrentDictionary<string, byte>> _connectionGroups;

    // Serializes membership changes. Each change touches both maps and drops a map once it
    // is empty, so an add that runs alongside a remove could otherwise write into a map that
    // was just dropped and be lost. Reads stay lock-free.
    private readonly Lock _membershipLock = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="InMemoryGroupStore"/> class.
    /// </summary>
    public InMemoryGroupStore()
    {
        _connectionGroups = new ConcurrentDictionary<ulong, ConcurrentDictionary<string, byte>>();
        _groups = new ConcurrentDictionary<string, ConcurrentDictionary<ulong, IConnection>>(StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public Task AddToGroupAsync(string groupName, IConnection connection, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(groupName);
        ArgumentNullException.ThrowIfNull(connection);

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        lock (_membershipLock)
        {
            // A connection is removed from every group once, when it closes. A connection that has already closed
            // (for example one a handler adds after awaiting other work) would never be removed and would stay a
            // member for good, so it is not added. The check runs under the lock that the close-time removal takes.
            if (connection.IsDisposed)
            {
                return Task.CompletedTask;
            }

            ConcurrentDictionary<ulong, IConnection> groupConnections = _groups.GetOrAdd(
                groupName,
                static _ => new ConcurrentDictionary<ulong, IConnection>());

            groupConnections[connection.ConnectionId] = connection;

            ConcurrentDictionary<string, byte> groupsForConnection = _connectionGroups.GetOrAdd(
                connection.ConnectionId,
                static _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal));

            groupsForConnection[groupName] = 1;
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task RemoveFromGroupAsync(string groupName, IConnection connection, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(groupName);
        ArgumentNullException.ThrowIfNull(connection);

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        lock (_membershipLock)
        {
            if (_groups.TryGetValue(groupName, out ConcurrentDictionary<ulong, IConnection>? groupConnections))
            {
                _ = groupConnections.TryRemove(connection.ConnectionId, out _);

                // Clean up empty groups if desired
                if (groupConnections.IsEmpty)
                {
                    _ = _groups.TryRemove(new KeyValuePair<string, ConcurrentDictionary<ulong, IConnection>>(groupName, groupConnections));
                }
            }

            if (_connectionGroups.TryGetValue(connection.ConnectionId, out ConcurrentDictionary<string, byte>? groupsForConnection))
            {
                _ = groupsForConnection.TryRemove(groupName, out _);

                if (groupsForConnection.IsEmpty)
                {
                    _ = _connectionGroups.TryRemove(new KeyValuePair<ulong, ConcurrentDictionary<string, byte>>(connection.ConnectionId, groupsForConnection));
                }
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task RemoveFromAllGroupsAsync(IConnection connection, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        lock (_membershipLock)
        {
            if (_connectionGroups.TryRemove(connection.ConnectionId, out ConcurrentDictionary<string, byte>? groupsForConnection))
            {
                foreach (string groupName in groupsForConnection.Keys)
                {
                    if (_groups.TryGetValue(groupName, out ConcurrentDictionary<ulong, IConnection>? groupConnections))
                    {
                        _ = groupConnections.TryRemove(connection.ConnectionId, out _);

                        if (groupConnections.IsEmpty)
                        {
                            _ = _groups.TryRemove(new KeyValuePair<string, ConcurrentDictionary<ulong, IConnection>>(groupName, groupConnections));
                        }
                    }
                }
            }
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public IReadOnlyCollection<IConnection> GetGroupMembers(string groupName)
    {
        ArgumentException.ThrowIfNullOrEmpty(groupName);

        if (_groups.TryGetValue(groupName, out ConcurrentDictionary<ulong, IConnection>? groupConnections))
        {
            // Snapshot of the current values
            ICollection<IConnection> values = groupConnections.Values;
            int count = values.Count;
            if (count == 0)
            {
                return Array.Empty<IConnection>();
            }

            IConnection[] members = new IConnection[count];
            values.CopyTo(members, 0);
            return members;
        }

        return Array.Empty<IConnection>();
    }

    /// <inheritdoc />
    public string GenerateReport()
    {
        int groupCount = _groups.Count;
        int trackedConnections = _connectionGroups.Count;
        int totalMemberships = 0;

        foreach (ConcurrentDictionary<ulong, IConnection> group in _groups.Values)
        {
            totalMemberships += group.Count;
        }

        StringBuilder sb = new(256);
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"[{DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}] InMemoryGroupStore Status:");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Active Groups      : {groupCount}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Tracked Connections: {trackedConnections}");
        _ = sb.AppendLine(CultureInfo.InvariantCulture, $"Total Memberships  : {totalMemberships}");
        return sb.ToString();
    }

    /// <inheritdoc />
    public void WriteReportData(Utf8JsonWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);

        int groupCount = _groups.Count;
        int trackedConnections = _connectionGroups.Count;
        int totalMemberships = 0;

        foreach (ConcurrentDictionary<ulong, IConnection> group in _groups.Values)
        {
            totalMemberships += group.Count;
        }

        writer.WriteStartObject();
        writer.WriteString("Type", nameof(InMemoryGroupStore));
        writer.WriteNumber("ActiveGroups", groupCount);
        writer.WriteNumber("TrackedConnections", trackedConnections);
        writer.WriteNumber("TotalMemberships", totalMemberships);
        writer.WriteEndObject();
    }
}
