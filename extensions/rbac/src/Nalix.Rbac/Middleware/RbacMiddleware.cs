// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Middleware;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Security;
using Nalix.Codec.Pooling;
using Nalix.Codec.ProtocolFrames;
using Nalix.Rbac.Attributes;
using Nalix.Rbac.Extensions;
using Nalix.Rbac.Roles;

namespace Nalix.Rbac.Middleware;

/// <summary>
/// Inbound middleware enforcing <see cref="PacketGrantAttribute"/> and <see cref="PacketRoleAttribute"/>
/// in O(1) without hot-path allocations, while also guarding against revoked or expired <see cref="RbacPrincipal"/> sessions.
/// </summary>
[MiddlewareOrder(-40)]
[MiddlewareStage(MiddlewareStage.Inbound)]
public sealed class RbacMiddleware : IPacketMiddleware<IPacket>
{
    private static readonly AttributeKey s_denyThrottleKey = AttributeKey.FromName("Nalix.Rbac.DenyThrottle");

    private readonly RbacService _service;
    private readonly int _denyCooldownMs;
    private readonly OpCodePolicy?[][] _policyPages = new OpCodePolicy?[256][];

    /// <summary>
    /// Initializes a new instance of the <see cref="RbacMiddleware"/> class.
    /// </summary>
    /// <param name="service">The runtime RBAC service.</param>
    /// <param name="denyCooldownMs">Minimum cooldown in milliseconds between outbound <c>FAIL</c> directives per connection (<c>0</c> disables throttling).</param>
    public RbacMiddleware(RbacService service, int denyCooldownMs = 100)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentOutOfRangeException.ThrowIfNegative(denyCooldownMs);

