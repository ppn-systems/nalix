---
name: nalix-framework
description: >-
  Enforce InstanceManager singleton lifecycle, ObjectPoolManager and BufferPoolManager
  reset/retention invariants, distributed Snowflake ID uniqueness, and TaskManager async
  worker rules in Nalix.Framework. Use when working on DI, pooling, IDs, or task scheduling.
---

# Nalix.Framework

## Scope

- **Project:** `src/Nalix.Framework` (Dependency Level 2 — depends on `Nalix.Abstractions`, `Nalix.Environment`, and `Nalix.Codec`).
- **Inspect first:** `Injection/` (`InstanceManager`), `Memory/Objects/` (`ObjectPoolManager`), `Memory/Buffers/` (`BufferPoolManager`), `Identity/` (Snowflake), and `Tasks/` (`TaskManager`).

## Rules & Invariants

- **`InstanceManager` (Singleton DI Container):**
  - Access the container through `InstanceManager.Instance` (`Register<T>`, `RegisterForClassOnly<T>`, `GetOrCreateInstance<T>`, `GetExistingInstance<T>`, `HasInstance<T>`).
  - Complete all service registrations during application setup **before** `NetworkApplication.Build()`.
  - Use `RegisterForClassOnly<T>()` when a concrete class implements multiple interfaces that must not be implicitly aliased in the container.
  - Do not mix `Microsoft.Extensions.DependencyInjection` containers into internal Nalix runtime resolution paths.
- **Object Pooling (`ObjectPoolManager` & `IPoolable`):**
  - Hot-path indexing uses compile-time per-type `PoolType<T>.Id` slots to avoid dictionary lookups.
  - Every `IPoolable.ResetForPool()` implementation must clear **all** mutable fields and auto-properties (or initialize them in `OnRent()`); `NALIX107` and `NALIX120` enforce completeness, while `[SkipClean]` / `[Inject]` mark intentional survivors.
  - Never read or mutate an object after returning it to the pool (`NALIX121` flags post-return usage).
- **Buffer Pooling (`BufferPoolManager`):**
  - Uses bucketed internal pools with `ArrayPool<byte>.Shared` fallback, adaptive expansion within memory budget, and conservative shrink floors (`ShrinkSafetyPolicy`).
  - Memory budget recalculations respect a cached TTL rather than thrashing on every rent/return.
- **Snowflake 64-Bit IDs:**
  - Bit layout packs `Type (8) | Timestamp (32, Unix seconds) | Sequence (14) | MachineID (10)`.
  - Every node in a cluster must have a distinct 10-bit `MachineID` (`0–1023`); duplicate `MachineID` values across active nodes risk ID collisions under concurrent load.
- **`TaskManager` Workers:**
  - Workers are prioritized (`LOW`, `NORMAL`, `HIGH`, `URGENT`) and must remain non-blocking async end-to-end — never call `Thread.Sleep` or synchronous blocking waits inside managed workers.

## Procedures

### Adding a New Pooled Type

1. Implement `IPoolable` on a `sealed` type and reset every mutable member inside `ResetForPool()` (or document survivors with `[SkipClean]`).
2. Rent and return exclusively through `ObjectPoolManager` (or `PacketFactory<T>` / `PacketScope<T>` for packets) on hot paths rather than `new`.
3. Verify `NALIX107` / `NALIX120` / `NALIX121` report zero warnings and check pool outstanding balance (rented minus returned) under concurrent tests.

### Registering a Framework Singleton

1. Mark auto-activatable types for `InstanceGenerator` (`[Injectable]` or `SingletonBase<T>`) when constructor activation is required under Native AOT.
2. Register instances on `InstanceManager.Instance` during builder configuration prior to `Build()`.
3. In tests that mutate `InstanceManager.Instance` or static pools, isolate the test in the appropriate xUnit collection (`tests/AGENTS.md` Process-wide state) and restore state in `Dispose`.

## Gotchas

- **Incomplete `ResetForPool()` leaks cross-session data:** Leaving a single field populated exposes a previous connection's state to the next renter as intermittent data corruption.
- **`PoolType<T>.Id` is per-assembly load context:** Loading the same type across isolated `AssemblyLoadContext` instances produces distinct pool IDs and separate pools.
- **Snowflake IDs are monotonic only within a single node:** Do not rely on Snowflake ordering across distributed machines without logical clocks.
