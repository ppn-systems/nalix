---
name: nalix-environment
description: >-
  Enforce BufferLease reference-counting, DataReader/DataWriter stack semantics,
  per-connection anti-replay and fragmentation state, and AOT configuration binding
  in Nalix.Environment. Use when working on binary I/O, memory leases, INI configuration,
  or packet fragment reassembly.
---

# Nalix.Environment

## Scope

- **Project:** `src/Nalix.Environment` (Dependency Level 1 — depends only on `Nalix.Abstractions`).
- **Inspect first:** `Memory/` (`BufferLease`, `LeaseRef`), `IO/` / binary reader-writer types, `Configuration/` (`ConfigurationManager`, `ConfigurationLoader`), and fragmentation/sequence primitives.

## Rules & Invariants

- **`BufferLease` Reference Counting:**
  - `Retain()` increments the reference count; `Dispose()` decrements it and returns the backing buffer to the pool when the count reaches zero.
  - Always call `Retain()` before handing a lease across an `await` boundary, channel queue, or background worker when the caller will still dispose its own handle.
  - Prefer `lease.AsRef()` (`LeaseRef`, a read-only `ref struct` without `Dispose`) for synchronous read-only parameters that must not store or release the buffer.
  - `Generation` increments on every final pool release so debug assertions and `LeaseRef.IsAlive` detect use-after-return.
  - `ReleaseOwnership()` permanently detaches the raw array from the lease shell; the caller becomes solely responsible for returning that buffer.
- **`DataReader` & `DataWriter`:**
  - `DataReader` is a stack-only `ref struct` advancing sequentially with no backward seek; never box it or store it on the heap. Verify full payload consumption after deserializing fixed/framed payloads to surface size mismatches early.
  - `DataWriter` grows its backing storage from pooled buffers rather than unpooled heap allocations.
- **Per-Connection Stateful Primitives:**
  - `SequenceCounter` (sliding-window anti-replay) and `FragmentAssembler` (12-byte fragment header reassembly) are strictly **one instance per connection** — never share them across connections.
- **AOT Configuration Binding:**
  - Option classes inherit `ConfigurationLoader` and rely on `ConfigurationGenerator` to emit reflection-free binders for `ConfigurationManager`. The consuming project must reference `Nalix.Analyzers.Generators` as an analyzer.
- **Non-Cryptographic Hashing:**
  - Fast checksums such as `XxHash32` are strictly for non-adversarial integrity/indexing — never use them for authentication, MACs, or security verification.

## Procedures

### Passing a `BufferLease` Across Asynchronous Boundaries

1. Confirm whether ownership transfers cleanly (single owner moves into callee) or splits across concurrent/async consumers.
2. Follow `[Borrowed]` parameter annotations enforced by `NALIX039` and `NALIX108–NALIX110`: retain before enqueueing/yielding when the caller also disposes, and ensure every retained handle is disposed in a `finally` block on the consumer path.
3. For synchronous read-only helpers, accept `LeaseRef` (`AsRef()`) or mark the `IBufferLease` parameter `[Borrowed]`.

### Adding a Configuration Option Type

1. Create a `ConfigurationLoader` subclass with properties matching INI keys and validation attributes from `Nalix.Abstractions.Validation` where appropriate (validated at compile time by `NALIX118`).
2. Ensure the project referencing or binding the option type has `Nalix.Analyzers.Generators` attached so the AOT binder is generated.
3. Exclude non-bound properties explicitly with `[ConfiguredIgnore]`.

## Gotchas

- **Missing `Retain()` causes silent data corruption:** Returning a buffer to the pool while an async consumer still reads it overwrites payload bytes in-flight with data from unrelated connections rather than throwing immediately.
- **Incomplete fragmented streams hold memory:** `FragmentAssembler` retains received chunks until reassembly completes or times out; always enforce connection permission gates and timeout cleanup on partial streams.
- **Missing source generator breaks AOT config binding:** Without `ConfigurationGenerator` wired on the consuming project, new `ConfigurationLoader` subclasses will not have generated binding metadata at runtime.
