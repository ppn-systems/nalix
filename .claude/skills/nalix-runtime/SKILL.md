---
name: nalix-runtime
description: >-
  Enforce packet handler contracts, handshake protocol ordering, middleware stage execution,
  token-bucket throttling, and PacketContext pooling lifecycle in Nalix.Runtime. Use when
  implementing handlers, middleware, rate limiting, session handlers, or packet dispatch.
---

# Nalix.Runtime

## Scope

- **Project:** `src/Nalix.Runtime` (Dependency Level 3 — depends on `Nalix.Abstractions`, `Nalix.Framework`, and `Nalix.Codec`).
- **Inspect first:** `Dispatching/`, `Routing/`, `Handlers/` (`HandshakeHandlers`, `ProofOfWorkHandlers`, `SessionHandlers`, `SystemControlHandlers`, `SystemTimeSyncHandlers`), `Middleware/`, and `Throttling/`.

## Rules & Invariants

- **Packet Handler Shape:**
  - Decorate handler controllers (`sealed` or `static`) with `[PacketHandler("...")]` so `PacketHandlerGenerator` emits AOT-safe dispatch bindings.
  - Decorate each handler method with `[PacketOpcode(...)]`, `[PacketPermission(...)]`, and `[PacketEncryption(...)]` (`NALIX111–NALIX114` validate policy attributes and middleware presence).
  - System/reserved opcodes additionally require `[ReservedOpcodePermitted]`.
  - Any handler requiring an authenticated session must reject connections where `context.Connection.Secret.IsZero` is `true`.
- **Handshake Ordering & Two-Stage Security:**
  - Protocol progression is strictly `SESSION_INIT` → `SESSION_PROOF` (`CLIENT_FINISH`) → application opcodes. Invoking handshake opcodes after establishment triggers immediate disconnect.
  - Session state is persisted via `SaveSessionAsync()` only after `SESSION_PROOF` succeeds — never at `SESSION_INIT`.
  - Zero intermediate cryptographic material (`ZeroMemory`) immediately after key derivation.
- **Middleware Pipeline Execution Order:**
  - Execution flows through three immutable snapshot lists: **Inbound → Handler → OutboundAlways → Outbound**.
  - `OutboundAlways` (`AlwaysExecute = true`) executes even when the handler throws (use for metrics, auditing, and lease/resource cleanup); standard `Outbound` is skipped on unhandled handler exceptions.
  - Execution reads an immutable volatile `PipelineSnapshot` lock-free; registration mutates under lock before traffic runs.
- **Token-Bucket Throttling:**
  - Uses integer micro-token scaling (`long`, no floating-point math on hot paths) with remainder accumulation across refills.
  - Escalates from soft throttle (`RetryAfterMs`) to hard lockout once `MaxSoftViolations` is exceeded, and immediately locks out new endpoints when tracked endpoint count exceeds `MaxTrackedEndpoints` (memory exhaustion defense).
  - Background cleanup rotates its starting shard index each cycle to prevent shard starvation.
- **`PacketContext` Pooling Lifecycle:**
  - Contexts transition `Pooled → InUse → Returned` within a single dispatch invocation. Never store or capture an `IPacketContext<T>` reference beyond the handler's completion.

## Procedures

### Adding or Updating a Packet Handler

1. Inspect an existing controller in `src/Nalix.Runtime/Handlers/` for attribute conventions, permission checks, and pooled response sending (`PacketFactory<T>.Acquire()` / `PacketScope<T>`).
2. Apply explicit opcode, permission, encryption, and optional rate-limit/timeout attributes; verify corresponding middleware is wired when policy attributes are used (`NALIX114`).
3. Ensure neither `IPacketContext<T>` nor borrowed buffers escape the async handler scope.
4. Register the controller through `MapHandlers` on the application builder (or opt-in `Use*` extension if it is a runtime feature).

### Adding a Packet Middleware

1. Implement `IPacketMiddleware` with an explicit `[MiddlewareOrder(n)]` (lower values execute earlier; security and quota checks must precede business logic).
2. Choose `MiddlewareStage` (`Inbound`, `Outbound`, or `Both`) and set `AlwaysExecute` deliberately if post-exception execution is required.
3. Keep the hot execution path allocation-free (no per-packet closures or LINQ).

## Gotchas

- **Storing `PacketContext` causes cross-request races:** The dispatcher disposes and returns the context to the pool as soon as the handler's `Task`/`ValueTask` completes.
- **Policy attributes without middleware are inert:** Adding `[PacketRateLimit]` or `[PacketTimeout]` without enabling the corresponding middleware in dispatch options has no runtime effect (flagged by `NALIX114`).
- **Standard `Outbound` middleware is bypassed on exceptions:** Cleanup or audit logic placed in normal `Outbound` instead of `OutboundAlways` will not run when a handler faults.
