# AGENTS.md — Nalix Agent Instructions

> Single agent entry point (Antigravity, Claude Code, Codex, Copilot, Cursor) — there is no `CLAUDE.md`. **Deep domain rules live in [`.claude/skills/`](.claude/skills/) (`.claude/skills/<name>/SKILL.md`); load a skill only when your task touches its area.**

## Before Starting Work

1. Read the `AGENTS.md` closest to the files you edit (for example [`tests/AGENTS.md`](tests/AGENTS.md) when touching tests) and load the matching skill(s) from the table at the bottom.
2. Check [`do-not-do`](.claude/skills/do-not-do/SKILL.md) if unsure whether an action is permitted, and run [`review-gates`](.claude/skills/review-gates/SKILL.md) before committing or opening a PR.
3. **Think & stay surgical:** State assumptions explicitly (ask rather than guessing when ambiguous); touch only what the task requires; do not add unrequested features, abstractions, or NuGet packages; never commit directly to `master`.

## Dependency Graph (Strict Upward-Only DAG)

Never introduce circular references, skip/invert levels, or add external NuGet dependencies without explicit approval:

```plaintext
Level 0    : Nalix.Analyzers / .CodeFixes / .Generators  (Roslyn only, netstandard2.0, packed into Abstractions)
Level 0    : Nalix.Abstractions                          (zero internal deps, packs analyzers)
Level 1    : Nalix.Environment                           -> Abstractions
Level 2    : Nalix.Codec                                 -> Abstractions, Environment (+ Analyzers.Generators)
Level 2    : Nalix.Framework                             -> Abstractions, Environment (no Codec reference)
Level 3    : Nalix.Runtime                               -> Abstractions, Framework, Codec
Level 3    : Nalix.Network                               -> Abstractions, Framework (no Codec reference)
Level 3    : Nalix.SDK                                   -> Codec
Level 4    : Nalix.Hosting                               -> Abstractions, Framework, Codec, Runtime, Network
Extensions : Nalix.Observability / .Traversal / .SDK.Traversal / .Tunneling (+ *.Contracts)
```

## Global Non-negotiables

- **Targets:** C# 14; libraries and tests multi-target `net10.0;net11.0` from identical sources (zero warnings on both, no per-target forks); `analyzers/*` target `netstandard2.0`; all shipped packages stay `IsAotCompatible=true` and `IsTrimmable=true`.
- **Style (`.editorconfig` `:error`):** Two-line Apache-2.0 header, UTF-8, LF in git, file-scoped namespaces, Allman braces, `Nullable=enable`, **never use `var`**, **qualify instance methods/properties/events with `this.` and never qualify fields** (`_camelCase`, `s_camelCase`, `t_camelCase`, `PascalCase` consts), `sealed` classes, `readonly struct` value types, XML docs on all public APIs, partial splits (`.Types.cs`, `.Cleanup.cs`, `.Report.cs`) only past 800 lines. Detail: [`csharp-and-aot`](.claude/skills/csharp-and-aot/SKILL.md).
- **Hot Paths & Security:** Zero allocations on hot paths (`Span<T>`, `LeaseRef`, `ObjectPoolManager`, `PacketFactory<T>.Acquire()`, no LINQ/closures). Reuse `Nalix.Codec.Security` (`EnvelopeCipher`, `HandshakeX25519`) — never invent crypto, generate external nonces, or log secrets. Detail: [`wire-and-crypto`](.claude/skills/wire-and-crypto/SKILL.md).
- **Public API Stability:** Do not rename, remove, or change shipped public APIs unless requested. Every `IsPackable=true` project tracks new public members in `PublicAPI.Unshipped.txt` (`RS0016`/`RS0017`); never edit `PublicAPI.Shipped.txt` mid-cycle.
- **Scoped Build & Test:** Run `dotnet build` / `dotnet test` **only** when files under `src/`, `analyzers/`, `extensions/`, or `tests/` changed — never for docs, skills, workflows, or metadata. Full matrix: [`review-gates`](.claude/skills/review-gates/SKILL.md).

## Skills — Load by Area

| Working on… | Skill |
| :--- | :--- |
| Locating code, placing a new file/project, solutions & `build/` output map, tracing a feature | [`repo-navigation`](.claude/skills/repo-navigation/SKILL.md) |
| Fast "is this allowed?" prohibition check across the repo | [`do-not-do`](.claude/skills/do-not-do/SKILL.md) |
| Any C# code — `.editorconfig` error rules, `net10.0;net11.0` multi-target traps, hot-path zero-alloc, Native AOT | [`csharp-and-aot`](.claude/skills/csharp-and-aot/SKILL.md) |
| Packets, `[SerializeOrder]`, `LiteSerializer`, `BufferLease` / `LeaseRef`, pooling, `FragmentAssembler`, `EnvelopeCipher` / X25519 | [`wire-and-crypto`](.claude/skills/wire-and-crypto/SKILL.md) |
| TCP / WebSocket / NDP datagram sockets, timing wheels, `ConnectionHub`, `ConnectionGuard`, session resume, `Map*`/`Use*` hosting, `extensions/` (`Traversal`, `Tunneling`, `Observability`) | [`transports-and-sessions`](.claude/skills/transports-and-sessions/SKILL.md) |
| `[PacketHandler]`, `ReplyAsync` vs `SendAsync`, middleware, throttling, `[Inject]`, or client `Nalix.SDK` sessions, subscriptions, streaming, RPC, cancellation | [`dispatch-and-sdk`](.claude/skills/dispatch-and-sdk/SKILL.md) |
| `NALIXxxx` diagnostics, `LeaseFlow` `[Borrowed]` CFG rules, MEF `[Shared]` code fixes, or the 7 incremental source generators (`KnownNames`) | [`roslyn-tooling`](.claude/skills/roslyn-tooling/SKILL.md) |
| Before commit / PR / "done" — scoped build/test matrix, `PublicAPI.Unshipped.txt`, `tests/AGENTS.md`, `ci_plan.py` shards, Conventional Commits | [`review-gates`](.claude/skills/review-gates/SKILL.md) |
