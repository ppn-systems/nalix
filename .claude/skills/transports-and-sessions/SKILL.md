---
name: transports-and-sessions
description: >-
  Use when working on TCP, WebSocket, or NDP datagram listeners/connections, timing
  wheels, ConnectionHub, ConnectionGuard rate-limiting/bans, session resume,
  NetworkApplicationBuilder (Map*, Use*), or Traversal/Tunneling/Observability extensions.
---

# Transports, Sessions, Hosting & Network Extensions

Covers `Nalix.Network`, `Nalix.Hosting`, and transport extensions under `extensions/`.

## Non-negotiables — Stream & Datagram Transports (`Nalix.Network`)

- **Frame Length & Write Cancellation on Stream Connections (`SocketConnection`, `WebSocketConnection`):**
  - Do **not** count the VarInt frame-length prefix against `MaxPayloadSize` on send — compare payload length only (`#714`).
  - Report a blocked TCP write's timeout or caller cancellation accurately as timeout / `OperationCanceledException`, never masked as a generic socket failure (`#709`).
  - Accept fragmented frames only when `connection.Level >= NetworkCallbackOptions.MinFragmentPermissionLevel` (default `ESTABLISHED`); drop lower-privilege fragments before allocating a `FragmentAssembler`. Handshake frames are never fragmented.
- **NDP Datagram (`Internal/Datagram/` & `DatagramListener`):**
  - **Two distinct timing wheels:** TCP idle disconnects use `TimingWheel` (1 s tick); NDP ACK/PTO/pacing deadlines use `DatagramTimingWheel` (1 ms tick, one per listener, sleeps via `TaskCompletionSource` while idle, disposed with the listener). When `DatagramTimingWheel.Deactivate` drains entries, release every connection's wheel registration cleanly so restart/dispose cannot leak or double-fire (`#717`).
  - **Send outside the engine lock:** Poll outbound datagrams in batches under the engine lock and call socket send **after** releasing the lock (single drainer at a time); never call `DatagramListener.SendTo` while holding the engine lock (except the final teardown `CLOSE` frame).
  - **Silent anti-replay & auth drops:** Every datagram is AEAD-sealed and checked against a 2048-packet window; forged, unauthenticated, or replayed packets are dropped **without logging** — inspect `DatagramListener.Metrics` and `DatagramConnection.EngineReport`.
  - **Guard slot timing & independent lifecycle:** A datagram session acquires its `IConnectionGuard` per-IP slot on first authenticated datagram (not at ticket issue) and lives independently of the TCP/WebSocket stream that issued its ticket (kicking a user requires disconnecting matching `StreamConnectionId` datagram connections too).
- **`ConnectionHub` & Endpoint Migration:**
  - `ConnectionHub` is sharded and is the sole source of truth for live connections — always broadcast via `BroadcastAsync` / `MulticastAsync` (serializes once, encrypts per connection).
  - Whoever keeps something for a connection until it closes attaches it (and its `ConnectionClosed` handler) first and reads `IConnection.IsClosing` afterwards. `IsDisposed` turns true only after every close handler has run. The close begins before `ConnectionUnregistered` is raised, also in `UnregisterConnection` and when the hub is disposed.
  - Always untrack a connection under the endpoint address it was **originally indexed by**, even after the peer's endpoint migrated (`#716`).
- **`ConnectionGuard` & Proxy Headers:**
  - `ConnectionLimitEntry` protects `ConnectionLimitInfo` and a non-concurrent `Queue<long>` with a `SpinLock` — every read/write must run inside `try`/`finally` holding that `SpinLock`.
  - Trust `X-Forwarded-For` **only** when the peer socket IP is in the configured trusted proxy list; otherwise any client can spoof its IP and bypass progressive `BanCount` tiers.
- **Session Snapshots & Atomic Resume:**
  - Persist session snapshots immediately at `CLIENT_FINISH` (`SESSION_PROOF` completion), never on disconnect.
  - `SessionHandlers.ConsumeAsync` is **atomic retrieve-and-remove** (TOCTOU defense): a resume token is single-use and consumed even if subsequent validation fails (HMAC-Keccak256 proof over 30 s window `t-1..t+1`).

## Non-negotiables — Host Builder (`Nalix.Hosting`)

- **Transport Bindings:** Use `MapTcp<TProtocol>()`, `MapWebSocket<TProtocol>()`, and `MapDatagram<TProtocol>()` (`.OnPort(...)`, `.Bind()`), or `AddListener(factory)` for raw extension sockets. `ListenTcp` and `ListenWebSocket` are `[Obsolete]` — never use them. Only one `MapDatagram` binding is permitted per host (auto-maps `DatagramTicketHandlers`).
- **Opt-In System Handlers (`NetworkApplicationBuilder.Extensions.cs`):** System controllers are **not** auto-mapped unless opted into:
  - `UseSecureConnections(certPath?)` maps `HandshakeHandlers`, `ProofOfWorkHandlers`, **and** `UseSystemControl()` (needed for initial TOFU public-key request).
  - `UseSessions()` maps `SessionHandlers` + session store/observer; `UseSystemControl()` maps `SystemControlHandlers`; `UseTimeSync()` maps `SystemTimeSyncHandlers`.
  - Keep `ConnectionGuard` creation deferred to `Build()` so `Configure<TOptions>()` works in any call order relative to `Use*()`.
- **Lifecycle & Resources:** `ActivateAsync()` / `DeactivateAsync()` share a non-reentrant `SemaphoreSlim` (double `ActivateAsync` deadlocks). Never hand-edit `Resource.Designer.cs` (edit `Resource.resx`).

## Detail Reference — Load When Touching `extensions/`

| Trigger | Reference file |
| :--- | :--- |
| Working on `Nalix.Traversal`, `Nalix.SDK.Traversal`, `Nalix.Tunneling`, or `Nalix.Observability` | `reference/extensions-traversal-tunneling.md` |
