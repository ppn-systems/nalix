---
name: nalix-network
description: >-
  Enforce TCP, WebSocket, and NDP datagram transport invariants, ConnectionHub sharding,
  ConnectionGuard progressive bans and SpinLock safety, and atomic session resume rules
  in Nalix.Network. Use when modifying sockets, listeners, connection limits, or datagrams.
---

# Nalix.Network

## Scope

- **Project:** `src/Nalix.Network` (Dependency Level 3 — depends on `Nalix.Abstractions` and `Nalix.Framework`).
- **Inspect first:** `Listeners/` (TCP, WebSocket, Datagram), `Connections/`, `Hub/` (`ConnectionHub`), `Security/` / `Internal/Security/` (`ConnectionGuard`, `SlidingWindow`), and `Internal/Datagram/` (`DatagramTimingWheel`, `DatagramSocketConnection`).

## Rules & Invariants

- **Session Persistence & Atomic Resume:**
  - Server session snapshots are created immediately upon handshake completion (`CLIENT_FINISH`), never deferred to disconnect.
  - Session resumption (`ConsumeAsync`) is an **atomic retrieve-and-remove** operation to eliminate TOCTOU replay races; a token is consumed once even if validation later rejects the resume attempt.
  - Proof-of-possession checks use HMAC-Keccak256 over a bounded 30-second tolerance window (`t-1`, `t`, `t+1`).
- **`ConnectionHub` Sharding:**
  - `ConnectionHub` is the single source of truth for active connections; shard count is fixed at construction.
  - Always broadcast through `ConnectionHub` APIs rather than bypassing shard locks or maintaining parallel connection lists.
  - Untrack connections under the endpoint key they were indexed by, even after connection address migration.
- **`ConnectionGuard` & Proxy Trust:**
  - `ConnectionLimitEntry` protects `ConnectionLimitInfo` and its sliding-window `Queue<long>` with a `SpinLock` — never read or mutate entry fields or queue state outside that lock.
  - Ban tiers escalate progressively via `BanCount` and decay only after idle elapsed time (`LastBanTimeTicks`); repeated DDoS warnings per IP are coalesced via `SuppressedDDoSCount`.
  - Never trust `X-Forwarded-For` or proxy headers unless the peer socket IP matches an explicitly configured trusted proxy list.
- **Fragmentation Gate:**
  - Stream connections accept fragmented frames only when `connection.Level >= MinFragmentPermissionLevel` (default `ESTABLISHED`); lower-privilege fragments are dropped before allocating a `FragmentAssembler`. Handshake frames are never fragmented.
- **Datagram (NDP over UDP) Architecture:**
  - Every datagram is AEAD-sealed and checked against a 2048-packet anti-replay sliding window; unauthenticated, forged, or replayed packets are **silently dropped** (observe via `DatagramListener.Metrics` and `EngineReport`).
  - Datagram ACK/PTO/pacing timers run on `DatagramTimingWheel` (1 ms resolution, one per listener, disposed on listener teardown) — distinct from the 1-second TCP idle `TimingWheel`.
  - Datagram socket sends execute **outside** the engine lock in batches; never invoke `DatagramListener.SendTo` while holding the engine lock.
  - Datagram sessions acquire an `IConnectionGuard` per-IP slot on first authenticated datagram (not at ticket issuance) and release it on close.

## Procedures

### Modifying Transport Listeners or Connection Lifecycles

1. Audit both normal disconnect and error/deactivation teardown paths to ensure timing-wheel registrations, `ConnectionHub` entries, `IConnectionGuard` slots, and pooled leases are released exactly once.
2. Keep socket receive/send loops zero-allocation (`Span<T>`, `SocketAsyncEventArgs` / pooled `BufferLease`, batched draining outside locks).
3. Verify analyzer rules manually when touching `BufferLease` flows: `src/Directory.Build.props` skips `Nalix.Analyzers` on `Nalix.Network` because `Nalix.Network` does not reference `Nalix.Codec`.

### Changing Rate-Limit, Proxy, or Session Security Logic

1. Preserve `SpinLock` discipline with `try`/`finally` around every `ConnectionLimitEntry` access.
2. Cover adversarial inputs (spoofed headers, replayed packet numbers, migrated endpoints, concurrent token resume, half-open fragments) in `tests/Nalix.Network.Tests`.

## Gotchas

- **Disconnecting a TCP/WebSocket stream does not auto-close its NDP datagram session:** Once a datagram ticket is redeemed, the `DatagramConnection` has an independent lifecycle; kicking a user requires closing matching `StreamConnectionId` datagram connections too.
- **`Nalix.Analyzers` does not run during `Nalix.Network` compilation:** Because `Nalix.Network` is independent of `Nalix.Codec`, lease-ownership bugs in `Nalix.Network` will not trigger `NALIX039`/`NALIX108` at build time — review `BufferLease` lifetimes with extra care.
- **Sending inside the datagram engine lock stalls the receive loop:** Slow or blocked socket sends under the engine lock starve inbound packet processing and timer progression across the session.