        _service = service;
        _denyCooldownMs = denyCooldownMs;
    }

    /// <inheritdoc/>
    public ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);

        if (context.Connection.IsDisposed)
        {
            return default;
        }

        _ = context.Connection.TryGetRbacPrincipal(out RbacPrincipal? principal);

        if (principal is not null)
        {
            if (_service.IsPrincipalRevoked(principal))
            {
                _ = context.Connection.TryClearPrincipalMonotonic(_service.NextEpoch());
                principal = null;

                if (context.Attributes.Permission is { } revokedPerm &&
                    !IS_LEVEL_AUTHORIZED(context.Connection.Level, revokedPerm))
                {
                    return this.DENY_ASYNC(context, ProtocolReason.TOKEN_REVOKED);
                }

                OpCodePolicy revokedPolicy = this.GET_OR_ADD_POLICY(context.Packet.Header.OpCode, context.Attributes);
                return revokedPolicy.IsUnrestricted
                    ? FORWARD_FAST(next, context.CancellationToken)
                    : this.DENY_ASYNC(context, ProtocolReason.TOKEN_REVOKED);
            }

            if (principal.HasExpiredAssignmentAt(_service.TimeProvider.GetUtcNow()))
            {
                principal = _service.RefreshExpiredPrincipal(context.Connection, principal);

                // Re-verify coarse transport level if role expiry lowered connection.Level.
                if (context.Attributes.Permission is { } perm &&
                    !IS_LEVEL_AUTHORIZED(context.Connection.Level, perm))
                {
                    return this.DENY_ASYNC(context, ProtocolReason.UNAUTHORIZED);
                }
            }
        }

        OpCodePolicy policy = this.GET_OR_ADD_POLICY(context.Packet.Header.OpCode, context.Attributes);
        if (policy.IsUnrestricted)
        {
            return FORWARD_FAST(next, context.CancellationToken);
        }

        if (principal is null)
        {
            return this.DENY_ASYNC(context, ProtocolReason.UNAUTHENTICATED);
        }

        if (policy.RoleAttribute is { } roleAttr &&
            !principal.MatchesRoles(roleAttr.Roles, roleAttr.Mode))
        {
            return this.DENY_ASYNC(context, ProtocolReason.FORBIDDEN);
        }

        if (policy.GrantAttribute is { } grantAttr &&
            !principal.Grants.Matches(grantAttr.Grants, grantAttr.Mode))
        {
            return this.DENY_ASYNC(context, ProtocolReason.FORBIDDEN);
        }

        return FORWARD_FAST(next, context.CancellationToken);
    }

    private static ValueTask FORWARD_FAST(Func<CancellationToken, ValueTask> next, CancellationToken ct)
    {
        ValueTask pending = next(ct);
        if (pending.IsCompletedSuccessfully)
        {
#pragma warning disable CA1849 // Completed-success fast path avoids async state-machine allocation.
            pending.GetAwaiter().GetResult();
#pragma warning restore CA1849
            return default;
        }

        return AWAIT_NEXT_ASYNC(pending);

        static async ValueTask AWAIT_NEXT_ASYNC(ValueTask operation) => await operation.ConfigureAwait(false);
    }

    private async ValueTask DENY_ASYNC(IPacketContext<IPacket> context, ProtocolReason reason)
    {
        context.Connection.IncrementErrorCount();

        if (!this.TRY_ACQUIRE_DENY_WINDOW(context.Connection))
        {
            return;
        }

        using PacketScope<Directive> lease = PacketFactory<Directive>.Acquire();
        Directive directive = lease.Value;

        directive.Initialize(
            ControlType.FAIL,
            reason,
            ProtocolAdvice.NONE,
            sequenceId: context.Packet.Header.SequenceId,
            controlFlags: ControlFlags.NONE,
            arg0: context.Packet.Header.OpCode,
            arg1: 0,
            arg2: 0);

        bool encrypt = context.Attributes.Encryption is { IsEncrypted: true } && !context.Connection.Secret.IsZero;
        try
        {
            await context.Sender.SendAsync(directive, encrypt, context.CancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex) || ex is ObjectDisposedException)
        {
            // Connection dropped while emitting the denial directive.
        }
    }

    private bool TRY_ACQUIRE_DENY_WINDOW(IConnection connection)
    {
        if (_denyCooldownMs <= 0 || connection.Attributes is not { } attrs)
        {
            return true;
        }

        DenyThrottleState? state;
        if (!attrs.TryGetValue(s_denyThrottleKey, out object? raw) || raw is not DenyThrottleState existing)
        {
            DenyThrottleState created = new();
            state = attrs.TryAdd(s_denyThrottleKey, created)
                ? created
                : attrs.TryGetValue(s_denyThrottleKey, out raw) && raw is DenyThrottleState winner ? winner : created;
        }
        else
        {
            state = existing;
        }

        long nowMs = System.Environment.TickCount64;
        while (true)
        {
            long prev = Volatile.Read(ref state.LastSentMs);
            if (prev != 0 && unchecked(nowMs - prev) < _denyCooldownMs)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref state.LastSentMs, nowMs, prev) == prev)
            {
                return true;
            }
        }
    }

    private static bool IS_LEVEL_AUTHORIZED(PermissionLevel actorLevel, PacketPermissionAttribute policy)
        => policy.Evaluation switch
        {
            PermissionEvaluation.StrictMatch => actorLevel == policy.Level,
            PermissionEvaluation.MinimumLevel => actorLevel >= policy.Level,
            _ => false
        };

    private OpCodePolicy GET_OR_ADD_POLICY(ushort opCode, PacketMetadata metadata)
    {
        int pageIndex = opCode >> 8;
        int slotIndex = opCode & 0xFF;

        OpCodePolicy?[]? page = Volatile.Read(ref _policyPages[pageIndex]);
        if (page is null)
        {
            OpCodePolicy?[] createdPage = new OpCodePolicy?[256];
            page = Interlocked.CompareExchange(ref _policyPages[pageIndex], createdPage, null) ?? createdPage;
        }

        OpCodePolicy? cached = Volatile.Read(ref page[slotIndex]);
        if (cached is not null && ReferenceEquals(cached.SourceAttributes, metadata.CustomAttributes))
        {
            return cached;
        }

        OpCodePolicy created = new(
            metadata.CustomAttributes,
            metadata.GetCustomAttribute<PacketGrantAttribute>(),
            metadata.GetCustomAttribute<PacketRoleAttribute>());

        Volatile.Write(ref page[slotIndex], created);
        return created;
    }

    private sealed class OpCodePolicy(
        IReadOnlyDictionary<Type, Attribute> sourceAttributes,
        PacketGrantAttribute? grantAttribute,
        PacketRoleAttribute? roleAttribute)
    {
        public IReadOnlyDictionary<Type, Attribute> SourceAttributes { get; } = sourceAttributes;

        public PacketGrantAttribute? GrantAttribute { get; } = grantAttribute;

        public PacketRoleAttribute? RoleAttribute { get; } = roleAttribute;

        public bool IsUnrestricted { get; } = grantAttribute is null && roleAttribute is null;
    }

    private sealed class DenyThrottleState
    {
        public long LastSentMs;
    }
}
