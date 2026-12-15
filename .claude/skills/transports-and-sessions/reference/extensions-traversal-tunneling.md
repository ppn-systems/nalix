# Extensions: Traversal, Tunneling & Observability

Invariants for the three extension modules under `extensions/` (`observability/`, `traversal/`, `tunneling/`, each containing `src/`, `tests/`, and `Nalix.<Module>.sln`).

## Packaging Split

- **NuGet-packaged (`IsPackable=true`, tracked by `PublicAPI.Shipped.txt` / `PublicAPI.Unshipped.txt`):**
  `Nalix.Traversal`, `Nalix.Traversal.Contracts`, `Nalix.SDK.Traversal`.
- **Release zip assets (`IsPackable` unset, packaged by `.github/workflows/release-extensions.yml`):**
  `Nalix.Tunneling`, `Nalix.Tunneling.Contracts`, `Nalix.Observability`, `Nalix.Observability.Contracts`.
- Every `*.Contracts` project depends only on `Nalix.Abstractions` + `Nalix.Codec` (+ `Nalix.Analyzers.Generators` as analyzer) so clients never pull server hosting assemblies.

## `Nalix.Traversal` & `Nalix.SDK.Traversal` (NAT Hole Punching + UDP Reflector)

- **Server (`UseTraversal()`):** Maps `PeerSignalHandler` (TCP candidate exchange) and `ReflectorInitHandler`, plus registers the raw UDP `ReflectorManager` listener via `AddListener` with per-session byte-level `TokenBucket` rate limiting (`ReflectorOptions`).
- **Client (`Nalix.SDK.Traversal`):**
  - While waiting for a peer's candidate offer during signaling/punching, ignore the peer's own relayed request frames rather than misinterpreting them as candidate responses (`#712`).
  - If opening or binding a local UDP socket for a direct candidate fails (address family mismatch, restricted interface, socket error), fall back cleanly to the UDP reflector relay rather than aborting traversal (`#708`).

## `Nalix.Tunneling` (Authenticated Reverse TCP Raw-Socket Piping)

- **Three-phase protocol (`UseTunneling()`):**
  1. **Registration:** Provider registers `ChannelId` via `TunnelProvide` → `ProviderRegistry` → `TunnelProvideAck`.
  2. **Negotiation:** Consumer sends `TunnelConnect(ChannelId)`; server generates a 256-bit one-time `Bytes32` token in `TunnelRegistry` and sends `TunnelRequest(token)` to the provider.
  3. **Challenge-Proof Data Link (token never crosses the data connection):** Provider opens a fresh TCP connection sending `TunnelReady(id = Keccak256(token))`; server replies with single-connection `TunnelChallenge(nonce)`; provider proves possession with `TunnelProof(HMAC-Keccak256(token, nonce))` verified by `DataConnectionHandler`.
  4. **Raw Socket Unwrap & Pipe (`TunnelSession` / `TunnelPipe`):** Both connections are unwrapped from the Nalix framing loop, any already-buffered ("stolen") bytes from the Nalix receive buffer are drained forward first so zero payload bytes are lost, and `TunnelPipe` pumps raw OS sockets bi-directionally with optional `TunnelOptions.MaxBytesPerSecond` rate limiting.
- **Critical Failure Invariant (`#710`):** Verify that **both** consumer and data connections can actually be unwrapped/piped **before** sending `TunnelConnectAck(success = true)` — never acknowledge a tunnel as successful if the consumer connection cannot be piped.

## `Nalix.Observability`

- Hooks into framework/runtime report registries and diagnostic channels without polluting core Level 0–4 packages with external telemetry dependencies. Keep contracts in `Nalix.Observability.Contracts` AOT-clean and source-generated.
