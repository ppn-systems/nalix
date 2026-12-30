// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Abstractions.Networking;
using Nalix.Environment.Configuration;
using Nalix.Runtime.Extensions;
using Nalix.Runtime.Internal.Diagnostics;
using Nalix.Runtime.Options;

namespace Nalix.Runtime.Internal.RateLimiting;

/// <summary>
/// Connection-scoped anti-spam guard for inbound directive responses.
/// Uses connection attributes to track last send times and suppress burst replies.
/// </summary>
internal static class DirectiveGuard
{
    /// <summary>
    /// How many refused requests of one category a connection gets answered within one cooldown. As many as wait in a
    /// full connection queue by default (<see cref="DispatchOptions.MaxPerConnectionQueue"/>), so that only a peer that
    /// floods the server reaches it.
    /// </summary>
    internal const int MaxRequestAnswers = 1024;

    private static readonly ThrottleKey s_keySuppressed = new("directive.suppressed");

    private static readonly DirectiveGuardOptions s_options = ConfigurationManager.Instance.Get<DirectiveGuardOptions>();

    static DirectiveGuard() => s_options.Validate();

    /// <summary>
    /// Attempts to acquire permission to send a directive for the provided attribute key.
    /// </summary>
    /// <param name="connection">Target connection.</param>
    /// <param name="stateSelector">A function to select the timestamp field from RuntimeConnectionState.</param>
    /// <param name="stateUpdater">An action to update the timestamp field in RuntimeConnectionState.</param>
    /// <param name="cooldownMs">
    /// Optional cooldown window in milliseconds. If null, <see cref="DirectiveGuardOptions.DefaultCooldownMs"/> is used.
    /// </param>
    /// <returns>
    /// <c>true</c> if sending is allowed now; otherwise <c>false</c> when suppressed by cooldown.
    /// </returns>
    public static bool TryAcquire(IConnection connection, Func<RuntimeConnectionState, long> stateSelector, Action<RuntimeConnectionState, long> stateUpdater, int? cooldownMs = null)
    {
        ArgumentNullException.ThrowIfNull(connection);

        int resolvedCooldownMs = cooldownMs ?? s_options.DefaultCooldownMs;
        if (resolvedCooldownMs <= 0)
        {
            return true;
        }

        RuntimeConnectionState state = connection.GetRuntimeState();

        lock (state.DirectiveGuardLock)
        {
            long nowMs = System.Environment.TickCount64;
            long lastSent = stateSelector(state);

            if (lastSent == 0 || unchecked(nowMs - lastSent) >= resolvedCooldownMs)
            {
                stateUpdater(state, nowMs);
                return true;
            }

            return false;
        }
    }

    /// <summary>
    /// Attempts to acquire permission to tell the peer that its packet was refused.
    /// </summary>
    /// <remarks>
    /// A packet with a sequence id may be a request whose caller waits for exactly this directive, so the cooldown does
    /// not silence it: only <see cref="MaxRequestAnswers"/> bounds how many are answered, and a refusal that stays
    /// unanswered for that is logged. A packet without one is told at most once per cooldown.
    /// </remarks>
    /// <param name="connection">Target connection.</param>
    /// <param name="sequenceId">The sequence id of the refused packet; 0 when it has none.</param>
    /// <param name="windowSelector">Selects the category of the directive.</param>
    /// <param name="cooldownMs">
    /// Optional cooldown window in milliseconds. If null, <see cref="DirectiveGuardOptions.DefaultCooldownMs"/> is used.
    /// </param>
    /// <returns><c>true</c> if the directive is to be sent; otherwise <c>false</c>.</returns>
    public static bool TryAcquireRefusal(IConnection connection, ushort sequenceId, DirectiveWindowSelector windowSelector, int? cooldownMs = null)
    {
        ArgumentNullException.ThrowIfNull(connection);

        int resolvedCooldownMs = cooldownMs ?? s_options.DefaultCooldownMs;
        if (resolvedCooldownMs <= 0)
        {
            return true;
        }

        RuntimeConnectionState state = connection.GetRuntimeState();

        lock (state.DirectiveGuardLock)
        {
            long nowMs = System.Environment.TickCount64;
            ref DirectiveWindow window = ref windowSelector(state);

            if (window.StartedAtMs == 0 || unchecked(nowMs - window.StartedAtMs) >= resolvedCooldownMs)
            {
                window.StartedAtMs = nowMs;
                window.Count = 1;
                return true;
            }

            if (sequenceId == 0)
            {
                return false;
            }

            if (window.Count < MaxRequestAnswers)
            {
                window.Count++;
                return true;
            }
        }

        connection.ThrottledDiagnosticWarning(
            DiagnosticsEvents.Internal.Warning,
            s_keySuppressed,
            "RT.DirectiveGuard:TryAcquireRefusal",
            $"refusal-unanswered ep={connection.NetworkEndpoint} limit={MaxRequestAnswers} window={resolvedCooldownMs}ms");
        return false;
    }
}

/// <summary>Selects the directives of one category from the state of a connection.</summary>
internal delegate ref DirectiveWindow DirectiveWindowSelector(RuntimeConnectionState state);

