// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.SDK.Options;
using Nalix.SDK.Transport.Internal;

namespace Nalix.SDK.Transport.Extensions;

/// <summary>
/// Provides extension methods for performing cryptographic handshakes over a <see cref="TransportSession"/>.
/// </summary>
public static class HandshakeExtensions
{
    /// <summary>
    /// Performs the client-side X25519 handshake asynchronously over the connected <see cref="TransportSession"/>.
    /// </summary>
    /// <remarks>
    /// This method performs an authenticated Elliptic Curve Diffie-Hellman (ECDH) handshake using Curve25519.
    /// It generates an ephemeral key pair, exchanges public keys with the server, verifies server proofs 
    /// against a pinned <see cref="TransportOptions.ServerPublicKey"/>, and derives a shared session key.
    /// <para>
    /// Anonymous handshakes are forbidden for security reasons. The client MUST provide the expected 
    /// server public key in the session options to prevent Man-in-the-Middle (MitM) attacks.
    /// </para>
    /// Upon a successful handshake, the session's encryption settings (<see cref="SessionState.Secret"/>, 
    /// <see cref="SessionState.EncryptionEnabled"/>, etc.) are permanently updated to enforce AEAD 
    /// encryption for all subsequent outbound and inbound packets.
    /// </remarks>
    /// <param name="session">The connected transport session to perform the handshake on.</param>
    /// <param name="ct">A cancellation token that can be used to abort the handshake process.</param>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="session"/> is null.</exception>
    /// <exception cref="InvalidOperationException">Thrown if the session is not connected.</exception>
    /// <exception cref="ServerIdentityException">Thrown if the server cannot prove that it holds the expected key.</exception>
    /// <exception cref="NetworkException">Thrown if the handshake fails due to malformed packets or key agreement failures, or if the connection drops during the handshake.</exception>
    /// <exception cref="TimeoutException">Thrown if a handshake step does not complete within <see cref="TransportOptions.ConnectTimeoutMillis"/>.</exception>
    /// <exception cref="OperationCanceledException">Thrown if <paramref name="ct"/> is cancelled.</exception>
    public static async ValueTask HandshakeAsync(this ITransportSession session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (!session.IsConnected)
        {
            throw new InvalidOperationException("Session must be connected to perform handshake.");
        }

        if (string.IsNullOrEmpty(session.Options.ServerPublicKey) && !session.Options.AllowTofu)
        {
            throw new NetworkException("ServerPublicKey is required when AllowTofu is disabled.");
        }

        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Handshake.Started))
        {
            DiagnosticsEvents.Write(DiagnosticsEvents.Handshake.Started, new DiagnosticLog("SDK.HandshakeExtensions:Handshake", $"handshake-start server-key={(string.IsNullOrEmpty(session.Options.ServerPublicKey) ? "tofu" : "pinned")}"));
        }

        using ClientHandshake handshake = new(session, ct);
        await handshake.RunAsync().ConfigureAwait(false);
    }
}
