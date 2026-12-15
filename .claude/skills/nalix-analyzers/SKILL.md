---
name: nalix-analyzers
description: >-
  Enforce Roslyn diagnostic ID allocation (NALIXxxx), zero-allocation IDE analysis,
  cached SymbolSet resolution, and IBufferLease / IPoolable data-flow ownership rules
  in Nalix.Analyzers. Use when adding, debugging, or modifying Nalix analyzer diagnostics.
---

# Nalix.Analyzers

## Scope

- **Project:** `analyzers/Nalix.Analyzers` (Dependency Level 0 — targets `netstandard2.0`, Roslyn APIs only, packed into `Nalix.Abstractions`).
- **Inspect first:** `Diagnostics/DiagnosticDescriptors.cs`, `Analyzers/NalixUsageAnalyzer.cs`, `Analyzers/NalixUsageAnalyzer.SymbolSet.cs`, and specialized partial files (`.LeaseFlow.cs`, `.LeaseOwnership.cs`, `.HandlerPolicy.cs`, `.SdkUsage.cs`, `.SecretComparison.cs`, `.ConfigurationValidation.cs`, `.RpcService.cs`).

## Rules & Invariants

- **Target & Dependency Boundary:**
  - Must target `netstandard2.0` and reference Roslyn packages only — never reference Nalix runtime assemblies. Resolve Nalix types strictly by metadata name through `SymbolSet`.
- **Sequential Diagnostic IDs (`NALIXxxx`):**
  - IDs are allocated sequentially across `DiagnosticDescriptors.cs` (not bucketed by hundreds).
  - Never reuse retired IDs (`NALIX025`, `NALIX026`, `NALIX043`). Always allocate the next unused sequential `NALIXxxx` identifier.
- **Zero-Allocation IDE Hot Path:**
  - Analyzers execute continuously on every keystroke in the IDE. Avoid heap allocations (`new List<T>()`, LINQ, string concatenations) on syntax/operation callbacks; use `ImmutableArray`, `stackalloc`, or pooled structures.
  - Resolve `INamedTypeSymbol` instances once per compilation inside `SymbolSet` (`CompilationStartAction`) — skip the rule cleanly when optional target symbols are absent from the compilation.
  - Honor `context.CancellationToken` before expensive semantic or control-flow work.
- **Ownership & Data-Flow Semantics (`LeaseFlow` / `LeaseOwnership`):**
  - Parameters typed `IBufferLease` without `[Borrowed]` take ownership by contract (`NALIX039`, `NALIX108–NALIX110`, `NALIX119`); `bool`-returning methods, generic `T` parameters, and delegate calls are treated as conditional/non-owning.
  - `[Borrowed]` belongs on the interface or base declaration (`NALIX119` flags implementation-only annotations) and forbids disposing, storing `Memory`, or capturing in background tasks without `Retain()`.
  - Flow tracking uses "possibly released" move semantics across branches and `try`/`catch` edges; pooled mode (`NALIX121`) reuses the same CFG engine to flag use-after-`Return`.
- **Suppression Policy:**
  - Only suppress diagnostics locally around the specific justified statement with a clear inline rationale — never disable `NALIX*` rules project-wide.

## Procedures

### Adding a New Diagnostic Rule

1. Check `DiagnosticDescriptors.cs` for the highest existing `NALIXxxx` ID (and check `GeneratorDiagnosticDescriptors.cs` in `Nalix.Analyzers.Generators` so IDs never collide across analyzer and generator assemblies).
2. Add a clear, plain-language `DiagnosticDescriptor` explaining both the violation and how to fix it.
3. Cache any required Nalix symbols in `SymbolSet` (or `PolicySymbols`) and guard execution when those symbols are `null`.
4. Implement the check in the matching `NalixUsageAnalyzer.<Area>.cs` partial file and wire a code fix in `Nalix.Analyzers.CodeFixes` when an automated fix is unambiguous.
5. Add positive, negative, and edge-case tests in `tests/Nalix.Analyzers.Tests`.

## Gotchas

- **Not every `src/` project runs `Nalix.Analyzers` during build:** `src/Directory.Build.props` skips `Nalix.Abstractions`, `Nalix.Environment`, `Nalix.Framework`, and `Nalix.Network` because analyzer rules depend on `Nalix.Codec` symbols. A clean `src/Nalix.sln` build does not mean a new rule was exercised against those four projects.
- **Analyzer test compilations include real `Nalix.Abstractions` assemblies:** Unstubbed Nalix types in older test fixtures resolve to real types from the trusted platform assembly list, so a new mandatory attribute rule can fire on existing test fixtures unless scoped or updated.
- **Unhandled exceptions in an analyzer break the entire solution build:** Guard against incomplete/broken syntax trees during live IDE edits where symbols or syntax children may be missing.
