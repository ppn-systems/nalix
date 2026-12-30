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
using Nalix.SDK.Transport.Extensions;

namespace Nalix.SDK.Transport.Internal;

/// <summary>
/// One client-side X25519 handshake: it owns the ephemeral key and every secret derived from it, and wipes them all on
/// dispose. Create one per attempt, call <see cref="RunAsync"/> once.
/// </summary>
internal sealed class ClientHandshake : IDisposable
{
    private readonly ITransportSession _session;
    private readonly CancellationToken _ct;
    private readonly Bytes32 _clientNonce;

    // The secrets are fields, not locals or parameters of the async steps: such a local lives in a heap-allocated state
    // machine, one copy per method it is handed to. Kept here there is one copy, which Dispose scrubs on every exit path;
    // without the scrub the ephemeral private key, both Diffie-Hellman shared secrets and the master secret would stay
    // readable in the GC heap long after the handshake finishes.
    private X25519.X25519KeyPair _clientKey;
    private Bytes32 _sharedSecretEE;
    private Bytes32 _sharedSecretSE;
    private Bytes32 _masterSecret;
    private Bytes32 _sessionKey;
    private Bytes32 _transcriptHash;

    internal ClientHandshake(ITransportSession session, CancellationToken ct)
    {
        _session = session;
        _ct = ct;
        _clientKey = X25519.GenerateKeyPair();

        Span<byte> clientNonceBytes = stackalloc byte[Bytes32.Size];
        Csprng.Fill(clientNonceBytes);
        _clientNonce = new Bytes32(clientNonceBytes);
    }

    /// <summary>Runs the whole exchange. When it returns, the session is encrypted and has been announced as ready.</summary>
    internal async ValueTask RunAsync()
    {
        using NegotiationScope negotiation = _session.BeginNegotiation();

        using SessionInit clientHello = new();
        clientHello.Initialize(_clientKey.PublicKey, _clientNonce);

        // The challenge is rented from the packet pool: return it however the handshake ends.
        using SessionChallenge serverHello = await this.RequestChallengeAsync(clientHello).ConfigureAwait(false);

        if (!serverHello.Validate(out string? reason))
        {
            throw new NetworkException($"Malformed SessionChallenge packet: {reason}");
        }

        _sharedSecretEE = AGREE(_clientKey.PrivateKey, serverHello.PublicKey, "Ephemeral");

        Bytes32 serverKey;
        string? tofuFetchedKeyHex = null;
        if (_session.Options.ServerPublicKey is { Length: > 0 } pinnedKeyHex)
        {
            serverKey = Bytes32.Parse(pinnedKeyHex);
        }
        else
        {
            serverKey = await this.FetchServerKeyAsync().ConfigureAwait(false);
            tofuFetchedKeyHex = serverKey.ToString();
        }

        this.DeriveKeys(serverHello, serverKey);
        await this.EstablishAsync(negotiation, tofuFetchedKeyHex).ConfigureAwait(false);
    }

    /// <summary>Scrubs the key pair and every derived secret.</summary>
    public void Dispose()
    {
        _clientKey.Wipe();
        Bytes32.Wipe(ref _sharedSecretEE);
        Bytes32.Wipe(ref _sharedSecretSE);
        Bytes32.Wipe(ref _masterSecret);
        Bytes32.Wipe(ref _sessionKey);
    }

