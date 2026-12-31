// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Binary;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Primitives;
using Nalix.Codec.ProtocolFrames;
using Nalix.Codec.Security.Hashing;
using Nalix.Environment.Time;
using Nalix.SDK.Transport.Internal;

namespace Nalix.SDK.Transport.Extensions;

/// <summary>
/// Provides reconnect and session resume helpers for <see cref="TcpSession"/>.
/// </summary>
public static class ResumeExtensions
{
    /// <summary>
    /// Domain-separation label prefixed to the message of the session resume RESPONSE proof.
    /// Must match <c>ResumeResponseProofLabel</c> in <c>Nalix.Runtime.Internal.Sessions.SessionResumeProof</c>.
    /// </summary>
    private static ReadOnlySpan<byte> ResumeResponseProofLabel => "nalix.resume.response"u8;

    /// <summary>
    /// Attempts to resume the existing session state on an already connected TCP session.
    /// </summary>
    /// <param name="session">The connected TCP session to resume.</param>
    /// <param name="ct">The cancellation token to observe.</param>
    /// <returns>The <see cref="ProtocolReason"/> reported by the server. <see cref="ProtocolReason.NONE"/> indicates success.</returns>
    public static async ValueTask<ProtocolReason> ResumeSessionAsync(this ITransportSession session, CancellationToken ct = default)
        => (await ResumeAsync(session, ct).ConfigureAwait(false)).Reason;

