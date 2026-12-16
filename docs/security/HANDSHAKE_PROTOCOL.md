# Nalix Handshake & Wire Security Protocol Specification

**Status:** Normative (matches `Nalix.Codec`, `Nalix.Runtime`, `Nalix.SDK`)  
**Target Frameworks:** .NET 10 / .NET 11  
**Primary Implementations:**
- [`HandshakeX25519`](../../src/Nalix.Codec/Security/HandshakeX25519.cs)
- [`EnvelopeCipher`](../../src/Nalix.Codec/Security/EnvelopeCipher.cs) & [`EnvelopeFormat`](../../src/Nalix.Codec/Security/Internal/EnvelopeFormat.cs)
- [`HandshakeHandlers`](../../src/Nalix.Runtime/Handlers/HandshakeHandlers.cs) & [`SessionHandlers`](../../src/Nalix.Runtime/Handlers/SessionHandlers.cs)
- [`HandshakeExtensions`](../../src/Nalix.SDK/Transport/Extensions/HandshakeExtensions.cs) & [`RekeyExtensions`](../../src/Nalix.SDK/Transport/Extensions/RekeyExtensions.cs)
- [`DatagramKeySchedule`](../../src/Nalix.Codec/Security/Datagram/DatagramKeySchedule.cs)

---

## 1. Overview & Design Goals

Nalix uses a custom, zero-allocation binary handshake and per-packet authenticated encryption protocol over TCP, WebSocket, and the Nalix Datagram Protocol (NDP v1). Unlike TLS, it does not rely on X.509 certificates or ASN.1 parsing; instead, it uses an authenticated X25519 (`EE + SE`) key exchange modeled closely after **`Noise_NK`** (`<- s` pre-message server static key, `-> e, es`, `<- e, ee`), with out-of-band server public key pinning (or optional explicit Trust-On-First-Use).

Design goals:
- **Forward secrecy** via fresh ephemeral X25519 key pairs (`e_C`, `e_S`) per handshake.
- **Server authentication & MitM resistance** via static-ephemeral agreement (`s_S × e_C`) bound into the master secret and transcript proofs.
- **Per-packet authenticated encryption** (`ChaCha20-Poly1305` default; `Salsa20-Poly1305` opt-in via `CIPHER_UPDATE`).
- **Pre-authentication DoS mitigation** via an adaptive Proof-of-Work (PoW) puzzle gate and per-connection control cooldowns (`DirectiveGuard`).
- **Zero-allocation hot path** with explicit key scrubbing (`Bytes32.Wipe`, `X25519KeyPair.Wipe`, `MemorySecurity.ZeroMemory`).

---

## 2. Cryptographic Primitives & Key Hygiene

