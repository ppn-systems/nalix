---
name: dispatch-and-sdk
description: >-
  Use when writing or debugging packet handlers, middleware pipelines, token-bucket
  throttling, DI injection in Nalix.Runtime, or client transport sessions, subscriptions,
  requests, streaming, resume, and cancellation in Nalix.SDK.
---

# Runtime Dispatch & Client SDK

Covers server-side `Nalix.Runtime` (`Dispatching/`, `Handlers/`, `Middleware/`, `Throttling/`) and client-side `Nalix.SDK` (`Transport/`, `Transport/Extensions/`).

## Non-negotiables — Server Handlers & Dispatch (`Nalix.Runtime`)

- **Handler Registration & Attributes:**
  - Every controller class requires `[PacketHandler("Domain.Area")]` (`PacketHandlerGenerator` emits the dispatch table; omitting it throws `InternalErrorException` at registration).
  - Every handler method requires a unique `[PacketOpcode(...)]`, explicit `[PacketPermission(...)]` (`NALIX111`), and `[PacketEncryption(bool)]`. System opcodes additionally require `[ReservedOpcodePermitted]`.
  - `[Inject]` fields resolve from `InstanceManager.Instance` **only** when the controller is activated/registered by the dispatcher (static controllers use `private static` `[Inject]` fields) — never `new` an injected controller manually.
  - Pre-authentication check: `context.Connection.Secret.IsZero` (`true` = handshake/resume not completed).
- **`ReplyAsync` vs `SendAsync` (`src/Nalix.Runtime/Dispatching/PacketSender.cs`):**
  - **Always use `context.Sender.ReplyAsync(...)` for request responses and every frame of a stream.** `ReplyAsync` stamps the inbound request's `SequenceId` onto the outbound header, which `RequestAsync` and `StreamAsync` correlate on.
  - `SendAsync` leaves `SequenceId` untouched and is strictly for unsolicited server pushes (`BroadcastAsync` / `MulticastAsync` on `IConnectionHub` for fan-out).
  - Rent response packets from the pool (`PacketFactory<T>.Acquire()` → `PacketScope<T>`) and dispose on send completion (`DisposeOnCompletionAsync` or `using` around an awaited send, releasing in `catch` on early throw).
- **`IPacketContext<T>` Pool Lifetime:**
  - `PacketContext` transitions `Pooled → InUse → Returned` immediately upon handler return. Never store `context` in a field, closure, or background task (`IConnection` is not pooled; extract needed values before returning).
- **Middleware Pipeline (`MiddlewarePipeline.cs` & `Middleware/Standard/`):**
  - Execution order across the immutable volatile `PipelineSnapshot` is lock-free: **Inbound → Handler → OutboundAlways → Outbound**.
  - `OutboundAlways` (`AlwaysExecute = true`) runs even when the handler throws (use for audit, metrics, cleanup); normal `Outbound` is skipped on handler exception.
  - Three built-in middlewares live in `Middleware/Standard/`: `PermissionMiddleware` (**fail-closed**: denies any handler missing `[PacketPermission]` when enabled), `RateLimitMiddleware`, and `TimeoutMiddleware`. Policy attributes (`[PacketRateLimit]`, `[PacketTimeout]`, `[PacketPermission]`) have zero effect unless their middleware is wired in `ConfigureDispatchOptions` (`NALIX114`).
- **Dispatcher Choice & Throttling:**
  - Default channel dispatcher decouples socket receive from handler work; `InlinePacketDispatcher` (`ConfigureDispatch`) executes directly on the thread pool and suits short, non-blocking handlers only.
  - `TokenBucketLimiter` uses `long` micro-tokens (zero floating-point on hot paths), remainder accumulation, soft-throttle (`RetryAfterMs`) → hard-lockout (`MaxSoftViolations`) escalation, immediate lockout past `MaxTrackedEndpoints`, and rotating-shard cleanup.
  - **NAT / shared-IP:** `RateLimitMiddleware` keys buckets by endpoint (IP) by default. `TokenBucketOptions.Partition = RateLimitPartition.Connection` keys `[PacketRateLimit]` policies and the global fallback per connection (`Internal/RateLimiting/PartitionedRateLimit.cs`); `EndpointAggregateMultiplier > 0` adds a soft-only per-endpoint aggregate bucket (never a lockout). Per-connection entries are released on `ConnectionClosed` and are covered by the stale sweep and `MaxTrackedEndpoints`. Details: `docs/throttling.md`.

