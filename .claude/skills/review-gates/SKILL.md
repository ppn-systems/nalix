---
name: review-gates
description: >-
  Use before committing, opening a PR, or reporting a task done — defines the scoped
  build/test matrix, PublicAPI.Unshipped.txt tracking, tests/AGENTS.md invariants,
  ci_plan.py shard checks, and Conventional Commits release-bump rules.
---

# Review Gates

Invoke this skill last, before committing or declaring work complete.

## Gate 1 — Scoped Build & Test Matrix

Match validation strictly to what changed (`AGENTS.md` forbids running builds/tests on non-source changes):

| Touched files | Required local build | Required local tests |
| :--- | :--- | :--- |
| Docs (`*.md`), `.claude/skills/*`, workflows, repo metadata only | **None** (for workflows, validate YAML / `actionlint`) | **None** |
| Single core project under `src/Nalix.<Area>/` or `analyzers/` | `dotnet build src/Nalix.sln -c Release` (catches `net10.0` + `net11.0`, analyzers, and `RS0016`/`RS0017`) | Touching test project(s) in **both `Debug` and `Release`**, then affected `tests/Nalix.Tests.sln` suites in `Release` |
| Extension under `extensions/<module>/` | `dotnet build extensions/<module>/Nalix.<Ext>.sln -c Release` | `dotnet test extensions/<module>/Nalix.<Ext>.sln -c Debug` and `-c Release` |
| Shared build files (`*.props`, `*.targets`, `.editorconfig`) or cross-layer `Abstractions`/`Codec` change | `src/Nalix.sln` **and** all `extensions/*/*.sln` in `Release` | `tests/Nalix.Tests.sln` and `extensions/*/*.sln` tests in `Release` |

- Note how CI (`ci.yml`) splits work: test shards compile for `net10.0` only with `RunAnalyzers=false` and `DisableNalixAnalyzers=true`; `net11.0` compilation, Roslyn analyzers, and `PublicApiAnalyzers` are enforced in the `build` shard! Always run a `Release` build with analyzers on before pushing C# changes.
- Test builds must remain **unsigned** (`SignAssembly!=true`); strong-name signing disables `InternalsVisibleTo` (`CS0122` / `CS1726`).

## Gate 2 — Public API Tracking (`RS0016` / `RS0017`)

`Directory.Build.targets` attaches `Microsoft.CodeAnalysis.PublicApiAnalyzers` to every project with `IsPackable=true` (all 8 `src/Nalix.*` projects plus `Nalix.Traversal`, `Nalix.Traversal.Contracts`, and `Nalix.SDK.Traversal`; `Observability` and `Tunneling` are not `IsPackable`):

1. Keep `#nullable enable` as line 1 of both `PublicAPI.Shipped.txt` and `PublicAPI.Unshipped.txt`.
2. Add new public APIs to `PublicAPI.Unshipped.txt` (`dotnet format analyzers <project>.csproj --diagnostics RS0016`), never to `PublicAPI.Shipped.txt` mid-cycle (entries move to `Shipped` only at release time).
3. Debug-only (`#if DEBUG`) members must never appear in `PublicAPI.*.txt`.
4. Removing or changing an entry in `PublicAPI.Shipped.txt` is a breaking change — stop and confirm with the owner, and mark the commit with `!` or `BREAKING CHANGE:`.

## Gate 3 — Test Quality & Determinism (`tests/AGENTS.md`)

- **Every bug fix ships with a regression test** that fails without the fix.
- **Mirrored layout & naming:** `tests/Nalix.<Project>.Tests/<MirroredFolder>/<Subject>Tests.cs`, `public sealed class`, method names strictly `Method_State_Expectation` (3 PascalCase segments, no `Test`/`Should` prefix, no `Async` suffix).
- **Zero flakiness:** Bind ephemeral port `0` (never fixed ports); await `TaskCompletionSource` / event signals with bounded timeouts (never `Thread.Sleep` or fixed `Task.Delay` waits); never call `Console.WriteLine`; keep whichever assertion library (`Xunit.Assert` vs `FluentAssertions`) the file already uses without mixing both.
- **Process-wide state isolation:** Tests touching `ConfigurationManager`, `InstanceManager.Instance`, static pools, clocks, or `TimingWheel` must join a named `[Collection(TestCollections.*)]` (no raw string literals) and restore mutated state in `finally` / `Dispose`.
- **CI shard check:** If adding/moving a `.csproj`, run `python3 .github/scripts/ci_plan.py plan` — `ci_plan.py` fails CI if any `.Tests` project is unmapped to a Linux shard or missing from its `.sln`.

## Gate 4 — Commit, Branch & Release Hygiene

- Never commit directly to `master`; push a focused `<type>/<slug>` branch off `origin/master` and open a PR. Stage only files belonging to the task (check `git status --short` for pre-existing local dirty files).
- Follow Conventional Commits (`CONTRIBUTING.md`): `fix` triggers a **patch** bump, `feat` triggers a **minor** bump, `!` / `BREAKING CHANGE:` triggers a **major** bump, while `docs`, `ci`, `test`, `refactor`, `perf`, `chore` do not bump on their own — choose the prefix deliberately.