| Role | Primitive | Parameters / Notes | Source |
| :--- | :--- | :--- | :--- |
| Key Agreement | X25519 (Curve25519, RFC 7748) | 32-byte keys; standard clamping (`priv[0] &= 248`, `priv[31] &= 127`, `priv[31] \|= 64`); all-zero shared secrets MUST be rejected (`IsZero`) | [`X25519.cs`](../../src/Nalix.Codec/Security/Asymmetric/X25519.cs) |
| Hash / PRF | Keccak-256 / HMAC-Keccak256 | 32-byte digest | [`Keccak256.cs`](../../src/Nalix.Codec/Security/Hashing/Keccak256.cs), [`HmacKeccak256.cs`](../../src/Nalix.Codec/Security/Hashing/HmacKeccak256.cs) |
| KDF | HKDF-Keccak256 (RFC 5869) | `Extract(salt, ikm) = HMAC-Keccak256(salt, ikm)`; single-block `Expand(prk, info) = HMAC-Keccak256(prk, info \|\| 0x01)` (`MaxInfoLength = 256` bytes) | [`HkdfKeccak256.cs`](../../src/Nalix.Codec/Security/HkdfKeccak256.cs) |
| Stream AEAD | ChaCha20-Poly1305 (default), Salsa20-Poly1305 (opt-in) | 32-byte key; 12-byte nonce (ChaCha20) or 8-byte nonce (Salsa20); 16-byte Poly1305 tag | [`EnvelopeCipher.cs`](../../src/Nalix.Codec/Security/EnvelopeCipher.cs) |
| CSPRNG | OS CSPRNG (`RandomNumberGenerator`) | Used for ephemeral keys, 32-byte nonces, PoW keys, and AEAD nonces | [`Csprng.cs`](../../src/Nalix.Environment/Random/Csprng.cs) |
| Constant-Time Equality | `Bytes32.Equals` / `BitwiseOperations.FixedTimeEquals` | AVX2/SSE4.1 `TestZ(Xor)` with scalar XOR/OR fallback for `Bytes32`; fixed-time comparison for PoW MACs | [`Bytes32.cs`](../../src/Nalix.Abstractions/Primitives/Bytes32.cs), [`ProofOfWork.cs`](../../src/Nalix.Codec/Security/ProofOfWork.cs) |
| Memory Scrubbing | `Bytes32.Wipe`, `X25519KeyPair.Wipe`, `MemorySecurity.ZeroMemory` | Annotated `[MethodImpl(MethodImplOptions.NoInlining \| MethodImplOptions.NoOptimization)]` to defeat JIT dead-store elimination; `HandshakeContext.ResetForPool()` scrubs pooled state | [`HandshakeHandlers.cs`](../../src/Nalix.Runtime/Handlers/HandshakeHandlers.cs) |

### 2.1 Cryptographic Rationale: Custom Managed Primitives & Keccak-256 vs. FIPS 202 SHA3-256

1. **Why managed `Span<T>` primitives instead of OS/native libraries:**
   - Nalix implements `X25519`, `ChaCha20`, `Poly1305`, `Keccak256`, `HmacKeccak256`, and `HkdfKeccak256` directly in managed C# (`Nalix.Codec.Security`) so client and server packages run identically on **Blazor WebAssembly** (where OS CNG/OpenSSL/libsodium are unavailable), stay **Native AOT / trimming compatible**, and operate with zero heap allocations on hot paths.
   - Because all primitives are custom managed implementations, their constant-time properties and edge cases are verified in CI via **Google Wycheproof** test vectors ([`X25519WycheproofTests`](../../tests/Nalix.Codec.Tests/Security/Asymmetric/X25519WycheproofTests.cs), [`ChaCha20Poly1305WycheproofTests`](../../tests/Nalix.Codec.Tests/Security/Aead/ChaCha20Poly1305WycheproofTests.cs)) and **`dudect`-style Welch's t-test** timing checks ([`ConstantTimeTimingTests`](../../tests/Nalix.Codec.Tests/Security/ConstantTimeTimingTests.cs)).
2. **Why original Keccak-256 (`0x01`) rather than FIPS 202 SHA3-256 (`0x06`):**
   - [`Keccak256`](../../src/Nalix.Codec/Security/Hashing/Keccak256.cs) uses the **original Keccak sponge padding (`0x01 … 0x80`)** (the Ethereum/Web3 variant) rather than **FIPS 202 SHA3-256 (`0x06 … 0x80`)**, and `HmacKeccak256` / `HkdfKeccak256` build on top of it.
   - Both variants share the same 1600-bit Keccak-f[1600] permutation, 1088-bit rate, and 512-bit capacity; only the domain separation byte differs (`0x01` vs. `0x06`).
   - Retaining `Keccak256` preserves wire compatibility across the current major protocol version. Migrating to FIPS 202 `SHA3-256` or `KMAC256` is breaking on the wire and is deferred to a future major version.

---

## 3. Wire Formats & Opcodes

### 3.1 Standard Packet Header (6 bytes)

Every control and application packet begins with a 6-byte `PacketHeader` (`[StructLayout(LayoutKind.Explicit, Pack = 1)]`):

