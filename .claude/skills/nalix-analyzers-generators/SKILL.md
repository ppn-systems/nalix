---
name: nalix-analyzers-generators
description: >-
  Enforce KnownNames registration, incremental generator value-equality caching,
  deterministic hint names, and AOT MSBuild property isolation in Nalix.Analyzers.Generators.
  Use when working on source generators for serialization, packets, handlers, DI, config, or RPC.
---

# Nalix.Analyzers.Generators

## Scope

- **Project:** `analyzers/Nalix.Analyzers.Generators` (Dependency Level 0 — targets `netstandard2.0`, Roslyn only, packed into `Nalix.Abstractions` and referenced as an analyzer across `src/`, `tests/`, and `extensions/`).
- **Inspect first:** `Internal/KnownNames.cs`, `Internal/ModelEquality.cs`, `Internal/GeneratorDiagnosticDescriptors.cs`, and the seven incremental generators:
  - `SerializeFormatterGenerator` (`[GenerateFormatter]`)
  - `PacketRegistryGenerator` (`PacketBase<T>` + `[Packet]`)
  - `PacketSchemaGenerator` (`PacketBase<T>` pooling `ResetForPool` / schema)
  - `PacketHandlerGenerator` (`[PacketHandler]`)
  - `ConfigurationGenerator` (`ConfigurationLoader` / `ConfigurationManager` AOT binding)
  - `InstanceGenerator` (`[Injectable]` / `SingletonBase<T>` AOT activation)
  - `RpcClientGenerator` (`[RpcService]` typed RPC client generation)

## Rules & Invariants

- **`KnownNames` First Rule:**
  - Generators must never reference Nalix runtime assemblies; all type and attribute matching is string/metadata-name based.
  - Register every new namespace, type, or attribute constant in `Internal/KnownNames.cs` **before** referencing it in generator code — never hardcode metadata strings inline.
  - Follow `KnownNames.cs` conventions: fully qualified strings for namespaces and `*MetadataName` constants; short names for attribute/type identifier constants where unambiguous.
- **Strict Incremental Pipeline Caching (`IIncrementalGenerator`):**
  - Pipeline intermediate models must be immutable value-equatable types (`readonly struct` / `IEquatable<T>` using `ModelEquality` for `ImmutableArray<T>`) — never pass `ISymbol` or `SyntaxNode` instances across pipeline stages, which breaks Roslyn incremental caching and causes full regeneration on every keystroke.
  - Never call non-deterministic APIs (`DateTime`, `Guid.NewGuid`, random values, unordered dictionary iteration) inside transforms or emitted source.
  - Use deterministic, collision-free `hintName` values in `context.AddSource` (use `Internal/Fnv1a.cs` only for deterministic identifier/name hashing, never for security).
- **MSBuild AOT Isolation:**
  - `ProjectReference` items pointing to `Nalix.Analyzers.Generators` in `Directory.Build.props` must keep `OutputItemType="Analyzer" ReferenceOutputAssembly="false"` and strip AOT/RID properties (`GlobalPropertiesToRemove`) so `PublishAot=true` on a consuming app does not break `netstandard2.0` generator compilation.

## Procedures

### Adding Support for a New Attribute or Generated Pattern

1. Define the public attribute/contract in `src/Nalix.Abstractions` first.
2. Add its constant(s) to `Internal/KnownNames.cs`.
3. Extract syntax/symbol data into a value-equatable model (`IEquatable<T>`) inside the `SyntaxProvider` transform, keeping the transform allocation-light.
4. Emit deterministic C# source (with `#nullable enable` and fully qualified type names) and inspect generated files under `build/obj/<Project>/...` (`EmitCompilerGeneratedFiles` is enabled in `src/Directory.Build.props`).
5. Add generator snapshot/behavior tests in `tests/Nalix.Analyzers.Tests`.

### Debugging Stale or Missing Generated Code

1. Verify the target project actually attaches `Nalix.Analyzers.Generators` in its `Directory.Build.props` (`Nalix.Abstractions` intentionally does not).
2. Confirm trigger metadata names in `KnownNames.cs` match the attribute's namespace and full name exactly.
3. Run a non-incremental build (`--no-incremental`) after changing trigger attributes so stale generated files are purged.

## Gotchas

- **Passing `ISymbol` through `IncrementalValuesProvider` destroys IDE responsiveness:** Symbols compare by compilation identity, invalidating downstream outputs on every single edit across the solution.
- **Generator diagnostic ID collisions:** Check both `Internal/GeneratorDiagnosticDescriptors.cs` and `Nalix.Analyzers/Diagnostics/DiagnosticDescriptors.cs` before assigning a new `NALIXxxx` diagnostic ID.
- **Emitted code without `global::` or full qualification:** Consuming projects may define conflicting local type names; always emit fully qualified type references in generated source.
