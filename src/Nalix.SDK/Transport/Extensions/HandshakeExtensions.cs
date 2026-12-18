// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Codec.ProtocolFrames;
using Nalix.Codec.Security;
using Nalix.Codec.Security.Asymmetric;
using Nalix.Environment.Configuration;
using Nalix.Environment.Random;
using Nalix.SDK.Options;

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
    /// <exception cref="NetworkException">Thrown if the handshake fails due to malformed packets, invalid proofs, or key agreement failures.</exception>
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

        X25519.X25519KeyPair clientKey = X25519.GenerateKeyPair();

        Span<byte> clientNonceBytes = stackalloc byte[Bytes32.Size];
        Csprng.Fill(clientNonceBytes);
        Bytes32 clientNonce = new(clientNonceBytes);

        // Declared here so the finally below can scrub them on every exit path. This method is
        // async, so these locals live in a heap-allocated state machine rather than on the stack:
        // without the scrub the ephemeral private key, both Diffie-Hellman shared secrets and the
        // master secret stay readable in the GC heap long after the handshake finishes.
        Bytes32 sharedSecretEE = default;
        Bytes32 sharedSecretSE = default;
        Bytes32 masterSecret = default;
        Bytes32 sessionKey = default;

        TransportSession? transportSession = session as TransportSession;
        transportSession?.EnterNegotiation();

        try
        {
            using SessionInit clientHello = new();
            clientHello.Initialize(clientKey.PublicKey, clientNonce);

            TaskCompletionSource<IPacket> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (session.Options.ConnectTimeoutMillis > 0)
            {
                cts.CancelAfter(session.Options.ConnectTimeoutMillis);
            }

            using CancellationTokenRegistration reg = cts.Token.Register(() => tcs.TrySetCanceled(cts.Token));
#pragma warning disable CS0618
            // A packet that arrives after the other reply, the timeout or a cancel has no reader, so return it to the pool.
            IDisposable subChallenge = session.OnOnce<SessionChallenge>(
                predicate: _ => true,
                handler: p =>
                {
                    if (!tcs.TrySetResult(p))
                    {
                        p.Dispose();
                    }
                },
                disposeAfter: false);

            IDisposable subControl = session.OnOnce<Control>(
                predicate: p => p.Type == ControlType.ERROR && p.Reason == ProtocolReason.POW_REQUIRED,
                handler: p =>
                {
                    if (!tcs.TrySetResult(p))
                    {
                        p.Dispose();
                    }
                },
                disposeAfter: false);
#pragma warning restore CS0618

            using CompositeSubscription composite = session.Subscribe(subChallenge, subControl);

            await session.SendAsync(clientHello, encrypt: false, ct: ct).ConfigureAwait(false);
            IPacket response;
            try
            {
                response = await tcs.Task.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // ConnectTimeoutMillis ran out, not the caller's token: report a timeout, as the later steps do.
                throw new TimeoutException($"No SessionChallenge received within {session.Options.ConnectTimeoutMillis} ms.");
            }

            SessionChallenge serverHello;

            if (response is Control controlPacket)
            {
                controlPacket.Dispose();
                composite.Dispose(); // Dispose subChallenge early to avoid double-deserialize

                // --- Proof-of-Work Negotiation ---
                using Control powReq = new();
                powReq.Initialize(ControlType.POW_REQUEST, flags: PacketFlags.SYSTEM);

                using ProofOfWorkChallenge challenge = await session.RequestAsync<ProofOfWorkChallenge>(
                    powReq,
                    options: RequestOptions.Default.WithTimeout(session.Options.ConnectTimeoutMillis).WithEncrypt(false),
                    predicate: null,
                    ct: ct).ConfigureAwait(false);

                if (!challenge.Validate(out string? challengeReason))
                {
                    throw new NetworkException($"Malformed ProofOfWorkChallenge packet: {challengeReason}");
                }

                // Bounded by the same linked token as the handshake, so ConnectTimeoutMillis also bounds the solve.
                if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Handshake.ProofOfWorkRequested))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Handshake.ProofOfWorkRequested, new DiagnosticLog("SDK.HandshakeExtensions:Handshake", $"pow-requested difficulty={challenge.Difficulty}"));
                }
                long solution;
                try
                {
                    solution = ProofOfWorkSolver.SolveChallenge(challenge.Nonce.AsSpan(), challenge.Difficulty, challenge.TimestampTicks, cts.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        $"The proof-of-work challenge (difficulty {challenge.Difficulty}) was not solved within {session.Options.ConnectTimeoutMillis} ms.");
                }

                using ProofOfWorkProof proof = new();
                proof.Initialize(challenge.Nonce, challenge.Difficulty, challenge.TimestampTicks, challenge.Mac, solution, flags: PacketFlags.SYSTEM);

                // Pipeline the ProofOfWorkProof. We do not wait for a response; SessionInit will immediately follow.
                await session.SendAsync(proof, encrypt: false, ct: ct).ConfigureAwait(false);

                // Re-send SessionInit and wait for SessionChallenge
                serverHello = await session.RequestAsync<SessionChallenge>(
                    clientHello,
                    options: RequestOptions.Default.WithTimeout(session.Options.ConnectTimeoutMillis).WithEncrypt(false),
                    predicate: null,
                    ct: ct).ConfigureAwait(false);
            }
            else
            {
                serverHello = (SessionChallenge)response;
            }

            // The challenge is rented from the packet pool: return it however the handshake ends.
            using SessionChallenge challengeLease = serverHello;

            if (!serverHello.Validate(out string? reason))
            {
                throw new NetworkException($"Malformed SessionChallenge packet: {reason}");
            }

            sharedSecretEE = AGREE(clientKey.PrivateKey, serverHello.PublicKey, "Ephemeral");

            Bytes32 pinnedServerKey;
            string? tofuFetchedKeyHex = null;

            if (string.IsNullOrEmpty(session.Options.ServerPublicKey))
            {
                if (!session.Options.AllowTofu)
                {
                    throw new NetworkException("ServerPublicKey is required when AllowTofu is disabled.");
                }

                using Control request = new();
                request.Initialize(ControlType.PUBLIC_KEY_REQUEST, flags: PacketFlags.SYSTEM);

                using SessionTofu keyResponse = await session.RequestAsync<SessionTofu>(
                    request,
                    options: RequestOptions.Default.WithTimeout(session.Options.ConnectTimeoutMillis).WithEncrypt(false),
                    predicate: null,
                    ct: ct).ConfigureAwait(false);

                if (!keyResponse.Validate(out string? keyReason))
                {
                    throw new NetworkException($"Malformed SessionTofu response: {keyReason}");
                }

                pinnedServerKey = keyResponse.PublicKey;
                tofuFetchedKeyHex = pinnedServerKey.ToString();

                if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Handshake.TofuTrusted))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Handshake.TofuTrusted, new DiagnosticLog("SDK.HandshakeExtensions:Handshake", $"tofu-trusted server-key={tofuFetchedKeyHex} authenticated=false"));
                }
            }
            else
            {
                pinnedServerKey = Bytes32.Parse(session.Options.ServerPublicKey);
            }

            sharedSecretSE = AGREE(clientKey.PrivateKey, pinnedServerKey, "Static");

            masterSecret = HandshakeX25519.ComputeMasterSecret(sharedSecretEE, sharedSecretSE);

            Bytes32 transcriptHash = HandshakeX25519.ComputeTranscriptHash(
                clientKey.PublicKey,
                clientNonce,
                serverHello.PublicKey,
                serverHello.Nonce);

            Bytes32 expectedProof = HandshakeX25519.ComputeServerProof(masterSecret, transcriptHash);
            if (serverHello.Proof != expectedProof)
            {
                if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Handshake.ProofInvalid))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Handshake.ProofInvalid, new DiagnosticLog("SDK.HandshakeExtensions:Handshake", "server-proof-invalid possible-mitm=true"));
                }
                throw new NetworkException("SessionChallenge proof is invalid. Possible Man-in-the-Middle attack.");
            }

            sessionKey = HandshakeX25519.DeriveSessionKey(masterSecret, clientNonce, serverHello.Nonce, transcriptHash);

            // BUG-FIX: Apply established connection settings BEFORE receiving SERVER_FINISH.
            // The server applies encryption immediately after receiving CLIENT_FINISH, 
            // meaning SERVER_FINISH will be ENCRYPTED. 
            // If we don't set the secret/algorithm here, the background reader will fail to decrypt it.
            // The new key starts a new server-side session, so both directions restart at 0. Reset only now, with the
            // key: a handshake that fails before this point leaves the previous session resumable, and a resume
            // restores the server's counters for that session, so its frames must keep their numbers.
            session.ResetSequenceCounters();

            CipherSuiteType previousAlgorithm = session.Options.Algorithm;
            session.State.Secret = sessionKey;
            session.Options.Algorithm = CipherSuiteType.Chacha20Poly1305;

            using SessionProof clientFinish = new();
            clientFinish.Initialize(HandshakeX25519.ComputeClientProof(masterSecret, transcriptHash));

            // Note: RequestAsync uses encrypt: false by default for the request itself, 
            // which is correct as the server expects SESSION_PROOF as PLAIN.
            try
            {
                using SessionEstablished serverFinish = await session.RequestAsync<SessionEstablished>(
                    clientFinish,
                    options: RequestOptions.Default.WithTimeout(session.Options.ConnectTimeoutMillis).WithEncrypt(false),
                    predicate: null,
                    ct: ct).ConfigureAwait(false);

                if (!serverFinish.Validate(out string? finishReason))
                {
                    throw new NetworkException($"Malformed SessionEstablished packet: {finishReason}");
                }

                Bytes32 expectedFinish = HandshakeX25519.ComputeServerFinishProof(masterSecret, transcriptHash);
                if (serverFinish.Proof != expectedFinish)
                {
                    throw new NetworkException("SessionEstablished proof is invalid.");
                }

                // Finalize state
                if (tofuFetchedKeyHex is not null)
                {
                    session.Options.ServerPublicKey = tofuFetchedKeyHex;

                    if (!session.Options.PersistTofuKey)
                    {
                        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Handshake.TofuNotPersisted))
                        {
                            DiagnosticsEvents.Write(DiagnosticsEvents.Handshake.TofuNotPersisted, new DiagnosticLog("SDK.HandshakeExtensions:Handshake", "tofu-not-persisted reason=disabled"));
                        }
                    }
                    else if (session.Options.TofuKeyPersister is { } persister)
                    {
                        try
                        {
                            persister(tofuFetchedKeyHex);
                            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Handshake.TofuPersisted))
                            {
                                DiagnosticsEvents.Write(DiagnosticsEvents.Handshake.TofuPersisted, new DiagnosticLog("SDK.HandshakeExtensions:Handshake", "tofu-persisted target=custom"));
                            }
                        }
                        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                        {
                            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Handshake.TofuNotPersisted))
                            {
                                DiagnosticsEvents.Write(DiagnosticsEvents.Handshake.TofuNotPersisted, new DiagnosticLog("SDK.HandshakeExtensions:Handshake", "tofu-not-persisted reason=error", ex));
                            }
                        }
                    }
                    else if (OperatingSystem.IsBrowser())
                    {
                        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Handshake.TofuNotPersisted))
                        {
                            DiagnosticsEvents.Write(DiagnosticsEvents.Handshake.TofuNotPersisted, new DiagnosticLog("SDK.HandshakeExtensions:Handshake", "tofu-not-persisted reason=browser"));
                        }
                    }
                    else
                    {
                        try
                        {
                            ConfigurationManager.Instance.UpdateValue<TransportOptions>(nameof(TransportOptions.ServerPublicKey), tofuFetchedKeyHex);
                            ConfigurationManager.Instance.Flush();
                            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Handshake.TofuPersisted))
                            {
                                DiagnosticsEvents.Write(DiagnosticsEvents.Handshake.TofuPersisted, new DiagnosticLog("SDK.HandshakeExtensions:Handshake", "tofu-persisted"));
                            }
                        }
                        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                        {
                            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Handshake.TofuNotPersisted))
                            {
                                DiagnosticsEvents.Write(DiagnosticsEvents.Handshake.TofuNotPersisted, new DiagnosticLog("SDK.HandshakeExtensions:Handshake", "tofu-not-persisted reason=error", ex));
                            }
                        }
                    }
                }

                session.State.EncryptionEnabled = true;
                session.State.SessionToken = serverFinish.SessionToken;
                if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Handshake.Completed))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Handshake.Completed, new DiagnosticLog("SDK.HandshakeExtensions:Handshake", $"handshake-complete algorithm={session.Options.Algorithm}"));
                }
                transportSession?.NotifyReady();
            }
            // Logs non-fatal failures and never handles them (returns false), so the cleanup below still runs for every exception.
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex) && LOG_FAILURE(ex))
            {
            }
            catch
            {
                session.State.Secret = Bytes32.Zero;
                session.State.EncryptionEnabled = false;
                session.Options.Algorithm = previousAlgorithm;
                throw;
            }
        }
        finally
        {
            transportSession?.ExitNegotiation();
            clientKey.Wipe();
            Bytes32.Wipe(ref sharedSecretEE);
            Bytes32.Wipe(ref sharedSecretSE);
            Bytes32.Wipe(ref masterSecret);
            Bytes32.Wipe(ref sessionKey);
        }

        // X25519.Agreement throws InvalidOperationException for a low-order point (an all-zero shared secret). The key
        // comes from the server, so report it as the handshake failure it is, not as a session-state error.
        static Bytes32 AGREE(Bytes32 privateKey, Bytes32 publicKey, string which)
        {
            try
            {
                return X25519.Agreement(privateKey, publicKey);
            }
            catch (InvalidOperationException ex)
            {
                throw new NetworkException($"Handshake key agreement failed: {which} shared secret is all zero.", ex);
            }
        }

        static bool LOG_FAILURE(Exception ex)
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Handshake.Failed))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Handshake.Failed, new DiagnosticLog("SDK.HandshakeExtensions:Handshake", "handshake-failed", ex));
            }
            return false;
        }
    }
}