| Offset | Size | Field | Type | Description |
| :--- | :--- | :--- | :--- | :--- |
| `0` | 2 | `OpCode` | `ushort` | Operation code (`ProtocolOpCode` for `0x0000..0x00FF`) |
| `2` | 1 | `Flags` | `PacketFlags` | System/encryption/compression flags (`PacketFlags.SYSTEM` during handshake) |
| `3` | 1 | `Priority` | `PacketPriority` | Scheduling priority (`URGENT` for handshake/PoW, `HIGH` for TOFU) |
| `4` | 2 | `SequenceId` | `ushort` | Request/response correlation identifier |

### 3.2 Handshake & Session Control Opcodes

All handshake, PoW, TOFU, and session resume frames use `SerializeLayout.Explicit` and carry `PacketFlags.SYSTEM`:

| OpCode | Name | Packet Type | Explicit Fields (`[SerializeOrder]`) | Payload Size |
| :--- | :--- | :--- | :--- | :--- |
| `0x0000` | `SESSION_INIT` | `SessionInit` | `[0] PublicKey` (`Bytes32`), `[1] Nonce` (`Bytes32`) | 64 B |
| `0x0001` | `SYSTEM_CONTROL` | `Control` | `Type` (`ControlType`), `SequenceId`, `Flags`, `Reason` (`ProtocolReason`) | Control frame |
| `0x0002` | `SESSION_SIGNAL` | `SessionResume` | `[0] Stage` (`SessionResumeStage`, 1 B), `[1] SessionToken` (`ulong`, 8 B), `[2] Reason` (`ProtocolReason`, 2 B), `[3] Proof` (`Bytes32`, 32 B) | 43 B |
| `0x0003` | `SESSION_PROOF` | `SessionProof` | `[0] Proof` (`Bytes32`) | 32 B |
| `0x0005` | `SESSION_TOFU` | `SessionTofu` | `[0] PublicKey` (`Bytes32`) | 32 B |
| `0x0006` | `SESSION_CHALLENGE` | `SessionChallenge` | `[0] PublicKey` (`Bytes32`), `[1] Nonce` (`Bytes32`), `[2] Proof` (`Bytes32`) | 96 B |
| `0x0007` | `SESSION_ESTABLISHED` | `SessionEstablished` | `[0] Proof` (`Bytes32`), `[1] SessionToken` (`ulong`) | 40 B |
| `0x000A` | `POW_CHALLENGE` | `ProofOfWorkChallenge` | `[0] Nonce` (`Bytes32`), `[1] Difficulty` (`byte`), `[2] TimestampTicks` (`long`), `[3] Mac` (`Bytes32`) | 73 B |
| `0x000B` | `POW_PROOF` | `ProofOfWorkProof` | `[0] Nonce` (`Bytes32`), `[1] Difficulty` (`byte`), `[2] TimestampTicks` (`long`), `[3] Mac` (`Bytes32`), `[4] Solution` (`long`) | 81 B |
| `0x000C` | `DATAGRAM_TICKET` | `DatagramTicket` | Issued over established stream session for NDP v1 datagram setup | Variable |

Validation rules (`IPacketValidatable`):
- `SessionInit`: `PublicKey != 0` and `Nonce != 0`.
- `SessionChallenge`: `PublicKey != 0`, `Nonce != 0`, and `Proof != 0`.
- `SessionProof` / `SessionEstablished`: `Proof != 0`.
- `SessionTofu`: `PublicKey != 0`.

### 3.3 Encrypted Envelope Format (`EnvelopeFormat`)

Once encryption is active on a stream session, every outbound frame is wrapped in an AEAD envelope:

```text
+----------------------------------+------------------+--------------------+--------------+
| Header (12 bytes)                | Nonce (8 or 12B) | Ciphertext (N B)   | Tag (16 B)   |
+----------------------------------+------------------+--------------------+--------------+
```

`EnvelopeHeader` (12 bytes):

