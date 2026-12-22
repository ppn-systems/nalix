// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Packets;

namespace Nalix.SDK.Transport.Internal;

/// <summary>
/// The abilities a <see cref="TransportSession"/> has beyond the public <see cref="ITransportSession"/> contract, each
/// with the behavior of a session that lacks it (a decorator, a fake, any other implementation of the interface).
/// The SDK's extension methods ask here instead of testing for the concrete type themselves.
/// </summary>
internal static class SessionCapabilities
{
    /// <summary>
    /// Gives <paramref name="request"/> the <c>SequenceId</c> its replies are correlated on. A session without its own
    /// counter leaves the packet as the caller built it.
    /// </summary>
    /// <returns>The <c>SequenceId</c> the request carries afterwards.</returns>
    internal static ushort PrepareSequenceId(this ITransportSession session, IPacket request)
    {
        if (session is TransportSession transport)
        {
            _ = transport.StampSequenceIdForOperation(request);
        }

        return request.Header.SequenceId;
    }

    /// <summary>
    /// Sends <paramref name="packet"/>, then runs <paramref name="afterWrite"/>. Reliable transports run it under their send
    /// lock, so no other frame gets in between; a session without that guarantee runs it once the send has completed.
    /// </summary>
    internal static Task SendAndSwitchAsync(this ITransportSession session, IPacket packet, Action afterWrite, CancellationToken ct)
    {
        return session is TransportSession transport
            ? transport.SendThenSwitchAsync(packet, afterWrite, ct)
            : SEND_THEN_RUN(session, packet, afterWrite, ct);

        static async Task SEND_THEN_RUN(ITransportSession session, IPacket packet, Action afterWrite, CancellationToken ct)
        {
            await session.SendAsync(packet, ct).ConfigureAwait(false);
            afterWrite();
        }
    }

    /// <summary>
    /// Gets whether a written key or cipher switch is certain to reach the server in order, see
    /// <see cref="TransportSession.DeliversRekeyReliably"/>. Unknown sessions are assumed not to give that guarantee.
    /// </summary>
    internal static bool DeliversSwitchReliably(this ITransportSession session)
        => session is TransportSession { DeliversRekeyReliably: true };

    /// <summary>
    /// Marks a handshake or resume as in progress until the returned scope is disposed.
    /// </summary>
    internal static NegotiationScope BeginNegotiation(this ITransportSession session) => new(session as TransportSession);

    /// <summary>
    /// Holds back public disconnect notifications until the returned scope is disposed.
    /// </summary>
    internal static DisconnectSuppressionScope SuppressDisconnects(this ITransportSession session) => new(session as TransportSession);

    /// <summary>
    /// Replaces the connection after a failed resume, so that a full handshake can start on a fresh one. A session that
    /// cannot swap its socket quietly is disconnected and connected again.
    /// </summary>
    internal static Task ReplaceConnectionAsync(this ITransportSession session, string? host, ushort? port, CancellationToken ct)
    {
        return session is TransportSession transport
            ? transport.ReconnectForResumeFallbackAsync(host, port, ct)
            : RECONNECT(session, host, port, ct);

        static async Task RECONNECT(ITransportSession session, string? host, ushort? port, CancellationToken ct)
        {
            if (session.IsConnected)
            {
                await session.DisconnectAsync().ConfigureAwait(false);
            }

            await session.ConnectAsync(host, port, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Gets the table to register a pending request in, or <see langword="null"/> when the session does not feed one and
    /// the request must subscribe to its events.
    /// </summary>
    internal static PendingRequestTable? GetDirectPendingRequests(this ITransportSession session)
        => session is TransportSession { HasDirectPendingDispatch: true } transport ? transport.PendingRequests : null;
}

/// <summary>A handshake or resume in progress. Does nothing for a session that does not track negotiation.</summary>
internal readonly struct NegotiationScope : IDisposable
{
    private readonly TransportSession? _session;

    internal NegotiationScope(TransportSession? session)
    {
        _session = session;
        session?.EnterNegotiation();
    }

    /// <summary>Announces that the session is ready for application traffic. The negotiation still ends on dispose.</summary>
    internal void NotifyReady() => _session?.NotifyReady();

    /// <inheritdoc/>
    public void Dispose() => _session?.ExitNegotiation();
}

/// <summary>A span during which public disconnect notifications are held back. The default value holds back nothing.</summary>
internal readonly struct DisconnectSuppressionScope : IDisposable
{
    private readonly TransportSession? _session;

    internal DisconnectSuppressionScope(TransportSession? session)
    {
        _session = session;
        session?.EnterSuppressDisconnect();
    }

    /// <inheritdoc/>
    public void Dispose() => _session?.ExitSuppressDisconnect();
}
