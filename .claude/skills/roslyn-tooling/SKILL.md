---
name: roslyn-tooling
description: >-
  Use when adding, debugging, or modifying NALIXxxx diagnostics in Nalix.Analyzers,
  MEF code fixes in Nalix.Analyzers.CodeFixes, or any of the 7 incremental source
  generators in Nalix.Analyzers.Generators.
---

# Roslyn Analyzers, Code Fixes & Source Generators

Covers `analyzers/Nalix.Analyzers`, `analyzers/Nalix.Analyzers.CodeFixes`, and `analyzers/Nalix.Analyzers.Generators` (all `netstandard2.0`, packed into `Nalix.Abstractions`).

## Non-negotiables — Shared Across All 3 Analyzer Projects

- **`netstandard2.0` & Zero Runtime References:** Reference Roslyn NuGet packages only — never add a `ProjectReference` to any `src/Nalix.*` assembly. Match Nalix types strictly by metadata name string.
- **Zero-Allocation IDE Hot Path:** Analyzers and generator syntax transforms execute on every keystroke in Visual Studio, VS Code, and Rider. Avoid `new List<T>()` churn, LINQ, and string allocations in callbacks; check `CancellationToken` early.
- **Where the analyzers run (`src/Directory.Build.props`):**
  - `Nalix.Analyzers` and `Nalix.Analyzers.CodeFixes` run on every `src/` project, `Nalix.Abstractions`, `Nalix.Environment`, `Nalix.Framework`, and `Nalix.Network` included. They are skipped in CI `test` shards (`DisableNalixAnalyzers=true`) and when `PublishAot=true`.
  - `Nalix.Analyzers.Generators` runs on every project except `Nalix.Abstractions` and the analyzer projects themselves.
  - Silence a hit only with a `#pragma warning disable` / `restore` around the smallest possible lines, with the reason.

## Non-negotiables — `Nalix.Analyzers`

- **Sequential IDs (`NALIXxxx`):** Allocate the next unused sequential ID across **both** `Nalix.Analyzers/Diagnostics/DiagnosticDescriptors.cs` and `Nalix.Analyzers.Generators/Internal/GeneratorDiagnosticDescriptors.cs`. Never reuse retired IDs (`NALIX007`, `NALIX009`, `NALIX018`, `NALIX019`, `NALIX025`, `NALIX026`, `NALIX029`, `NALIX031`, `NALIX043`, `NALIX053`).
- **Reference Entry:** A new rule needs an entry in [`docs/analyzers/diagnostics.md`](../../../docs/analyzers/diagnostics.md); `DiagnosticReferenceTests` fails without it.
- **`SymbolSet` Per-Compilation Cache:** Resolve `INamedTypeSymbol` handles once in `CompilationStartAction` (`Analyzers/Internal/SymbolSet.cs` / `PolicySymbols.cs`) and skip rules gracefully when optional symbols are `null`. Only the `Nalix.Abstractions` symbols `PacketOpcodeAttribute`, `PacketHandlerAttribute` and `IPacket` are required (`NALIX105`); everything else, `PacketBase<T>` included, is optional.
- **CFG Ownership Data-Flow Engine (`Analyzers/Leases/`):**
  - `NALIX108`, `NALIX109`, `NALIX110`, and `NALIX119` are **`error`s** in `.editorconfig` (build-breaking).
  - Unannotated `IBufferLease` parameters **take ownership**; `bool`-returning methods (conditional transfer), generic `T` parameters, and delegates are treated as non-owning.
  - `[Borrowed]` must be placed on the interface/base declaration (`NALIX119`), forbids disposing, storing `Memory`, or capturing in `Task`/`ThreadPool` lambdas without `Retain()` (`NALIX110`), and each `Retain()` grants one subsequent release.
  - Flow analysis uses **"possibly released" move semantics** across branches and `try`/`catch` edges (if `try` disposes before a throwing call and `catch` also disposes, `NALIX108` fires: release last, right before `return`; `NALIX039` leak fires only when certainly still owned at exit).
  - Setting a poolable target type switches the same CFG engine into **pooled mode (`NALIX121`)** to detect use-after-`Return`.
  - `AnalyzeResetForPoolCompleteness` powers both `NALIX107` (`PacketBase<T>`) and `NALIX120` (all `IPoolable`; members initialized in `OnRent()` or marked `[SkipClean]`/`[Inject]` count as handled).

## Non-negotiables — `Nalix.Analyzers.CodeFixes`

- **Mandatory MEF Pair:** Every `CodeFixProvider` (`sealed`) **must** have both `[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(...))]` and `[Shared]` (`System.Composition`). Missing `[Shared]` compiles cleanly and silently never loads in the IDE.
- **Single-Document & Trivia Preservation:** Mutate one `Document` per `CodeAction`, preserve leading/trailing whitespace and comments on replaced `SyntaxNode`s, and use a distinct `equivalenceKey` per fix variant so "Fix All" batching never cross-applies unrelated edits.

## Non-negotiables — `Nalix.Analyzers.Generators`

- **`KnownNames.cs` First:** Register every namespace, type, and attribute name in `Internal/KnownNames.cs` before writing generator logic — never inline magic metadata strings.
- **Value-Equatable Pipeline Models (`IIncrementalGenerator`):** Never pass `ISymbol`, `Compilation`, or `SyntaxNode` out of `CreateSyntaxProvider` transforms — extract plain strings/primitives into `readonly struct : IEquatable<T>` models using `Internal/ModelEquality.cs` for `ImmutableArray<T>`, emit deterministic `global::`-qualified source with stable `hintName`s (`Fnv1a.cs` for deterministic identifier hashing only), and never call `DateTime`/`Guid.NewGuid()`.
- **MSBuild AOT Isolation:** Generator `ProjectReference` items must preserve `OutputItemType="Analyzer" ReferenceOutputAssembly="false"` and `GlobalPropertiesToRemove="PublishAot;PublishTrimmed;IsTrimmable;IsAotCompatible;RuntimeIdentifier;RuntimeIdentifiers"`.

## Detail Reference — Load When Adding Rules or Generators

| Trigger | Reference file |
| :--- | :--- |
| Full map of the 7 source generators, `NALIXxxx` ID ranges, and test-harness platform-assembly gotchas | `reference/diagnostic-and-generator-catalog.md` |