| Offset | Size | Field | Value / Encoding |
| :--- | :--- | :--- | :--- |
| `0..3` | 4 | `MAGIC` | `"NALX"` (`0x584C414E` little-endian) |
| `4` | 1 | `VERSION` | `1` (`EnvelopeFormat.CurrentVersion`) |
| `5` | 1 | `TYPE` | `CipherSuiteType` (`Chacha20Poly1305`, `Salsa20Poly1305`) |
| `6` | 1 | `FLAGS` | Reserved (`0`) |
| `7` | 1 | `NONCE_LEN` | `12` (ChaCha20-Poly1305) or `8` (Salsa20-Poly1305) |
| `8..11` | 4 | `SEQ` | `uint` little-endian sequence number |

**AEAD Associated Data (AAD):**

```text
AAD = header (12 bytes) || nonce (NONCE_LEN bytes) || userAAD
```

The receiver MUST pass `expectedAlgorithm` to `EnvelopeCipher.Decrypt` / `TryDecrypt` to prevent algorithm downgrade attacks, and validates `SEQ` against `ReceiveSequence` (`SequenceCounter`) to prevent replay.

---

## 4. Transcript & Key Schedule

### 4.1 Transcript Composition (144 bytes)

Both client and server compose the exact same 144-byte length-prefixed transcript buffer (`TryComposeTranscriptBuffer`):

```text
transcript =
    len32_le(32) || C_epk   (32 B)
 || len32_le(32) || C_nonce (32 B)
 || len32_le(32) || S_epk   (32 B)
 || len32_le(32) || S_nonce (32 B)

transcript_hash = Keccak256(transcript)   // 32 bytes
```

### 4.2 Handshake Key Derivation (`HandshakeX25519`)

Compared to standard `Noise_NK` (which updates a running chaining key `ck` via `MixKey` and `EncryptAndHash`), Nalix derives a single `master_secret` from `EE || SE` and binds the transcript via explicit HKDF-Keccak256 key-confirmation proofs (`server_proof`, `client_proof`, `server_finish`):

Let:
- `e_C`, `C_epk`: client ephemeral X25519 private/public key pair
- `e_S`, `S_epk`: server ephemeral X25519 private/public key pair
- `s_S`, `S_spk`: server static identity X25519 private/public key pair (`certificate.private`)

```text
shared_secret_EE = X25519(e_S, C_epk) == X25519(e_C, S_epk)   // MUST NOT be all-zero
shared_secret_SE = X25519(s_S, C_epk) == X25519(e_C, S_spk)   // MUST NOT be all-zero

master_secret    = HKDF-Extract(salt = empty, ikm = shared_secret_EE || shared_secret_SE)

server_proof     = HKDF-Expand(master_secret, "nalix-handshake/server-proof"  || transcript_hash)
client_proof     = HKDF-Expand(master_secret, "nalix-handshake/client-proof"  || transcript_hash)
server_finish    = HKDF-Expand(master_secret, "nalix-handshake/server-finish" || transcript_hash)

session_key      = HKDF-Expand(master_secret, "nalix-handshake/session" || C_nonce || S_nonce || transcript_hash)
```

### 4.3 Mid-Session Rekey (`DeriveRekeySecret`)

```text
next_session_key = HKDF-Expand(current_session_key, "nalix-session/rekey")
```

### 4.4 NDP v1 Datagram Key Schedule (`DatagramKeySchedule`)

Over an established stream session, a `DATAGRAM_TICKET` binds a 16-byte `TicketNonce` and `ConnectionId` (`ulong`) to derive directional datagram keys:

```text
dgram_secret = HKDF-Expand(session_secret, "nalix-dgram/v1" || ConnectionId (u64 LE) || TicketNonce (16 B))
c2s_secret   = HKDF-Expand(dgram_secret, "nalix-dgram/c2s")
s2c_secret   = HKDF-Expand(dgram_secret, "nalix-dgram/s2c")

key(x)       = HKDF-Expand(x, "key")
iv(x)        = HKDF-Expand(x, "iv")[0..12]
next(x)      = HKDF-Expand(x, "nalix-dgram/ku")

aead_nonce(iv, packet_number) = iv XOR (0x00000000 || packet_number_be64)
```

---

## 5. Protocol Flows

