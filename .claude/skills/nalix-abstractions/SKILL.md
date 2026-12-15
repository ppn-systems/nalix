---
name: nalix-abstractions
description: >-
  Enforce contracts, serialization attributes, connection authentication invariants,
  and zero-dependency rules for Nalix.Abstractions. Use when adding or modifying
  shared interfaces, enums, attributes, value primitives, or IConnection contracts.
---

# Nalix.Abstractions

## Scope

- **Project:** `src/Nalix.Abstractions` (Dependency Level 0 — zero internal Nalix project references; packs Roslyn analyzers and source generators).
- **Inspect first:** `src/Nalix.Abstractions/Nalix.Abstractions.csproj`, existing subdirectories (`Networking/`, `Security/`, `Serialization/`, `Injection/`, `Validation/`), and `PublicAPI.Unshipped.txt`.

## Rules & Invariants

- **Zero Internal Dependencies:** Never add a `ProjectReference` to another Nalix runtime project. Every upper layer depends on `Nalix.Abstractions`; referencing upward creates a circular dependency.
- **Contracts & Metadata Only:** Interfaces, enums, value primitives, and metadata attributes belong here. Business logic, runtime behavior, and stateful services belong in higher layers (`Framework`, `Runtime`, `Network`).
- **Zero-Cost Attributes:** Attributes defined here may be inspected or instantiated on IDE analysis paths. Keep constructors trivial and store metadata properties only — no heavy static initializers or method logic.
- **Pre-Authentication Sentinel (`IConnection`):** `connection.Secret.IsZero` is the canonical check across the runtime indicating a connection has not completed handshake or session resumption.
- **Inline Value Types (`Bytes32`):** Fixed-size `readonly struct` primitives avoid heap allocations only when unboxed. Never type them as `object`, `dynamic`, or store them in non-generic collections on hot paths.
- **Serialization Metadata Contract:**
  - Every serialized member on explicit-layout packets requires `[SerializeOrder(n)]` starting at `0` with no gaps and no duplicates.
  - `[SerializeIgnore]` excludes transient members from wire serialization; `[SerializeHeader]` marks header-positioned metadata; `[Packet]` marks packets for static opcode registration; `[GenerateFormatter]` opts a type into source-generated formatting.
- **Middleware Contract:** `IPacketMiddleware` implementations require `[MiddlewareOrder(n)]` with an explicit order and target stage (`MiddlewareStage`).

## Procedures

### Adding a Shared Contract or Enum

1. Place the type in the matching domain folder under `src/Nalix.Abstractions` using a file-scoped namespace.
2. Document every public type, member, and parameter with XML documentation comments.
3. Update `PublicAPI.Unshipped.txt` when adding new public API surface (see `CONTRIBUTING.md` Public API Tracking).
4. Verify no new package or project dependency was introduced in `Nalix.Abstractions.csproj`.

### Adding a Metadata Attribute

1. Inherit `Attribute` (`sealed`), apply a narrow `[AttributeUsage]`, and expose read-only properties only.
2. If source generators or analyzers must recognize the attribute, register its name in `analyzers/Nalix.Analyzers.Generators/Internal/KnownNames.cs` (and analyzer `SymbolSet` if needed) before writing detection logic.
3. Declare the new public API entry in `PublicAPI.Unshipped.txt`.

## Gotchas

- **`[SerializeOrder]` gaps corrupt wire compatibility:** Skipping an index leaves an unpopulated slot in generated serializers, breaking wire compatibility between client and server builds.
- **`IConnection` partial declarations have wide blast radius:** `IConnection` is split across partial interface files; adding or changing a member affects every transport connection implementation and test fake across `Network`, `Runtime`, and `Tests`.
- **`PermissionLevel` numeric ordering is security-sensitive:** Dispatch permission checks compare numeric enum values. Inserting a new enum member between existing levels without auditing integer values can inadvertently widen handler access.
