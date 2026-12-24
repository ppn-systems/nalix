---
name: csharp-and-aot
description: >-
  Use when writing or reviewing any C# in src/, analyzers/, extensions/, or tests/ —
  enforces .editorconfig error-level rules (no var, mandatory this. qualification,
  naming), multi-target net10.0;net11.0 compatibility, hot-path zero-allocation
  patterns, and Native AOT / trimming constraints.
---

# C# 14, Multi-Targeting & Native AOT

## Compiler-Enforced Style (`.editorconfig` + `EnforceCodeStyleInBuild=true`)

`warn_as_error = true` and `AnalysisLevel = latest` are active. Violating the rules below fails the Release / CI build:

- **License Header & Encoding:** Two-line header at top of `.cs` files (`// Copyright (c) 2026 PPN Corporation. All rights reserved.` + `// Licensed under the Apache License, Version 2.0.`), UTF-8, LF in git (`.gitattributes` `* text=auto eol=lf`; only `.bat`/`.cmd`/`.ps1` use CRLF), max line length `150`.
- **No `var` Anywhere:** `csharp_style_var_for_built_in_types`, `csharp_style_var_when_type_is_apparent`, and `csharp_style_var_elsewhere` are all `false`. Declare explicit types (target-typed `new()` is allowed when the left-hand type is explicit).
- **`this.` Qualification (`:error`):**
  - **Fields (`false:error`):** Never write `this._field` — write `_field`, `s_field`, or `t_field` bare.
  - **Methods, Properties, Events (`true:error`):** Always write `this.Property`, `this.Method()`, and `this.Event` on instance members.
- **Naming (`:error`):**
  - `private` instance fields: `_camelCase`
  - `private static` fields: `s_camelCase`
  - `[ThreadStatic]` fields: `t_camelCase`
  - `const` fields: `PascalCase` (no prefix)
  - Interfaces: `IPascalCase`; types, methods, properties, enum members: `PascalCase`
- **Layout & Modifiers:** File-scoped namespaces matching folder paths (`IDE0130`), `using` directives outside the namespace (`System.*` sorted first), Allman braces (`csharp_new_line_before_open_brace = all`), explicit accessibility modifiers, `sealed` on non-inherited classes, `readonly struct` on value types.
- **Large Class Splitting:** Split into `<Type>.cs`, `<Type>.Types.cs`, `<Type>.Cleanup.cs`, `<Type>.Report.cs` partials **only when a file exceeds 800 lines**.
- **Public API Docs & Validation:** XML documentation (`CS1591`) and null/range guard clauses (`CA1062`, `ArgumentNullException.ThrowIfNull`) are required on all public members; specify `CultureInfo.InvariantCulture` (`CA1305`) and `StringComparison` (`CA1307`/`CA1310`).

## Multi-Targeting (`net10.0;net11.0` & `netstandard2.0`)

- Every library and test project compiles **from identical source** for `net10.0` and `net11.0` — do not introduce `#if NET11_0` forks.
- **Cross-target analyzer trap (`CA1307` vs `CA1865`):** `net11.0` adds `string.StartsWith(char, StringComparison)` and flags 1-arg `char` calls with `CA1307`, while `net10.0` lacks that overload and flags 1-char string literals with `CA1865`. Use `s.AsSpan().StartsWith('x')` / `EndsWith('x')` (or list patterns `s is ['x', ..]`) so both targets compile with zero warnings.
- **Runtime async differences on `net11.0`:** Avoid relying on callback ordering nuances of `SemaphoreSlim.WaitAsync(CancellationToken)` cancellation continuations; prefer deterministic `TaskCompletionSource` / atomic CAS signaling when coordinating custom wake-ups.
- `analyzers/*` target `netstandard2.0` exclusively — no `.NET 10+` BCL APIs there.

## Hot Paths vs Cold Paths & Native AOT

- **Proportional Optimization:**
  - **Hot paths** (socket send/receive, frame transform, serialization, packet dispatch, middleware, throttling, timing wheels, Roslyn analyzer callbacks): **zero heap allocations** — `Span<T>` / `ReadOnlySpan<T>`, `LeaseRef` (`AsRef()`), `ObjectPoolManager`, `PacketFactory<T>.Acquire()`, `ValueTask`, static lambdas (`csharp_prefer_static_anonymous_function = true`), no LINQ, no boxing (`Bytes32` or structs). `Interlocked.Read` is a locked write (it takes the cache line for itself): read a 64-bit counter with `Volatile.Read`.
  - **Cold paths** (host startup, `NetworkApplicationBuilder`, option configuration): prioritize clarity, order-independence before `Build()`, and AOT safety.
- **Native AOT & Trimming (`IsAotCompatible=true`, `IsTrimmable=true`):**
  - Never use unannotated reflection (`Activator.CreateInstance` on arbitrary `Type`, reflection-based binding, `Expression.Compile` without AOT fallback).
  - Serialization (`[GenerateFormatter]`), config binding (`ConfigurationLoader`), DI activation (`[Injectable]` / `SingletonBase<T>`), packet dispatch (`[PacketHandler]`), and RPC (`[RpcService]`) all rely on compile-time generators in `Nalix.Analyzers.Generators`.
  - When `InstanceManager` caches constructor/activator signatures (`InstanceManager.Activators.cs`), include **every** argument's runtime type in the signature cache key (`#715`).
  - Annotate generic factory/registration APIs (`MapHandlers`, `MapTcp`, `MapWebSocket`, `MapDatagram`) with `[DynamicallyAccessedMembers(...)]` so trimmer analysis succeeds.