### 5.1 Standard Pinned Handshake (1.5 RTT)

The client knows `S_spk` out-of-band (`TransportOptions.ServerPublicKey`) and rejects anonymous connections unless `AllowTofu` is explicitly enabled.

```mermaid
sequenceDiagram
    participant C as Client (e_C, C_nonce, pinned S_spk)
    participant S as Server (s_S, S_spk)

    Note over C: Reset Send/Receive SequenceCounter = 0
    C->>S: [plain] SESSION_INIT(C_epk, C_nonce)
    Note over S: Generate e_S, S_nonce<br/>EE = X25519(e_S, C_epk), SE = X25519(s_S, C_epk)<br/>Derive master_secret, transcript_hash, session_key<br/>Compute server_proof
    S->>C: [plain] SESSION_CHALLENGE(S_epk, S_nonce, server_proof)
    Note over C: Compute EE, SE, master_secret, transcript_hash<br/>Verify server_proof (constant-time)<br/>Derive session_key; switch client Secret & ChaCha20-Poly1305
    C->>S: [plain] SESSION_PROOF(client_proof)
    Note over S: Verify client_proof (constant-time)<br/>Set connection.Secret = session_key, ChaCha20-Poly1305<br/>Reset SendSequence = 0, ReceiveSequence = 0<br/>Level = ESTABLISHED, HandshakeEstablished = true
    S->>C: [AEAD: session_key] SESSION_ESTABLISHED(server_finish, ConnectionId)
    Note over C: Verify server_finish; handshake complete
```

Critical ordering invariant:
- The client installs `session_key` and `ChaCha20-Poly1305` **after** sending `SESSION_PROOF` (plain) and **before** awaiting `SESSION_ESTABLISHED`, because the server switches to encrypted transport immediately upon validating `SESSION_PROOF` and therefore sends `SESSION_ESTABLISHED` encrypted.

### 5.2 Optional Proof-of-Work Pre-Handshake Gate

When `IProofOfWorkPolicy.IsUnderAttack` is `true` and `connection.Level < PermissionLevel.POW_VERIFIED`:

```mermaid
sequenceDiagram
    participant C as Client
    participant S as Server

    C->>S: [plain] SESSION_INIT(C_epk, C_nonce)
    S->>C: [plain] CONTROL(ERROR, POW_REQUIRED)
    Note over S: Extend idle timeout to adaptive [5s..60s]
    C->>S: [plain] CONTROL(POW_REQUEST)
    Note over S: CreateChallenge(diff, ConnectionId, TickCount64)<br/>mac = HMAC-Keccak256(s_hmacKey, nonce || diff || ts || connId)
    S->>C: [plain] POW_CHALLENGE(nonce, diff, ts, mac)
    Note over C: Solve Keccak256(nonce || diff || ts || solution)<br/>for >= diff leading zero bits
    C->>S: [plain] POW_PROOF(nonce, diff, ts, mac, solution)
    Note over S: Check diff in [1..32] and >= currently required diff,<br/>ts in [-5s..+30s], FixedTimeEquals(mac), HasLeadingZeroBits<br/>Elevate connection.Level = POW_VERIFIED
    C->>S: [plain] SESSION_INIT(C_epk, C_nonce)
```

### 5.3 TOFU Identity Discovery (Opt-In Only)

If `ServerPublicKey` is empty and `AllowTofu == true`, after receiving `SESSION_CHALLENGE`, the client requests `CONTROL(PUBLIC_KEY_REQUEST)` and receives `SESSION_TOFU(S_spk)` before computing `sharedSecretSE`. The server rejects `PUBLIC_KEY_REQUEST` if `HandshakeEstablished` is already `true` and rate-limits pre-auth control requests with `DirectiveGuard`.

### 5.4 Mid-Session Key Rotation (`SESSION_REKEY`) & Cipher Update (`CIPHER_UPDATE`)

