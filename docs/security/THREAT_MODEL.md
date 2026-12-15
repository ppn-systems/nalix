# Nalix Threat Model

**Scope:** Nalix Core Protocol, Cryptography, Runtime, Transport, SDK (`Nalix.Abstractions`, `Nalix.Codec`, `Nalix.Environment`, `Nalix.Framework`, `Nalix.Runtime`, `Nalix.Network`, `Nalix.Hosting`, `Nalix.SDK`), and GitHub Actions CI/CD Supply Chain.  
**Related Specification:** [Handshake & Wire Security Protocol](HANDSHAKE_PROTOCOL.md) | [Security Policy](../../SECURITY.md)

---

## 1. System Overview & Trust Boundaries

Nalix terminates untrusted network connections (TCP, WebSocket, and NDP v1 UDP datagrams), negotiates an authenticated X25519 session key, enforces per-packet AEAD encryption and sequence replay protection, dispatches packets through a middleware/permission pipeline, and distributes binaries via NuGet.org and GitHub Releases.

Trust boundaries:
1. **TB-1 (Network Edge):** Untrusted remote peers ↔ `TcpListenerBase` / `WebSocketListenerBase` / `UdpListenerBase` / `ConnectionGuard`.
2. **TB-2 (Pre-Auth Control Plane):** Unauthenticated connections ↔ `HandshakeHandlers`, `ProofOfWorkHandlers`, `SessionHandlers`, `SystemControlHandlers`.
3. **TB-3 (Authenticated Session & Dispatch):** Validated `SESSION_ESTABLISHED` connections ↔ `[PacketHandler]` dispatch, `PermissionLevel`, rate limiters, and application handlers.
4. **TB-4 (Datagram Channel):** Stream-authenticated session ↔ NDP v1 `DatagramTicket` key derivation (`DatagramKeySchedule`) and UDP packet processing.
5. **TB-5 (Build & Release Supply Chain):** Source repository / GitHub Actions ↔ NuGet.org / GitHub Packages / GitHub Releases.

---

## 2. Security Assets

| Asset ID | Asset | Security Properties | Impact if Compromised |
| :--- | :--- | :--- | :--- |
| **A1** | Server static X25519 private key (`certificate.private`) | Confidentiality, Integrity | Server impersonation (MitM) against clients that pin `ServerPublicKey` |
| **A2** | Ephemeral X25519 private keys, `master_secret`, `session_key` | Confidentiality | Passive decryption or tampering of a session |
| **A3** | Session store snapshots & resume tokens (`ISessionService`) | Confidentiality, Integrity, Single-use | Session hijacking or token-burning DoS |
| **A4** | PoW server HMAC key (`ProofOfWork.s_hmacKey`) | Confidentiality | Forged PoW challenges bypassing under-attack admission control |
| **A5** | Application frame payloads & sequence state | Confidentiality, Integrity, Anti-replay | Data injection, modification, or replay |
| **A6** | Server CPU, sockets, and pooled memory (`BufferLease` / `ObjectPoolManager`) | Availability | Denial of service via connection, memory, or CPU exhaustion |
| **A7** | Shipped NuGet packages & release archives | Integrity, Authenticity, Provenance | Supply-chain compromise of downstream consumers |

---

## 3. Adversary Model

1. **Dolev-Yao Network Adversary:** Can eavesdrop, drop, delay, reorder, replay, inject, or tamper with packets on the wire, and attempt active MitM or cipher downgrade attacks.
2. **Unauthenticated DoS Adversary:** Can open many concurrent connections, send malformed/oversized frames, stall handshakes, or flood pre-auth control packets (`POW_REQUEST`, `PUBLIC_KEY_REQUEST`).
3. **Authenticated Malicious Client:** Holds a valid encrypted session (`ESTABLISHED` / `USER`) and attempts privilege escalation, handler flooding, or session resume replay.
4. **Supply-Chain Adversary:** Attempts to tamper with GitHub Actions tags, exfiltrate OIDC/publish tokens, or substitute/modify built NuGet artifacts.

---

## 4. STRIDE Threat Matrix & Mitigations

