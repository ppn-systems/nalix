---
name: do-not-do
description: >-
  Use as a fast prohibition check before writing or reviewing changes — one line
  per ban with the required alternative and the skill that owns the full rule.
---

# Do-Not-Do

If an action appears below, **stop**. Exceptions require explicit owner direction. Full mechanics live in the owning skill.

| Do not | Instead | Owner |
| :--- | :--- | :--- |
| Add a NuGet dependency or cross/invert a Level 0–4 `ProjectReference` (e.g., referencing `Codec` from `Network` or `Abstractions`) | Reuse Nalix primitives within allowed lower levels | `repo-navigation` |
| Edit `PublicAPI.Shipped.txt` mid-cycle, or change/remove a public member without updating `PublicAPI.Unshipped.txt` | Add new APIs to `PublicAPI.Unshipped.txt` (`RS0016`); mark breaking changes with `!` / `BREAKING CHANGE:` | `review-gates` |
| Use `var` in C#, write `this._field`, or omit `this.` on an instance method/property/event call | Explicit types everywhere; `_field` bare, `this.Property` / `this.Method()` qualified (`.editorconfig` `:error`) | `csharp-and-aot` |
| Write `#if NET10_0` / per-target conditional branches, or use `net11.0`-only `char` overloads that trigger `CA1307`/`CA1865` on the other target | Compile identical source across `net10.0;net11.0`; use `.AsSpan()` for single-char `StartsWith`/`EndsWith` | `csharp-and-aot` |
| Allocate on hot paths (`LINQ`, closures, boxing `Bytes32`, `new` packet/list per frame) or invent custom crypto / external nonces | `Span<T>`, `LeaseRef` (`AsRef()`), `PacketFactory<T>.Acquire()`, `ObjectPoolManager`, `EnvelopeCipher` | `csharp-and-aot`, `wire-and-crypto` |
| Leave an unattributed `public`/`internal` property on a `[GenerateFormatter]` type expecting it to be skipped, or duplicate `[SerializeOrder(n)]` | Mark non-wire members `[SerializeIgnore]` (unattributed public/internal members serialize at `int.MaxValue`); keep sort keys unique | `wire-and-crypto` |
| Reorder `[SerializeOrder]`, delete a shipped packet member, swap `compress → encrypt`, or change handshake HKDF labels | Append new wire fields with higher order keys; preserve `serialize → LZ4 → AEAD` and protocol proof labels | `wire-and-crypto` |
| Pass `IBufferLease` across `await`/queues without `Retain()`, mark an owning parameter `[Borrowed]`, or touch an `IPoolable` after `Return` | Follow move semantics (`NALIX039`, `NALIX108–110`, `NALIX119`, `NALIX121`); reset every mutable member in `ResetForPool()` (`NALIX107`/`120`) | `wire-and-crypto`, `roslyn-tooling` |
| Assume a clean `src/Nalix.sln` build ran `Nalix.Analyzers` on `Abstractions`, `Environment`, `Framework`, or `Network` | Audit `BufferLease` and pooling lifetimes manually in those 4 projects (`src/Directory.Build.props` skips the analyzer there) | `roslyn-tooling` |
| Pass `ISymbol` or `SyntaxNode` through `IncrementalValuesProvider`, hardcode type strings outside `KnownNames.cs`, or omit `[Shared]` on a `CodeFixProvider` | Value-equatable models (`ModelEquality`), `KnownNames` constants first, `[ExportCodeFixProvider]` + `[Shared]` | `roslyn-tooling` |
| Send a request reply or stream item via `SendAsync`, or keep `IPacketContext<T>` after the handler returns | Use `context.Sender.ReplyAsync(...)` (echoes `SequenceId` for client correlation); extract values before `await`/completion | `dispatch-and-sdk` |
| Wrap caller `CancellationToken` cancellation in `NetworkException`, discard `On<T>()`/`SubscribeTemp<T>()` `IDisposable`, or retry non-`[PacketIdempotent]` packets | Let caller `OperationCanceledException` propagate (`#709/#711/#713`); dispose subscriptions (`NALIX116`); retry idempotent packets only (`NALIX115`) | `dispatch-and-sdk` |
| Send UDP datagrams while holding the datagram engine lock, use `[Obsolete]` `ListenTcp`/`ListenWebSocket`, or hand-edit `Resource.Designer.cs` | Drain/send outside the engine lock; use `MapTcp`/`MapWebSocket`/`MapDatagram`; edit `Resource.resx` only | `transports-and-sessions` |
| Count the VarInt frame-length header against `MaxPayloadSize`, ack an unwrappable tunnel as successful, or untrack a migrated connection by its new address | Compare payload bytes only (`#714`); verify socket unwrap before ack (`#710`); untrack under the indexed address (`#716`) | `transports-and-sessions` |
| Mutate `InstanceManager`, `ConfigurationManager`, static pools, or `TimingWheel` in parallel tests, bind fixed ports, or `Thread.Sleep` | Join an xUnit `[Collection(TestCollections.*)]` and restore in `Dispose`; bind port `0`; await signals with bounded timeouts | `review-gates` |
| Run `dotnet build` / `dotnet test` for docs/workflow-only changes, or commit directly to `master` | Skip build/test when `src/`, `analyzers/`, `extensions/`, and `tests/` are untouched; use a feature branch + PR | `review-gates` |