    /// <summary>
    /// Attempts the resume. Besides the reason it returns the failed proof of the server, which the reason alone
    /// (<see cref="ProtocolReason.NETWORK_ERROR"/>) does not tell apart from a dropped connection.
    /// </summary>
    private static async ValueTask<(ProtocolReason Reason, ServerIdentityException? IdentityFailure)> ResumeAsync(ITransportSession session, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (!session.IsConnected)
        {
            throw new InvalidOperationException("Session must be connected to perform resume.");
        }

        if (!HasResumeState(session.State))
        {
            return (ProtocolReason.SESSION_NOT_FOUND, null);
        }

        using SessionResume request = new();
        // The token is assigned to the session during the initial Handshake (SERVER_FINISH).
        request.Initialize(SessionResumeStage.REQUEST, session.State.SessionToken);

        // SEC-16: Compute proof-of-possession using HMAC-Keccak256(Secret, SessionToken || TimeWindow).
        // This proves to the server that we own the session secret and prevents replays via a sliding time window.
        Span<byte> proofBytes = stackalloc byte[32];
        Span<byte> messageBytes = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(messageBytes, session.State.SessionToken);
        BinaryPrimitives.WriteInt64LittleEndian(messageBytes[8..], Clock.UnixSecondsNow() / 30);

        // SEC-16: Use fast HMAC instead of slow PBKDF2 for session resumption.
        HmacKeccak256.Compute(session.State.Secret.AsSpan(), messageBytes, proofBytes);
        request.Proof = new Bytes32(proofBytes);

        using NegotiationScope negotiation = session.BeginNegotiation();

        try
        {
            using SessionResume response = await PacketAwaiter.AwaitAsync<SessionResume>(
                session,
                predicate: packet => packet.Stage == SessionResumeStage.RESPONSE,
                timeoutMs: session.Options.ResumeTimeoutMillis,
                sendAsync: token => session.SendAsync(request, encrypt: false, token),
                ct).ConfigureAwait(false);

            if (!response.Validate(out string? validationReason))
            {
                throw new NetworkException($"Malformed SessionResume response packet: {validationReason}");
            }

            if (response.Reason != ProtocolReason.NONE)
            {
                if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Resumption.Declined))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Resumption.Declined, new DiagnosticLog("SDK.ResumeExtensions:Resume", $"resume-declined reason={response.Reason}"));
                }
                return (response.Reason, null);
            }

            // The response proof is HMAC-Keccak256(Secret, label || NewToken || TimeWindow). The label keeps it apart
            // from a request proof, which would otherwise be a valid response proof for a response echoing the same token.
            ReadOnlySpan<byte> label = ResumeResponseProofLabel;
            Span<byte> responseMessageBytes = stackalloc byte[ResumeResponseProofLabel.Length + 16];
            label.CopyTo(responseMessageBytes);
            BinaryPrimitives.WriteUInt64LittleEndian(responseMessageBytes[label.Length..], response.SessionToken);
            Span<byte> windowBytes = responseMessageBytes[(label.Length + 8)..];
            Span<byte> expectedResponseProofBytes = stackalloc byte[Bytes32.Size];
            long currentWindow = Clock.UnixSecondsNow() / 30;
            bool proofValid = false;

            for (long w = currentWindow - 1; w <= currentWindow + 1; w++)
            {
                BinaryPrimitives.WriteInt64LittleEndian(windowBytes, w);
                HmacKeccak256.Compute(session.State.Secret.AsSpan(), responseMessageBytes, expectedResponseProofBytes);

                if (response.Proof == new Bytes32(expectedResponseProofBytes))
                {
                    proofValid = true;
                    break;
                }
            }

            if (!proofValid)
            {
                if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Resumption.ProofInvalid))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Resumption.ProofInvalid, new DiagnosticLog("SDK.ResumeExtensions:Resume", "resume-proof-invalid"));
                }
                throw new ServerIdentityException("Session resume response proof is invalid. Possible Man-in-the-Middle attack or clock skew.");
            }

            session.State.SessionToken = response.SessionToken;
            session.State.EncryptionEnabled = true;
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Resumption.Resumed))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Resumption.Resumed, new DiagnosticLog("SDK.ResumeExtensions:Resume", "resumed"));
            }
            negotiation.NotifyReady();
            return (ProtocolReason.NONE, null);
        }
        catch (OperationCanceledException ex)
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Resumption.Failed))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Resumption.Failed, new DiagnosticLog("SDK.ResumeExtensions:Resume", "resume-failed reason=canceled", ex));
            }
            return (ProtocolReason.CANCELLED, null);
        }
        catch (TimeoutException ex)
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Resumption.Failed))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Resumption.Failed, new DiagnosticLog("SDK.ResumeExtensions:Resume", "resume-failed reason=timeout", ex));
            }
            return (ProtocolReason.TIMEOUT, null);
        }
        catch (NetworkException ex)
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Resumption.Failed))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Resumption.Failed, new DiagnosticLog("SDK.ResumeExtensions:Resume", "resume-failed reason=network-error", ex));
            }
            return (ProtocolReason.NETWORK_ERROR, ex as ServerIdentityException);
        }
        catch (InvalidOperationException ex)
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Resumption.Failed))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Resumption.Failed, new DiagnosticLog("SDK.ResumeExtensions:Resume", "resume-failed reason=invalid-state", ex));
            }
            return (ProtocolReason.STATE_VIOLATION, null);
        }
    }

    /// <summary>
    /// Connects the session, then tries resume first and falls back to a full handshake when allowed.
    /// </summary>
    /// <param name="session">The TCP session to connect and resume.</param>
    /// <param name="host">The optional host override.</param>
    /// <param name="port">The optional port override.</param>
    /// <param name="ct">The cancellation token to observe.</param>
    /// <returns><see langword="true"/> when resume succeeded; <see langword="false"/> when a fresh handshake was used.</returns>
    public static async ValueTask<bool> ConnectWithResumeAsync(
        this ITransportSession session,
        string? host = null,
        ushort? port = null,
        CancellationToken ct = default)
        => await session.ConnectWithResumeDetailedAsync(host, port, ct).ConfigureAwait(false) == ProtocolReason.NONE;

    /// <summary>
    /// Connects the session, tries resume when configured and possible, and returns why a full handshake was used.
    /// </summary>
    /// <param name="session">The TCP session to connect and resume.</param>
    /// <param name="host">The optional host override.</param>
    /// <param name="port">The optional port override.</param>
    /// <param name="ct">The cancellation token to observe.</param>
    /// <returns>
    /// <see cref="ProtocolReason.NONE"/> when resume succeeded; otherwise the reason resume was skipped or rejected before fallback handshake completed.
    /// </returns>
    /// <exception cref="ServerIdentityException">
    /// The server could not prove its key in the fallback handshake, or its resume proof is invalid and
    /// <see cref="Options.TransportOptions.ResumeFallbackToHandshake"/> is off. With the fallback on, an invalid resume
    /// proof (which a wrong clock causes too) leads to a handshake, which checks the server's key.
    /// </exception>
    public static async ValueTask<ProtocolReason> ConnectWithResumeDetailedAsync(
        this ITransportSession session,
        string? host = null,
        ushort? port = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);

        await session.ConnectAsync(host, port, ct).ConfigureAwait(false);

        ProtocolReason reason;
        if (!session.Options.ResumeEnabled)
        {
            reason = ProtocolReason.LOCAL_POLICY;
        }
        else if (!HasResumeState(session.State))
        {
            reason = ProtocolReason.SESSION_NOT_FOUND;
        }
        else
        {
            using (session.Options.ResumeFallbackToHandshake ? session.SuppressDisconnects() : default)
            {
                (reason, ServerIdentityException? identityFailure) = await ResumeAsync(session, ct).ConfigureAwait(false);
                if (reason == ProtocolReason.NONE)
                {
                    return ProtocolReason.NONE;
                }

                // ResumeSessionAsync reports the caller's cancellation as CANCELLED; surface it as cancellation
                // rather than as a resume failure or a fallback handshake on an already-cancelled token.
                ct.ThrowIfCancellationRequested();

                if (!session.Options.ResumeFallbackToHandshake)
                {
                    throw identityFailure ?? new NetworkException($"Session resume failed: {reason}");
                }

                if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Resumption.Fallback))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Resumption.Fallback, new DiagnosticLog("SDK.ResumeExtensions:ConnectWithResume", $"resume-fallback reason={reason}"));
                }

                await session.ReplaceConnectionAsync(host, port, ct).ConfigureAwait(false);
            }
        }

        await HandshakeAfterResumeFallbackAsync(session, ct).ConfigureAwait(false);
        return reason;
    }

    // HandshakeAsync sends all handshake frames with explicit encrypt=false and only flips
    // EncryptionEnabled=true once SessionEstablished is verified, so we must NOT mutate
    // the shared session.State.EncryptionEnabled flag here (SEC-06).
    private static ValueTask HandshakeAfterResumeFallbackAsync(ITransportSession session, CancellationToken ct)
        => session.HandshakeAsync(ct);

    /// <summary>
    /// Checks whether the session has enough state to attempt resume.
    /// </summary>
    /// <param name="state">The session state to inspect.</param>
    /// <returns><see langword="true"/> when the session has a token and secret.</returns>
    private static bool HasResumeState(SessionState state) => state.SessionToken != 0 && !state.Secret.IsZero;
}