| Category | Threat | Mitigation in Nalix | Evidence / Source |
| :--- | :--- | :--- | :--- |
| **Spoofing** | Active MitM impersonating the server during X25519 handshake | Static-ephemeral DH (`s_S × e_C`) mixed into `master_secret`; client rejects empty `ServerPublicKey` unless `AllowTofu` is explicitly set; constant-time verification of `server_proof` and `server_finish` | [`HandshakeX25519.cs`](../../src/Nalix.Codec/Security/HandshakeX25519.cs), [`HandshakeExtensions.cs`](../../src/Nalix.SDK/Transport/Extensions/HandshakeExtensions.cs) |
| **Spoofing** | Replaying a valid `SessionResume` request or burning a victim's resume token with forged guesses | `SessionHandlers` validates `HMAC-Keccak256(Secret, SessionToken \|\| time_window)` over `[t-1, t, t+1]` **inside** `ISessionService.ConsumeAsync(token, predicate)` so failed proofs never consume the token | [`SessionHandlers.cs`](../../src/Nalix.Runtime/Handlers/SessionHandlers.cs) |
| **Tampering** | Modifying ciphertext, header metadata (`VERSION`, `TYPE`, `SEQ`), or nonce in transit | AEAD (`ChaCha20-Poly1305` / `Salsa20-Poly1305`) authenticates `header \|\| nonce \|\| userAAD` under the 16-byte Poly1305 tag | [`AeadEngine.cs`](../../src/Nalix.Codec/Security/Engine/AeadEngine.cs), [`EnvelopeFormat.cs`](../../src/Nalix.Codec/Security/Internal/EnvelopeFormat.cs) |
| **Tampering** | Algorithm downgrade attack (forcing `None`, `Chacha20`, or `Salsa20` unauthenticated cipher) | `EnvelopeCipher.Decrypt` enforces `expectedAlgorithm`; `SystemControlHandlers.HandleCipherUpdate` disconnects on any suite other than `Chacha20Poly1305` or `Salsa20Poly1305` | [`EnvelopeCipher.cs`](../../src/Nalix.Codec/Security/EnvelopeCipher.cs), [`SystemControlHandlers.cs`](../../src/Nalix.Runtime/Handlers/SystemControlHandlers.cs) |
| **Tampering** | Replay of encrypted frames (including across `SESSION_REKEY` or `SessionResume`) | Monotonic `SequenceCounter` with 32-slot sliding bitmap; `RestoreReceiveSequence` re-marks the 32 slots below `lastAccepted` on resume; `Next()` throws `CipherException` at `uint.MaxValue` instead of wrapping | [`SequenceCounter.cs`](../../src/Nalix.Environment/Sequencing/SequenceCounter.cs), [`SessionHandlers.cs`](../../src/Nalix.Runtime/Handlers/SessionHandlers.cs) |
| **Information Disclosure** | Timing side-channels on MAC/proof comparison or secret retention on stack/GC heap | Constant-time `Bytes32.Equals` (SIMD/XOR-OR) and `FixedTimeEquals`; explicit `Bytes32.Wipe`, `X25519KeyPair.Wipe`, `MemorySecurity.ZeroMemory` (`NoInlining \| NoOptimization`), and `HandshakeContext.ResetForPool` | [`Bytes32.cs`](../../src/Nalix.Abstractions/Primitives/Bytes32.cs), [`HandshakeHandlers.cs`](../../src/Nalix.Runtime/Handlers/HandshakeHandlers.cs) |
| **Denial of Service** | Connection/handshake flood, pre-auth control spam, PoW replay, or stalled connections | `ConnectionGuard` IP/connection limiting, adaptive PoW bound to `ConnectionId` + `[-5s, +30s]` timestamp window + HMAC (`ProofOfWork`), `DirectiveGuard` cooldowns, and adaptive handshake idle timeouts | [`ProofOfWork.cs`](../../src/Nalix.Codec/Security/ProofOfWork.cs), [`ProofOfWorkHandlers.cs`](../../src/Nalix.Runtime/Handlers/ProofOfWorkHandlers.cs), [`SystemControlHandlers.cs`](../../src/Nalix.Runtime/Handlers/SystemControlHandlers.cs) |
| **Denial of Service** | Concurrent handshake race (`SESSION_INIT` spam on one socket) | Atomic `Interlocked.CompareExchange` claim token (`TryAcquireHandshakeSlot`) rejects overlapping handshakes with `STATE_VIOLATION` | [`HandshakeHandlers.cs`](../../src/Nalix.Runtime/Handlers/HandshakeHandlers.cs) |
| **Elevation of Privilege** | Invoking privileged opcodes before handshake or without `[PacketPermission]` | `[PacketEncryption]`, `[PacketPermission]`, and `HandshakeEstablished` checks; `CIPHER_UPDATE` / `SESSION_REKEY` require `HandshakeEstablished && EncryptedOnWire` | [`HandshakeHandlers.cs`](../../src/Nalix.Runtime/Handlers/HandshakeHandlers.cs), [`SystemControlHandlers.cs`](../../src/Nalix.Runtime/Handlers/SystemControlHandlers.cs) |

---

## 5. Known Limitations, Non-Goals & Residual Risks

Operators and integrators MUST account for the following design boundaries:

1. **TOFU (`AllowTofu = true`) is vulnerable to active MitM on first connect:**  
   TOFU is intended only for development or environments where a client pins the key after out-of-band verification. Production deployments **MUST** configure `TransportOptions.ServerPublicKey` out-of-band and leave `AllowTofu = false`.
2. **No transport-layer client authentication:**  
   The X25519 handshake authenticates the **server to the client** only. Client authentication and identity elevation (`PermissionLevel`) are the responsibility of application-layer handlers after `SESSION_ESTABLISHED`.
3. **Shared bidirectional stream session key:**  
   Stream sessions (TCP / WebSocket) use a single derived `session_key` for both directions, relying on random per-frame AEAD nonces and separate `SendSequence` / `ReceiveSequence` counters (whereas NDP v1 datagrams derive separate `c2s` and `s2c` keys with deterministic `iv XOR packet_number`). Long-lived stream sessions approaching `2^32 - 1` packets MUST call `RekeyAsync()`.