    /// <summary>
    /// Sends SESSION_INIT and returns the server's SESSION_CHALLENGE, solving a proof-of-work first when the server asks
    /// for one. The caller owns the returned packet.
    /// </summary>
    private async Task<SessionChallenge> RequestChallengeAsync(SessionInit clientHello)
    {
        TaskCompletionSource<IPacket> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(_ct);
        if (_session.Options.ConnectTimeoutMillis > 0)
        {
            cts.CancelAfter(_session.Options.ConnectTimeoutMillis);
        }

        using CancellationTokenRegistration reg = cts.Token.Register(() => tcs.TrySetCanceled(cts.Token));
#pragma warning disable CS0618
        // A packet that arrives after the other reply, the timeout or a cancel has no reader, so return it to the pool.
        IDisposable subChallenge = _session.OnOnce<SessionChallenge>(
            predicate: _ => true,
            handler: p =>
            {
                if (!tcs.TrySetResult(p))
                {
                    p.Dispose();
                }
            },
            disposeAfter: false);

        IDisposable subControl = _session.OnOnce<Control>(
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

        // Registered before SESSION_INIT is sent: a drop from here on fails the wait at once, not at the connect timeout.
        DisconnectWatch disconnect = new(_session, error => tcs.TrySetException(Disconnected(error)));
        using CompositeSubscription composite = _session.Subscribe(subChallenge, subControl, disconnect);

        try
        {
            await _session.SendAsync(clientHello, encrypt: false, ct: _ct).ConfigureAwait(false);
        }
        catch
        {
            // The watch may already have failed the wait: observe that outcome so it is not left unobserved.
            _ = tcs.Task.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            throw;
        }

        // A drop before the watch was registered is not seen by it. TrySet keeps the first outcome, so a reply that
        // has already arrived still wins over this.
        if (!_session.IsConnected)
        {
            _ = tcs.TrySetException(Disconnected(null));
        }

        IPacket response;
        try
        {
            response = await tcs.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!_ct.IsCancellationRequested)
        {
            // ConnectTimeoutMillis ran out, not the caller's token: report a timeout, as the later steps do.
            throw new TimeoutException($"No SessionChallenge received within {_session.Options.ConnectTimeoutMillis} ms.");
        }

        if (response is not Control controlPacket)
        {
            return (SessionChallenge)response;
        }

        controlPacket.Dispose();
        composite.Dispose(); // Dispose subChallenge early to avoid double-deserialize

        return await this.RequestChallengeWithProofOfWorkAsync(clientHello, cts.Token).ConfigureAwait(false);
    }

    /// <summary>The failure reported when the session drops while SESSION_CHALLENGE is awaited.</summary>
    private static NetworkException Disconnected(Exception? error)
        => new($"Disconnected while waiting for {nameof(SessionChallenge)}.", error ?? new InvalidOperationException("The transport session was disconnected."));

    /// <summary>
    /// Requests and solves the server's proof-of-work, then sends SESSION_INIT again behind the proof.
    /// </summary>
    /// <param name="clientHello">The SESSION_INIT the server turned down.</param>
    /// <param name="solveToken">Bounds the solve; it is cancelled when the connect timeout runs out.</param>
    private async Task<SessionChallenge> RequestChallengeWithProofOfWorkAsync(SessionInit clientHello, CancellationToken solveToken)
    {
        using Control powReq = new();
        powReq.Initialize(ControlType.POW_REQUEST, flags: PacketFlags.SYSTEM);

        using ProofOfWorkChallenge challenge = await _session.RequestAsync<ProofOfWorkChallenge>(
            powReq,
            options: RequestOptions.Default.WithTimeout(_session.Options.ConnectTimeoutMillis).WithEncrypt(false),
            predicate: null,
            ct: _ct).ConfigureAwait(false);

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
            solution = ProofOfWorkSolver.SolveChallenge(challenge.Nonce.AsSpan(), challenge.Difficulty, challenge.TimestampTicks, solveToken);
        }
        catch (OperationCanceledException) when (!_ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"The proof-of-work challenge (difficulty {challenge.Difficulty}) was not solved within {_session.Options.ConnectTimeoutMillis} ms.");
        }

        using ProofOfWorkProof proof = new();
        proof.Initialize(challenge.Nonce, challenge.Difficulty, challenge.TimestampTicks, challenge.Mac, solution, flags: PacketFlags.SYSTEM);

        // Pipeline the ProofOfWorkProof. We do not wait for a response; SessionInit will immediately follow.
        await _session.SendAsync(proof, encrypt: false, ct: _ct).ConfigureAwait(false);

        // Re-send SessionInit and wait for SessionChallenge
        return await _session.RequestAsync<SessionChallenge>(
            clientHello,
            options: RequestOptions.Default.WithTimeout(_session.Options.ConnectTimeoutMillis).WithEncrypt(false),
            predicate: null,
            ct: _ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks the server for its static key (trust on first use). Nothing vouches for the answer.
    /// </summary>
    private async Task<Bytes32> FetchServerKeyAsync()
    {
        if (!_session.Options.AllowTofu)
        {
            throw new NetworkException("ServerPublicKey is required when AllowTofu is disabled.");
        }

        using Control request = new();
        request.Initialize(ControlType.PUBLIC_KEY_REQUEST, flags: PacketFlags.SYSTEM);

        using SessionTofu keyResponse = await _session.RequestAsync<SessionTofu>(
            request,
            options: RequestOptions.Default.WithTimeout(_session.Options.ConnectTimeoutMillis).WithEncrypt(false),
            predicate: null,
            ct: _ct).ConfigureAwait(false);

        if (!keyResponse.Validate(out string? keyReason))
        {
            throw new NetworkException($"Malformed SessionTofu response: {keyReason}");
        }

        Bytes32 serverKey = keyResponse.PublicKey;

        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Handshake.TofuTrusted))
        {
            DiagnosticsEvents.Write(DiagnosticsEvents.Handshake.TofuTrusted, new DiagnosticLog("SDK.HandshakeExtensions:Handshake", $"tofu-trusted server-key={serverKey} authenticated=false"));
        }

