---
name: nalix-sdk
description: >-
  Enforce client session lifecycle, X25519 handshake and zero-RTT resume flows,
  disposable subscription management, idempotent retries, and graceful disconnect
  in Nalix.SDK. Use when building or modifying client transport sessions or SDK extensions.
---

# Nalix.SDK

## Scope

- **Project:** `src/Nalix.SDK` (Dependency Level 3 — depends only on `Nalix.Codec` and transitive lower layers; targets `.NET 10` and `.NET 11`, including Blazor WebAssembly).
- **Inspect first:** `Transport/` (`TcpSession`, `WebSocketSession`, `DatagramSession`, `TransportSession`), `Extensions/` / `Transport/Extensions/` (handshake, resume, requests, subscriptions, disconnect, time sync), and `Options/` (`TransportOptions`, `RequestOptions`).

## Rules & Invariants

- **Extension-Centric Surface:**
  - Core session classes expose low-level connect/send primitives; higher-level workflows (`HandshakeAsync`, `ConnectWithResumeAsync`, `RequestAsync`, `On<T>`, `PingAsync`, `SyncTimeAsync`, `UpdateCipherAsync`, `DisconnectGracefullyAsync`) live as extension methods on transport sessions.
- **Connection & Encryption Lifecycle:**
  - Standard authenticated flow is: subscribe handlers (`On<T>`) → `ConnectAsync()` → `HandshakeAsync()` (or `ConnectWithResumeAsync()`, falling back to `HandshakeAsync()` when resume returns `false`) → `RequestAsync` / `SendAsync`.
  - `ConnectAsync()` only opens the transport socket; encrypted requests require `HandshakeAsync()` first.
  - Outbound request encryption follows `TransportOptions.EncryptRequestsByDefault` or per-call `RequestOptions` (`WithEncrypt()`), checked for consistency by `NALIX029`+.
- **Subscription Lifetime Discipline:**
  - `On<T>()`, `OnExact<T>()`, `OnOnce<T>()`, and `SubscribeTemp<T>()` all return an `IDisposable` handle that **must be disposed** to unsubscribe (discarding the return value triggers `NALIX116`).
  - `SubscribeTemp<T>()` notifies `onDisconnected` when the transport drops, **but does not auto-dispose itself** on disconnect — always wrap it in `using` or group handles with `CompositeSubscription` (`.Subscribe(...)`).
- **Request Timeouts, Retries & Cancellation:**
  - Propagate caller-initiated cancellation as `OperationCanceledException` rather than wrapping caller cancellation into `NetworkException`.
  - Automatic request retries are safe only on packets marked `[PacketIdempotent]` (`NALIX115` flags retries on non-idempotent requests because a client timeout does not cancel an already-dispatched server handler).
  - Pooled `PendingRequest` state uses an atomic generation+settled status word (CAS) so late timer callbacks cannot settle a re-rented request.
- **Graceful Teardown:**
  - Prefer `DisconnectGracefullyAsync()` over abrupt `DisconnectAsync()` on healthy connections so the server receives a protocol control frame before socket closure.

## Procedures

### Implementing or Updating Client Session Flows

1. Register inbound push subscriptions (`On<T>` or `OnExact<T>`) before connecting when initial server broadcasts must not be missed, and tie their `IDisposable` handles to the owning component's `Dispose`.
2. Perform `ConnectWithResumeAsync` or `ConnectAsync` + `HandshakeAsync` before issuing authenticated requests.
3. Distinguish caller `CancellationToken` cancellation from transport/timeout failures across all send, request, and resume paths.

### Adding a New SDK Extension or RPC Feature

1. Target the shared session abstraction where possible so TCP, WebSocket (including Blazor WASM), and Datagram clients behave consistently.
2. Check interaction with `RpcClientGenerator` (`[RpcService]`) and `NalixUsageAnalyzer.SdkUsage.cs` (`NALIX115–NALIX116`).
3. Add deterministic loopback and hostile-server tests in `tests/Nalix.SDK.Tests` (which also run on the Windows CI shard).

## Gotchas

- **Leaked `On<T>()` subscriptions accumulate callbacks across reconnects:** Re-subscribing on reconnect without disposing prior handles fires duplicate callbacks for every inbound packet.
- **`On<T>()` vs `OnExact<T>()`:** `On<T>()` matches derived packet types; use `OnExact<T>()` when distinct packets share an inheritance hierarchy.
- **Client `RequestAsync` timeout does not abort server execution:** The server still processes an in-flight packet and its late reply is ignored by the client.
