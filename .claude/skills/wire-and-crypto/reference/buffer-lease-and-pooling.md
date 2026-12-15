# Buffer Leases, Pooling, Fragmentation & Identity

Deep invariants for `Nalix.Environment` and `Nalix.Framework` memory/state primitives.

## `BufferLease` & `LeaseRef` Ownership

- **Reference-counted lifetime:** `Retain()` increments the ref count; `Dispose()` decrements it and returns the buffer to `BufferPoolManager` at zero.
- **Async / queue handoff:** Always call `Retain()` **before** passing a lease across an `await`, channel, or background worker when the producer also disposes its own reference. Missing `Retain()` causes silent cross-connection payload corruption when the buffer is re-rented mid-read.
- **`LeaseRef` (`lease.AsRef()`):** Stack-only `ref struct` read-only view with **no `Dispose()`** that cannot be boxed, stored in fields, or kept across `await`. Prefer `LeaseRef` (or `[Borrowed] IBufferLease` when async/interface signatures require it) for read-only consumers; `view.Retain()` is the sole legal way to promote a view into an owned lease.
- **Generation tracking:** `BufferLease.Generation` increments on every final return to the pool (never cleared on rent); `LeaseRef.IsAlive` and Debug assertions catch use-after-return.
- **Detaching (`ReleaseOwnership()`):** Permanently detaches the underlying `byte[]` from the lease shell so `Dispose()` will not pool-return it; the caller assumes full responsibility for returning that array.

## `DataReader` / `DataWriter`, `SequenceCounter` & `FragmentAssembler`

- **`DataReader`:** Stack-only sequential `ref struct` (no backward seek, cannot cross `await` or live on the heap). Verify full byte consumption on framed payloads to detect wire-size drift early. `DataWriter` auto-expands from pooled backing buffers.
- **Strictly per-connection state:** Both `SequenceCounter` (sliding-window anti-replay) and `FragmentAssembler` (12-byte `FragmentHeader`: stream ID + fragment index + total count) are **one instance per connection** — never share across connections.
- **Fragmentation memory bound:** Partial fragmented streams sit in memory until complete or expired; enforce `MinFragmentPermissionLevel` (`ESTABLISHED`) and stream timeouts so unauthenticated peers cannot exhaust memory with incomplete fragments.

## `ObjectPoolManager`, `BufferPoolManager` & Snowflake IDs (`Nalix.Framework`)

- **`ObjectPoolManager`:**
  - Uses compile-time `PoolType<T>.Id` array indexing on hot paths (zero dictionary lookups per rent/return; note `PoolType<T>.Id` is per `AssemblyLoadContext`).
  - `IPoolable.ResetForPool()` must reset every mutable field/property (or `OnRent()` must initialize it); mark intentional survivors `[SkipClean]` / `[Inject]` (`NALIX107`, `NALIX120`). Never access an instance after `Return` (`NALIX121`).
  - Monitor outstanding balance (`Get − Return`) and miss-rate health escalation (`ElevatedFailureThreshold`); trim cycles never shrink below `Max(MinimumKeepObjects, capacity / 12)`.
- **`BufferPoolManager`:**
  - Bucketed internal pools with `ArrayPool<byte>.Shared` fallback, cached suitable-size lookup, adaptive expansion under soft cap + budget, and `ShrinkSafetyPolicy` (25% min retention, ≤20% shrink per cycle, ≥1 buffer floor). Memory budget updates respect a cached TTL.
- **Snowflake IDs (64-bit):**
  - Layout: `Type (8) | Timestamp (32, Unix seconds) | Sequence (14, atomic per second) | MachineID (10)`.
  - Every node must configure a unique `MachineID` (`0–1023`); duplicate `MachineID`s collide under load, and monotonicity holds only within a single node.