## Non-negotiables — Client Sessions (`Nalix.SDK`)

- **Lifecycle Order:** Register push subscriptions (`On<T>()`) → `ConnectAsync()` → `HandshakeAsync()` (or `ConnectWithResumeAsync()`, falling back to `HandshakeAsync()` when `false`) → `RequestAsync` / `StreamAsync` / `SendAsync` → `DisconnectGracefullyAsync()` (`DisconnectAsync()` drops socket without sending a control frame).
- **Subscription Disposal (`TransportSessionSubscriptions.cs`):**
  - `On<T>()`, `OnExact<T>()` (no subtype match), `OnOnce<T>()`, and `SubscribeTemp<T>()` return `IDisposable` handles that **must** be disposed (`NALIX116` flags discarded handles). `SubscribeTemp<T>()` invokes `onDisconnected` on drop **but does not auto-dispose itself**. Group multiple handles with `.Subscribe(...)` (`CompositeSubscription`).
- **Caller Cancellation vs Network Errors (`#711`, `#713`):**
  - When the caller's `CancellationToken` triggers during a send, request, or session resume, propagate `OperationCanceledException` directly — **never** wrap caller cancellation inside `NetworkException`.
- **Handlers may throw:** an `OnError` or `OnDisconnected` handler that throws never leaves a connection half closed. Raise them with `TransportSession.ReportError` / `RaiseDisconnected`, end the connection, then `Rethrow` the first exception. A datagram session has nobody to rethrow to: there it becomes the reason of the disconnect.
- **`PendingRequest` Pooling & Retries:**
  - `PendingRequest` packs generation + settled state into one 64-bit word updated via CAS so a late timer callback can never time out a re-rented request.
  - A callback belongs to the use the request had when it registered: whoever calls an `IPendingRequestObserver` later (the table, an event handler) hands back the `CurrentUse` it stored at registration, never one read at call time.
  - Client `RequestAsync` / `TryRequestAsync` timeout does not cancel server execution; only retry packets marked `[PacketIdempotent]` (`NALIX115`).
  - **Server rejection (opt-in):** the server answers a rate-limited request with `Directive` FAIL / `RATE_LIMITED` / `RETRY` carrying the request's `SequenceId`, `Arg0` = opcode, and (middleware only) `Arg1` = retry-after ms, `Arg2` = credit. `RequestOptions.FailOnDirective` turns it into `RequestRejectedException` (default off, so existing `TimeoutException` handling is unchanged); `RetryOnRejection` retries `RETRY`-advised rejections within `RetryCount`/`DeadlineMs`, honouring `RetryAfter` capped by `MaxRetryAfterMs`. Retry stays opt-in because non-idempotent writes must not be resent blindly. A pending request only sees Directive frames when it opted in (`IPendingRequestObserver.AcceptsDirective`).
  - **Streams need no opt-in:** `StreamAsync` and `RequestWithStreamAsync` end with `RequestRejectedException` on a FAIL or TIMEOUT directive (`Internal/RequestRefusal.cs` reads every path; `RequestAsync` ignores TIMEOUT). `RequestWithStreamAsync` releases what had arrived and never repeats the attempt.

## Detail Reference — Load When Needed

| Trigger | Reference file |
| :--- | :--- |
| Server `IAsyncEnumerable<T>` streaming, `StreamExtensions` / `HeaderStreamExtensions`, or `[RpcService]` (`RpcCall` / `RpcStream`) | `reference/streaming-and-rpc.md` |