4. **Classical ECDH (no post-quantum KEX):**  
   X25519 does not protect against a future cryptanalytically relevant quantum computer ("harvest now, decrypt later").
5. **Process-local defaults for PoW and session storage:**  
   `ProofOfWork.s_hmacKey` and `InMemorySessionStore` are local to a single process. Multi-instance deployments require sticky load balancing or a shared `ISessionStore` implementation.
6. **Legacy unauthenticated `CipherSuiteType` members (`Chacha20`, `Salsa20`):**  
   Present only as low-level codec primitives (`SymmetricEngine`); they are rejected by `AeadEngine` and `CIPHER_UPDATE`. Never enable unauthenticated encryption on untrusted networks.
7. **Custom managed cryptographic primitives & Keccak-256 (`0x01`) padding:**  
   To support Blazor WebAssembly, Native AOT, and zero-allocation hot paths, `Nalix.Codec.Security` implements `X25519`, `ChaCha20`, `Poly1305`, `Keccak256` (original `0x01` domain byte, not FIPS 202 `SHA3-256` `0x06`), `HmacKeccak256`, and `HkdfKeccak256` in managed C# rather than wrapping native OS/libsodium bindings. While tested against Google Wycheproof vectors and `dudect`-style timing checks, RyuJIT/AOT codegen can introduce subtle timing or edge-case behavior; any independent security audit **MUST** cover both the primitives and the handshake/session protocol.

---

## 6. Supply-Chain Security Model

Nalix hardens its build and distribution pipeline (`.github/workflows/`) with the following controls:
- **Immutable Action Pinning & Code Ownership:** Every third-party and first-party GitHub Action is pinned to a full 40-character commit SHA and updated via Dependabot, with auto-merge restricted strictly to `semver-patch` updates (`dependabot-auto-merge.yml`). `.github/CODEOWNERS` requires maintainer review for `src/Nalix.Codec/Security/`, handshake/session handlers, `.github/workflows/`, and `*.props`/`*.targets`.
- **Least-Privilege Tokens, Branch & Tag Protection:** Workflows default to `permissions: read-all` or `contents: read` (`permissions: {}` where no read is needed), with write scopes (`contents: write`, `id-token: write`, `attestations: write`, `packages: write`, `security-events: write`) granted only to the specific jobs that require them, and `persist-credentials: false` on every checkout. The `master` ruleset requires `CI OK`, the `v*` tag ruleset blocks all deletions/updates with zero bypass actors, and the `production` deployment environment requires maintainer review and restricts deployments to `master` and `v*` tags (enforced both in GitHub Environment rules and in `nuget.yml` and `release-extensions.yml`).
- **Reproducible Restores & Automated Vulnerability Remediation:** Shipped projects (`src/*`, `analyzers/*`) commit `packages.lock.json` and restore with `--locked-mode` in CI and release workflows. CodeQL (`_codeql.yml`, using `queries: security-extended` without label-based bypasses), GitHub Dependency Review (`security-dependency-review.yml`), Dependabot security updates, weekly `dotnet list package --vulnerable --include-transitive`, and OpenSSF Scorecard (`scorecard.yml`) run continuously.
- **Parser Fuzzing, Wycheproof & Side-Channel Timing Tests:** Untrusted binary parsers (`FragmentHeader`, `FragmentAssembler`, `EnvelopeCipher`, `LiteSerializer`) are exercised with `FsCheck` property-based fuzz tests (`[Trait("Category", "Fuzz")]`), cryptographic primitives are tested against Google Wycheproof (`x25519_test.json`, `chacha20_poly1305_test.json`), and constant-time operations are monitored with `dudect`-style Welch's t-tests (`[Trait("Category", "Timing")]`).
- **Trusted Publishing & Provenance (`nuget.yml` & `release-extensions.yml`):**
  - NuGet.org authentication uses short-lived OIDC tokens (`NuGet/login`) bound to the protected `production` environment.
  - Strong-naming (`Nalix.snk`) provides .NET assembly identity only; cryptographic package provenance is provided by GitHub Artifact Attestations (`attest-build-provenance` SLSA + `attest-sbom` SPDX 2.2), Microsoft `sbom-tool` SPDX 2.2 manifests (validated non-empty in CI), Sigstore Cosign keyless signatures over `SHA256SUMS.txt` / `SHA256SUMS.extensions.txt`, and optional NuGet Authenticode author signing (`dotnet nuget sign`). Both `nuget.yml` and `release-extensions.yml` pass through the `production` environment gate and attach SPDX 2.2 SBOMs.
  - Because NuGet.org adds a repository counter-signature to uploaded `.nupkg` files (changing their SHA-256 digest), `nuget.yml` also attaches the exact attested `.nupkg` / `.snupkg` artifacts to the GitHub Release for `gh attestation verify` and `SHA256SUMS.txt` verification.