        return serverKey;
    }

    /// <summary>
    /// Computes the master secret, checks that the server proved it holds the key behind <paramref name="serverKey"/>,
    /// and derives the session key.
    /// </summary>
    private void DeriveKeys(SessionChallenge serverHello, Bytes32 serverKey)
    {
        _sharedSecretSE = AGREE(_clientKey.PrivateKey, serverKey, "Static");

        _masterSecret = HandshakeX25519.ComputeMasterSecret(_sharedSecretEE, _sharedSecretSE);

        _transcriptHash = HandshakeX25519.ComputeTranscriptHash(
            _clientKey.PublicKey,
            _clientNonce,
            serverHello.PublicKey,
            serverHello.Nonce);

        Bytes32 expectedProof = HandshakeX25519.ComputeServerProof(_masterSecret, _transcriptHash);
        if (serverHello.Proof != expectedProof)
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Handshake.ProofInvalid))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Handshake.ProofInvalid, new DiagnosticLog("SDK.HandshakeExtensions:Handshake", "server-proof-invalid possible-mitm=true"));
            }
            throw new ServerIdentityException("SessionChallenge proof is invalid. Possible Man-in-the-Middle attack.");
        }

        _sessionKey = HandshakeX25519.DeriveSessionKey(_masterSecret, _clientNonce, serverHello.Nonce, _transcriptHash);
    }

    /// <summary>
    /// Switches the session to the new key, exchanges the finishing proofs and commits. Any failure after the switch
    /// takes the key back.
    /// </summary>
    private async Task EstablishAsync(NegotiationScope negotiation, string? tofuFetchedKeyHex)
    {
        // BUG-FIX: Apply established connection settings BEFORE receiving SERVER_FINISH.
        // The server applies encryption immediately after receiving CLIENT_FINISH,
        // meaning SERVER_FINISH will be ENCRYPTED.
        // If we don't set the secret/algorithm here, the background reader will fail to decrypt it.
        // The new key starts a new server-side session, so both directions restart at 0. Reset only now, with the
        // key: a handshake that fails before this point leaves the previous session resumable, and a resume
        // restores the server's counters for that session, so its frames must keep their numbers.
        _session.ResetSequenceCounters();

        CipherSuiteType previousAlgorithm = _session.Options.Algorithm;
        _session.State.Secret = _sessionKey;
        _session.Options.Algorithm = CipherSuiteType.Chacha20Poly1305;

        using SessionProof clientFinish = new();
        clientFinish.Initialize(HandshakeX25519.ComputeClientProof(_masterSecret, _transcriptHash));

        // Note: RequestAsync uses encrypt: false by default for the request itself,
        // which is correct as the server expects SESSION_PROOF as PLAIN.
        try
        {
            using SessionEstablished serverFinish = await _session.RequestAsync<SessionEstablished>(
                clientFinish,
                options: RequestOptions.Default.WithTimeout(_session.Options.ConnectTimeoutMillis).WithEncrypt(false),
                predicate: null,
                ct: _ct).ConfigureAwait(false);

            if (!serverFinish.Validate(out string? finishReason))
            {
                throw new NetworkException($"Malformed SessionEstablished packet: {finishReason}");
            }

            Bytes32 expectedFinish = HandshakeX25519.ComputeServerFinishProof(_masterSecret, _transcriptHash);
            if (serverFinish.Proof != expectedFinish)
            {
                throw new ServerIdentityException("SessionEstablished proof is invalid.");
            }

            this.Commit(serverFinish, tofuFetchedKeyHex);
            negotiation.NotifyReady();
        }
        // Logs non-fatal failures and never handles them (returns false), so the cleanup below still runs for every exception.
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex) && LOG_FAILURE(ex))
        {
        }
        catch
        {
            _session.State.Secret = Bytes32.Zero;
            _session.State.EncryptionEnabled = false;
            _session.Options.Algorithm = previousAlgorithm;
            throw;
        }
    }

    private void Commit(SessionEstablished serverFinish, string? tofuFetchedKeyHex)
    {
        if (tofuFetchedKeyHex is not null)
        {
            _session.Options.ServerPublicKey = tofuFetchedKeyHex;
            this.PersistServerKey(tofuFetchedKeyHex);
        }

        _session.State.EncryptionEnabled = true;
        _session.State.SessionToken = serverFinish.SessionToken;
        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Handshake.Completed))
        {
            DiagnosticsEvents.Write(DiagnosticsEvents.Handshake.Completed, new DiagnosticLog("SDK.HandshakeExtensions:Handshake", $"handshake-complete algorithm={_session.Options.Algorithm}"));
        }
    }

    /// <summary>
    /// Stores a key accepted on first use, as the options ask for. A store that fails does not fail the handshake.
    /// </summary>
    private void PersistServerKey(string tofuFetchedKeyHex)
    {
        if (!_session.Options.PersistTofuKey)
        {
            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Handshake.TofuNotPersisted))
            {
                DiagnosticsEvents.Write(DiagnosticsEvents.Handshake.TofuNotPersisted, new DiagnosticLog("SDK.HandshakeExtensions:Handshake", "tofu-not-persisted reason=disabled"));
            }
        }
        else if (_session.Options.TofuKeyPersister is { } persister)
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

    // X25519.Agreement throws InvalidOperationException for a low-order point (an all-zero shared secret). The key
    // comes from the server, so report it as the handshake failure it is, not as a session-state error.
    private static Bytes32 AGREE(Bytes32 privateKey, Bytes32 publicKey, string which)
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

    private static bool LOG_FAILURE(Exception ex)
    {
        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Handshake.Failed))
        {
            DiagnosticsEvents.Write(DiagnosticsEvents.Handshake.Failed, new DiagnosticLog("SDK.HandshakeExtensions:Handshake", "handshake-failed", ex));
        }
        return false;
    }
}
