---
name: nalix-analyzers-codefixes
description: >-
  Enforce MEF composition attributes, single-diagnostic scoping, trivia preservation,
  and netstandard2.0 constraints in Nalix.Analyzers.CodeFixes. Use when adding,
  debugging, or modifying IDE code fixes for NALIXxxx diagnostics.
---

# Nalix.Analyzers.CodeFixes

## Scope

- **Project:** `analyzers/Nalix.Analyzers.CodeFixes` (Dependency Level 0 — targets `netstandard2.0`, depends on `Nalix.Analyzers` and Roslyn Workspaces, packed into `Nalix.Abstractions`).
- **Inspect first:** Existing `*CodeFixProvider.cs` implementations in `analyzers/Nalix.Analyzers.CodeFixes/` and `tests/Nalix.Analyzers.Tests` code-fix test suites.

## Rules & Invariants

- **Target & Runtime Host Constraint:**
  - Must target `netstandard2.0` so the provider loads inside Visual Studio, VS Code C# Dev Kit, and JetBrains Rider analyzer hosts — never use `.NET 10+`-only BCL APIs.
- **Mandatory MEF Discovery Attributes:**
  - Every provider class (`sealed`, inheriting `CodeFixProvider`) must carry **both** `[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(...))]` and `[Shared]` (`System.Composition`). Omitting `[Shared]` causes silent discovery failure with zero compiler errors.
- **Focused Provider Scope:**
  - Scope each provider to one specific diagnostic (or tightly coupled diagnostic pair sharing the exact same syntax transformation) and mutate a single `Document` per `CodeAction`.
- **Trivia & Formatting Preservation:**
  - Preserve leading and trailing whitespace/comment trivia (`WithLeadingTrivia`, `WithTrailingTrivia`, or `SyntaxAnnotation` / `Formatter.Annotation` patterns consistent with sibling providers) so applying a Quick Action never mangles surrounding user formatting.
- **Distinct Equivalence Keys:**
  - Always supply a stable, unique `equivalenceKey` to `CodeAction.Create` so IDE "Fix All" batching groups only identical transformations.

## Procedures

### Adding a Code Fix for a Diagnostic

1. Inspect a similar `*CodeFixProvider.cs` in `analyzers/Nalix.Analyzers.CodeFixes/` to match syntax rewriting and trivia handling conventions.
2. Create a `sealed` `CodeFixProvider` decorated with `[ExportCodeFixProvider(...)]` and `[Shared]`, returning the exact `NALIXxxx` ID from `FixableDiagnosticIds`.
3. Register the `CodeAction` in `RegisterCodeFixesAsync` with a concise, plain-language title suitable for keyboard Quick Action menus and screen readers, plus a unique `equivalenceKey`.
4. Add before/after code-fix verification tests in `tests/Nalix.Analyzers.Tests` checking both semantics and preserved formatting/trivia.

### Troubleshooting a Missing Code Fix in the IDE

1. Confirm both `[ExportCodeFixProvider]` and `[Shared]` are present on the class.
2. Confirm `FixableDiagnosticIds` matches the reported diagnostic ID character-for-character and that the diagnostic actually fires on the target span.
3. Rebuild the solution cleanly so the IDE refreshes its cached MEF composition catalog.

## Gotchas

- **Missing `[Shared]` fails silently:** Roslyn's MEF host ignores unshared `CodeFixProvider` exports without logging a build warning.
- **`SyntaxFactory` nodes strip user indentation by default:** Replacing a statement or attribute list without transferring trivia collapses indentation or deletes adjacent comments.
- **Colliding `equivalenceKey` values corrupt Fix-All:** Sharing an equivalence key across two different fix variants causes "Fix all in document/project" to apply unintended edits.
