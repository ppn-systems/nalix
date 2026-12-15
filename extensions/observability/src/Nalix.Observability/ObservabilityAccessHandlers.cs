// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Threading;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Security;
using Nalix.Codec.Pooling;
using Nalix.Observability.Contracts;

namespace Nalix.Observability;

/// <summary>
/// Grants observer permission to connections that present the administrative observability key.
/// </summary>
[PacketHandler("Nalix.ObservabilityAccess")]
public sealed class ObservabilityAccessHandlers
{
    private const int MaxFailedAttempts = 5;
    private static readonly AttributeKey s_failedAttemptsKey = AttributeKey.FromName("Nalix.Observability.AuthFailures");

    private sealed class FailedAttemptCounter
    {
        public int Count;
    }

    /// <summary>
    /// Validates the access key and upgrades the connection's permission level when it matches.
    /// </summary>
    /// <param name="context">The packet context containing the request packet and connection state.</param>
    /// <returns>The access response.</returns>
    [PacketEncryption(true)]
    [ReservedOpcodePermitted]
    [PacketPermission(PermissionLevel.NONE)]
    [PacketOpcode(ProtocolOpCode.OBSERVABILITY_ACCESS)]
    public static ValueTask<ObservabilityAccess> HandleAsync(IPacketContext<ObservabilityAccess> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        ObservabilityAccess request = context.Packet;
        if (request.Stage != ObservabilityAccessStage.REQUEST || !request.Validate(out _))
        {
            return RESPOND(ProtocolReason.MALFORMED_PACKET, PermissionLevel.NONE);
        }

        if (GetFailureCount(context.Connection) >= MaxFailedAttempts)
        {
            return RESPOND(ProtocolReason.RATE_LIMITED, PermissionLevel.NONE);
        }

        // Bytes32 equality is constant-time, so the comparison leaks no key prefix through timing.
        if (request.AccessKey != ObservabilityKey.Current)
        {
            _ = IncrementFailureCount(context.Connection);
            return RESPOND(ProtocolReason.UNAUTHORIZED, PermissionLevel.NONE);
        }

        ResetFailureCount(context.Connection);

        PermissionLevel grantedLevel = context.Connection.Level >= PermissionLevel.OBSERVER
            ? context.Connection.Level
            : PermissionLevel.OBSERVER;
        context.Connection.Level = grantedLevel;
        return RESPOND(ProtocolReason.NONE, grantedLevel);
    }

    private static int GetFailureCount(Nalix.Abstractions.Networking.IConnection connection)
    {
        if (connection.Attributes is { } attrs && attrs.TryGetValue(s_failedAttemptsKey, out object? val) && val is FailedAttemptCounter counter)
        {
            return Volatile.Read(ref counter.Count);
        }

        return 0;
    }

    private static int IncrementFailureCount(Nalix.Abstractions.Networking.IConnection connection)
    {
        if (connection.Attributes is not { } attrs)
        {
            return 0;
        }

        if (!attrs.TryGetValue(s_failedAttemptsKey, out object? val) || val is not FailedAttemptCounter counter)
        {
            counter = new FailedAttemptCounter();
            attrs[s_failedAttemptsKey] = counter;
        }

        return Interlocked.Increment(ref counter.Count);
    }

    private static void ResetFailureCount(Nalix.Abstractions.Networking.IConnection connection)
    {
        if (connection.Attributes is { } attrs && attrs.TryGetValue(s_failedAttemptsKey, out object? val) && val is FailedAttemptCounter counter)
        {
            Volatile.Write(ref counter.Count, 0);
        }
    }

    private static ValueTask<ObservabilityAccess> RESPOND(ProtocolReason reason, PermissionLevel level)
    {
        ObservabilityAccess response = PacketFactory<ObservabilityAccess>.Acquire().Value;
        response.Initialize(ObservabilityAccessStage.RESPONSE, reason, level);
        return ValueTask.FromResult(response);
    }
}
