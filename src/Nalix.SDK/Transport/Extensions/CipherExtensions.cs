// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Security;
using Nalix.Codec.ProtocolFrames;
using Nalix.Environment.Random;
using Nalix.SDK.Transport.Internal;

namespace Nalix.SDK.Transport.Extensions;

/// <summary>
/// Provides extension methods for changing a <see cref="TcpSession"/>'s cipher algorithm dynamically.
/// </summary>
public static class CipherExtensions
{
    /// <summary>
    /// Changes the active cipher suite of the connection by synchronizing with the server.
    /// Both sides will switch immediately after the request is transmitted.
    /// </summary>
    /// <param name="session">The connected transport session.</param>
    /// <param name="cipherSuite">The new cipher suite to use.</param>
    /// <param name="timeoutMs">The timeout for acknowledging the switch in milliseconds.</param>
    /// <param name="ct">A cancellation token for the operation.</param>
    /// <returns>A task representing the async operation.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="session"/> is null.</exception>
    /// <exception cref="NotSupportedException">Thrown if <paramref name="session"/> is a <see cref="DatagramSession"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown if <paramref name="cipherSuite"/> is not an authenticated suite (<see cref="CipherSuiteType.Chacha20Poly1305"/>
    /// or <see cref="CipherSuiteType.Salsa20Poly1305"/>), the only ones the server accepts.
    /// </exception>
    /// <exception cref="NetworkException">Thrown if the session is not connected.</exception>
    public static async ValueTask UpdateCipherAsync(
        this ITransportSession session,
        CipherSuiteType cipherSuite,
        int timeoutMs = 5000,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (session is DatagramSession)
        {
            throw new NotSupportedException("Datagram sessions always use ChaCha20-Poly1305 and do not support dynamic cipher switching.");
        }

        // The server disconnects on any other suite, and the client, which has already switched when it sends, would keep
        // a suite the server never used: a session resumed after the drop then has the two sides on different ciphers.
        if (cipherSuite is not (CipherSuiteType.Chacha20Poly1305 or CipherSuiteType.Salsa20Poly1305))
        {
            throw new ArgumentOutOfRangeException(nameof(cipherSuite), cipherSuite, "Only the authenticated suites Chacha20Poly1305 and Salsa20Poly1305 can be negotiated.");
        }

        TransportSession? transport = session as TransportSession;
        ushort seq = transport is not null
            ? transport.NextSequenceId()
            : (ushort)Csprng.GetInt32(1, ushort.MaxValue + 1);
        CipherSuiteType previousCipher = session.Options.Algorithm;

        // HACK: Payload Overloading.
        // We reuse the existing 'Control' packet to avoid creating a dedicated cipher packet.
        // Since CIPHER_UPDATE does not use the 'Reason' field, we safely cast our 1-byte 
        // CipherSuiteType into the 2-bytes ProtocolReason to carry it over the wire.
        // Both the request and the ACK come from the packet pool; return them whether the update succeeds or not.
        using Control req = session.NewControl(ControlType.CIPHER_UPDATE)
            .WithSeq(seq)
            .WithReason((ProtocolReason)cipherSuite)
            .Build();

        bool switched = false;

        void SWITCH_CIPHER()
        {
            session.Options.Algorithm = cipherSuite;
            switched = true;
        }

        // Use PacketAwaiter directly to tightly orchestrate the switch: 
        // 1. Subscribe Event
        // 2. Send (Encrypted with Old Cipher) and atomically switch local algorithm under the send lock
        // 3. Await Server's ACK (Which will be encrypted with New Cipher)
        try
        {
            using Control ack = await PacketAwaiter.AwaitAsync<Control>(
                session,
                predicate: p => p.Type == ControlType.CIPHER_UPDATE_ACK && p.SequenceId == seq,
                timeoutMs: timeoutMs,
                sendAsync: async token =>
                {
                    if (transport is not null)
                    {
                        await transport.SendThenSwitchAsync(req, SWITCH_CIPHER, token).ConfigureAwait(false);
                    }
                    else
                    {
                        await session.SendAsync(req, token).ConfigureAwait(false);
                        SWITCH_CIPHER();
                    }
                },
                ct: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            if (switched && transport is not { DeliversRekeyReliably: true })
            {
                RestoreCipher(session, previousCipher);
            }
            throw;
        }
    }

    /// <summary>
    /// Roll back the active cipher suite when a cipher update fails mid-flight.
    /// </summary>
    /// <param name="session">The client session whose cipher should be restored.</param>
    /// <param name="previousCipher">The cipher suite active before the update attempt.</param>
    /// <remarks>
    /// This keeps the client from drifting out of sync with the server when the ACK never arrives.
    /// </remarks>
    private static void RestoreCipher(ITransportSession session, CipherSuiteType previousCipher)
    {
        if (session.Options.Algorithm != previousCipher)
        {
            session.Options.Algorithm = previousCipher;
        }
    }
}
