// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;

namespace Nalix.Runtime.Extensions;

/// <summary>
/// Provides extension methods for managing User ID mappings and routing messages to specific users.
/// These methods leverage the underlying connection group registry to provide zero-allocation,
/// scalable user routing (e.g., across a Redis backplane).
/// </summary>
public static class ConnectionUserExtensions
{
    private const string UserGroupPrefix = "__user_:";

    /// <summary>
    /// Gets the internal group name used for routing messages to a specific user.
    /// </summary>
    private static string GetUserGroupName(string userId) => string.Concat(UserGroupPrefix, userId);

    /// <summary>
    /// Maps a connection to a specific user identifier.
    /// This allows routing messages to all connections owned by this user.
    /// </summary>
    /// <param name="registry">The connection group registry.</param>
    /// <param name="userId">The unique identifier of the user.</param>
    /// <param name="connection">The connection to map.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public static Task MapToUserAsync(this IConnectionGroupRegistry registry, string userId, IConnection connection, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentException.ThrowIfNullOrEmpty(userId);
        ArgumentNullException.ThrowIfNull(connection);

        // A connection belongs to one user at a time: leave the previous user's group first,
        // or packets sent to that user would keep reaching this connection.
        string? previousUserId = connection.UserId;
        string? previousGroupName = string.IsNullOrEmpty(previousUserId) || string.Equals(previousUserId, userId, StringComparison.Ordinal)
            ? null
            : GetUserGroupName(previousUserId);

        return MapAsync(registry, previousGroupName, GetUserGroupName(userId), userId, connection, cancellationToken);
    }

    private static async Task MapAsync(
        IConnectionGroupRegistry registry, string? previousGroupName, string groupName, string userId,
        IConnection connection, CancellationToken cancellationToken)
    {
        if (previousGroupName is not null)
        {
            await registry.RemoveFromGroupAsync(previousGroupName, connection, cancellationToken).ConfigureAwait(false);
        }

        await registry.AddToGroupAsync(groupName, connection, cancellationToken).ConfigureAwait(false);

        // Cache the UserId only once the registry reflects it, so a failed or cancelled call
        // leaves UserId describing the group the connection is actually in.
        connection.UserId = userId;
    }

    /// <summary>
    /// Unmaps a connection from a specific user identifier.
    /// </summary>
    /// <param name="registry">The connection group registry.</param>
    /// <param name="userId">The unique identifier of the user.</param>
    /// <param name="connection">The connection to unmap.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task representing the asynchronous operation.</returns>
    public static Task UnmapUserAsync(this IConnectionGroupRegistry registry, string userId, IConnection connection, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentException.ThrowIfNullOrEmpty(userId);
        ArgumentNullException.ThrowIfNull(connection);

        return UnmapAsync(registry, userId, connection, cancellationToken);
    }

    private static async Task UnmapAsync(
        IConnectionGroupRegistry registry, string userId, IConnection connection, CancellationToken cancellationToken)
    {
        await registry.RemoveFromGroupAsync(GetUserGroupName(userId), connection, cancellationToken).ConfigureAwait(false);

        // Clear the cached UserId only after the connection has left the group.
        if (string.Equals(connection.UserId, userId, StringComparison.Ordinal))
        {
            connection.UserId = null;
        }
    }

    /// <summary>
    /// Sends a packet to all connections mapped to a specific user identifier.
    /// The packet payload is automatically compressed (if enabled and large enough) and encrypted per connection.
    /// </summary>
    /// <param name="hub">The connection broadcaster.</param>
    /// <param name="registry">The connection group registry used for resolving user connections.</param>
    /// <param name="userId">The target user identifier.</param>
    /// <param name="packet">The packet to send.</param>
    /// <param name="enableEncrypt">Whether to encrypt the packet (defaults to true).</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task representing the asynchronous multicast operation.</returns>
    public static Task SendToUserAsync(
        this IConnectionBroadcaster hub,
        IConnectionGroupRegistry registry,
        string userId,
        IPacket packet,
        bool enableEncrypt = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hub);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentException.ThrowIfNullOrEmpty(userId);
        ArgumentNullException.ThrowIfNull(packet);

        string groupName = GetUserGroupName(userId);
        return hub.MulticastAsync(registry, groupName, packet, enableEncrypt, cancellationToken);
    }

    /// <summary>
    /// Sends a packet to all connections mapped to a specific user identifier, excluding a specific connection.
    /// </summary>
    /// <param name="hub">The connection broadcaster.</param>
    /// <param name="registry">The connection group registry used for resolving user connections.</param>
    /// <param name="userId">The target user identifier.</param>
    /// <param name="excludedConnection">The connection to exclude from the broadcast.</param>
    /// <param name="packet">The packet to send.</param>
    /// <param name="enableEncrypt">Whether to encrypt the packet (defaults to true).</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task representing the asynchronous multicast operation.</returns>
    public static Task SendToUserExceptAsync(
        this IConnectionBroadcaster hub,
        IConnectionGroupRegistry registry,
        string userId,
        IConnection excludedConnection,
        IPacket packet,
        bool enableEncrypt = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hub);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentException.ThrowIfNullOrEmpty(userId);
        ArgumentNullException.ThrowIfNull(excludedConnection);
        ArgumentNullException.ThrowIfNull(packet);

        string groupName = GetUserGroupName(userId);
        return hub.MulticastExceptAsync(registry, groupName, excludedConnection, packet, enableEncrypt, cancellationToken);
    }
}
