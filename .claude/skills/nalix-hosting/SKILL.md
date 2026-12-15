---
name: nalix-hosting
description: >-
  Enforce NetworkApplicationBuilder fluent configuration, MapTcp/MapWebSocket/MapDatagram
  bindings, opt-in system features, middleware registration order, and lifecycle gating
  in Nalix.Hosting. Use when bootstrapping servers or modifying host builder APIs.
---

# Nalix.Hosting

## Scope

- **Project:** `src/Nalix.Hosting` (Dependency Level 4 — top of the core stack; depends on `Abstractions`, `Framework`, `Codec`, `Runtime`, and `Network`).
- **Inspect first:** `INetworkApplicationBuilder.cs`, `NetworkApplicationBuilder.cs`, `NetworkApplicationBuilder.Extensions.cs`, `NetworkApplication.cs`, and `Protocols/` (`DefaultProtocol`).

## Rules & Invariants

- **Current Transport Binding APIs:**
  - Use `MapTcp<TProtocol>()`, `MapWebSocket<TProtocol>()`, and `MapDatagram<TProtocol>()` followed by fluent binding calls (`.OnPort(...)`, `.Bind()`).
  - `ListenTcp<TProtocol>()` and `ListenWebSocket<TProtocol>()` are `[Obsolete]` backward-compatibility shims — never use them in new code, samples, or tests.
  - Only one `MapDatagram<TProtocol>()` binding is supported per `NetworkApplication` (automatically maps datagram ticket handlers).
- **Opt-In System Handlers (`Use*` Extensions):**
  - System protocol controllers are **opt-in**, not unconditionally registered:
    - `UseSecureConnections(certificatePath?)` enables `HandshakeHandlers`, `ProofOfWorkHandlers`, and automatically includes `UseSystemControl()` (required for initial TOFU public-key exchange).
    - `UseSessions()` enables `SessionHandlers` and session persistence services.
    - `UseSystemControl()` enables `SystemControlHandlers` (disconnect, cipher rotation, control frames).
    - `UseTimeSync()` enables `SystemTimeSyncHandlers`.
  - Defer `ConnectionGuard` instantiation until `Build()` so `Configure<TOptions>()` calls placed either before or after `Use*()` are always honored.
- **Middleware & Dispatch Ordering:**
  - Middleware registered through `ConfigureDispatchOptions` executes in **registration order** within its `MiddlewareStage`; always wire authentication, permission, and rate-limit middleware ahead of application logic.
  - Custom dispatchers (such as `InlinePacketDispatcher`) are wired via `ConfigureDispatch(...)`.
- **Host Lifecycle Gate:**
  - `ActivateAsync()` and `DeactivateAsync()` are serialized by a non-reentrant `SemaphoreSlim` gate; calling `ActivateAsync()` twice without an intervening `DeactivateAsync()` blocks indefinitely.
  - `RunAsync()` coordinates `ActivateAsync()`, cancellation wait, and `DeactivateAsync()`.
- **Generated Resources:**
  - `Resource.Designer.cs` is generated from `Resource.resx` on build — never hand-edit `Resource.Designer.cs`.

## Procedures

### Bootstrapping or Modifying a Hosted Server

1. Configure options (`Configure<TOptions>`), logger/services (`UseLogger`, `RegisterScoped`), and required opt-in features (`UseSecureConnections`, `UseSessions`, `UseTimeSync`, `UseSystemControl`).
2. Map application handler controllers (`MapHandlers<THandler>()` or `MapHandlers(typeof(...))`) and middleware (`ConfigureDispatchOptions`).
3. Bind transports (`MapTcp`, `MapWebSocket`, `MapDatagram`, or `AddListener` for custom extension sockets) and call `Build()`.
4. Manage the host with `await using` and run via `RunAsync(cancellationToken)` (or paired `ActivateAsync` / `DeactivateAsync`).

### Extending `INetworkApplicationBuilder`

1. Keep macro feature toggles as extension methods in `NetworkApplicationBuilder.Extensions.cs` when they compose existing builder primitives; only widen `INetworkApplicationBuilder` for core host capabilities (and update `PublicAPI.Unshipped.txt`).
2. Ensure registration order between `Configure<TOptions>()` and `Use*()` remains order-independent until `Build()`.

## Gotchas

- **Enabling `HandshakeAsync` on clients without `UseSecureConnections()` on the server causes client timeouts:** Without `UseSecureConnections()`, neither `SystemControlHandlers` (TOFU key request) nor `HandshakeHandlers` are mapped.
- **`DeactivateAsync()` halts dispatch without draining arbitrary custom queues:** Ensure custom background workers and extension listeners registered via `AddListener` honor shutdown tokens cleanly.
- **Editing `Resource.Designer.cs` directly:** Manual edits are silently overwritten on the next MSBuild pass; always edit `Resource.resx`.