- Requires `HandshakeEstablished == true` and `EncryptedOnWire == true`; otherwise the server disconnects immediately.
- **Rekey:** Client sends `CONTROL(SESSION_REKEY)` under the transport send lock and atomically switches to `DeriveRekeySecret(Secret)` + resets sequence counters (`SendThenSwitchAsync`). Server acquires its send lock, applies `DeriveRekeySecret(connection.Secret)`, resets its sequence counters, and sends `CONTROL(SESSION_REKEY_ACK)` encrypted under the **new** key.
- **Cipher Update:** Server validates `(CipherSuiteType)packet.Reason` is strictly `Chacha20Poly1305` or `Salsa20Poly1305`. Plain stream ciphers (`Chacha20`, `Salsa20`, `None`) are rejected with disconnect.

### 5.5 Session Resumption (`SESSION_SIGNAL`)

```mermaid
sequenceDiagram
    participant C as Client (SessionToken, Secret)
    participant S as Server (ISessionService)

    C->>S: [plain] SESSION_SIGNAL(REQUEST, SessionToken, proof)
    Note over S: proof == HMAC-Keccak256(Secret, SessionToken || floor(UnixSeconds/30))<br/>Check windows t-1, t, t+1<br/>Atomic ConsumeAsync(token, predicate)
    Note over S: Restore Secret, Algorithm, Level, UserId, Attributes<br/>Restore SendSequence & ReceiveSequence + mark 32-slot bitmap<br/>Save rotated token = ConnectionId
    S->>C: [AEAD: restored Secret] SESSION_SIGNAL(RESPONSE, newToken, NONE, ackProof)
    Note over C: ackProof == HMAC-Keccak256(Secret, "nalix.resume.response" || newToken || floor(UnixSeconds/30))<br/>Check windows t-1, t, t+1
```

The `"nalix.resume.response"` label (ASCII) separates the response proof from the request proof. Without it, a client's own request proof would also be a valid response proof for a response that echoes the same token, so an on-path attacker could reflect it back and make the client accept a resume the server never performed.

---

## 6. State Machine & Error Handling Rules

- **Single-flight handshake claim:** `HandshakeHandlers.TryAcquireHandshakeSlot` uses an `Interlocked.CompareExchange` claim token (`s_handshakeClaimToken`) so concurrent `SESSION_INIT` packets on the same connection cannot race; the second caller receives `STATE_VIOLATION`.
- **Stream-only control:** `HandshakeHandlers`, `ProofOfWorkHandlers`, `SessionHandlers`, and pre-auth `SystemControlHandlers` ignore datagram transports (`IDatagramTransport`).
- **Rejection & disconnect:** Any failed key agreement (`InvalidOperationException` or `IsZero`), invalid proof, or state violation sends `CONTROL(ERROR, reason)` (`DECRYPTION_FAILED`, `SIGNATURE_INVALID`, `STATE_VIOLATION`, `POW_INVALID`, `SESSION_EXPIRED`, `MALFORMED_PACKET`) and disconnects the connection while scrubbing all secrets in `finally`.
- **Sequence overflow protection:** `SequenceCounter.Next()` refuses to wrap past `uint.MaxValue` and throws `CipherException`, forcing a key rotation (`RekeyAsync`) rather than ever reusing a sequence number/nonce pair.

---

## 7. Formal Verification & Audit Roadmap

- **Symbolic protocol modeling:** Formalize the `Noise_NK`-derived handshake (`SESSION_INIT` / `SESSION_CHALLENGE` / `SESSION_PROOF` / `SESSION_ESTABLISHED`), `SESSION_REKEY`, and `SessionResume` state machines in **Tamarin** or **ProVerif** to machine-check secrecy, key-confirmation, and replay-resistance properties.
- **Independent cryptographic audit (Primitives + Protocol):** Because Nalix implements its own cryptographic primitives (`X25519`, `ChaCha20`, `Poly1305`, `Keccak256`, `HmacKeccak256`, `HkdfKeccak256`) in managed C# in addition to the handshake/session protocol, any third-party cryptographic audit **MUST** scope **both the low-level primitives in `Nalix.Codec.Security` and the protocol handlers/state machines**.
