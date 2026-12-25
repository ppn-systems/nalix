// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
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
    // groupName -> (connectionId -> connection, and the member list handed to broadcasts)
    private readonly ConcurrentDictionary<string, Group> _groups;

    // connectionId -> set of groupNames
    private readonly ConcurrentDictionary<ulong, ConcurrentDictionary<string, byte>> _connectionGroups;

    // Serializes membership changes. Each change touches both maps and drops a map once it
    // is empty, so an add that runs alongside a remove could otherwise write into a map that
    // was just dropped and be lost. Reads take it only to rebuild the member list after a change.
    private readonly Lock _membershipLock = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="InMemoryGroupStore"/> class.
    /// </summary>
    public InMemoryGroupStore()
    {
        _connectionGroups = new ConcurrentDictionary<ulong, ConcurrentDictionary<string, byte>>();
        _groups = new ConcurrentDictionary<string, Group>(StringComparer.Ordinal);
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
            // A connection is removed from every group once, after its close has begun. One that is already closing
            // (for example one a handler adds after awaiting other work) might never be removed and would stay a
            // member for good, so it is not added. The check runs under the lock that the close-time removal takes.
            if (connection.IsClosing)
            {
                return Task.CompletedTask;
            }

            Group group = _groups.GetOrAdd(
                groupName,
                static _ => new Group());

            group.Members[connection.ConnectionId] = connection;
            group.Snapshot = null;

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
            if (_groups.TryGetValue(groupName, out Group? group))
            {
                _ = group.Members.TryRemove(connection.ConnectionId, out _);
                group.Snapshot = null;

                // Clean up empty groups if desired
                if (group.Members.IsEmpty)
                {
                    _ = _groups.TryRemove(new KeyValuePair<string, Group>(groupName, group));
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
                    if (_groups.TryGetValue(groupName, out Group? group))
                    {
                        _ = group.Members.TryRemove(connection.ConnectionId, out _);
                        group.Snapshot = null;

                        if (group.Members.IsEmpty)
                        {
                            _ = _groups.TryRemove(new KeyValuePair<string, Group>(groupName, group));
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

        if (!_groups.TryGetValue(groupName, out Group? group))
        {
            return Array.Empty<IConnection>();
        }

        // A broadcast reads the members every time and they rarely change, so the list is built once per change.
        return group.Snapshot ?? this.BuildSnapshot(group);
    }

    private ReadOnlyCollection<IConnection> BuildSnapshot(Group group)
    {
        // Under the lock of the membership changes: a list built next to one could miss it and then be kept.
        lock (_membershipLock)
        {
            return group.Snapshot ??= new ReadOnlyCollection<IConnection>([.. group.Members.Values]);
        }
    }

    /// <inheritdoc />
    public string GenerateReport()
    {
        int groupCount = _groups.Count;
        int trackedConnections = _connectionGroups.Count;
        int totalMemberships = 0;

        foreach (Group group in _groups.Values)
        {
            totalMemberships += group.Members.Count;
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

        foreach (Group group in _groups.Values)
        {
            totalMemberships += group.Members.Count;
        }

        writer.WriteStartObject();
        writer.WriteString("Type", nameof(InMemoryGroupStore));
        writer.WriteNumber("ActiveGroups", groupCount);
        writer.WriteNumber("TrackedConnections", trackedConnections);
        writer.WriteNumber("TotalMemberships", totalMemberships);
        writer.WriteEndObject();
    }

    /// <summary>The members of one group. Both are changed under <see cref="_membershipLock"/>.</summary>
    private sealed class Group
    {
        private volatile ReadOnlyCollection<IConnection>? _snapshot;

        public ConcurrentDictionary<ulong, IConnection> Members { get; } = new();

        /// <summary>The members as an immutable list, or <see langword="null"/> when they changed since it was built.</summary>
        public ReadOnlyCollection<IConnection>? Snapshot
        {
            get => _snapshot;
            set => _snapshot = value;
        }
    }
}
