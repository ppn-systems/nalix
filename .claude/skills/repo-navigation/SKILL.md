---
name: repo-navigation
description: >-
  Use to locate code, choose which project or solution owns a new file, understand
  the Level 0–4 dependency hierarchy across src/, analyzers/, extensions/, tests/,
  benchmarks/, and samples/, or trace a feature from wire contract to handler and SDK.
---

# Repository Navigation

## Non-negotiables

- **Never create a root `.sln` or `.slnx`.** Solutions are scoped by area: `src/Nalix.sln`, `tests/Nalix.Tests.sln`, `analyzers/Nalix.Analyzers.sln`, `extensions/<module>/Nalix.<Module>.sln` (3 module solutions: `observability`, `traversal`, `tunneling`), `benchmarks/benchmarks.slnx`, and per-sample solutions under `samples/*/`.
- **Strict upward-only layer DAG — never skip or invert levels:**
  - **Level 0:** `analyzers/Nalix.Analyzers`, `analyzers/Nalix.Analyzers.CodeFixes`, `analyzers/Nalix.Analyzers.Generators` (`netstandard2.0`, Roslyn only) and `src/Nalix.Abstractions` (zero internal deps; packs all three analyzer DLLs into `analyzers/dotnet/cs`).
  - **Level 1:** `src/Nalix.Environment` → `Abstractions`.
  - **Level 2:** `src/Nalix.Codec` → `Abstractions`, `Environment` (+ `Analyzers.Generators`); `src/Nalix.Framework` → `Abstractions`, `Environment` (**does not reference `Codec`**).
  - **Level 3:** `src/Nalix.Runtime` → `Abstractions`, `Framework`, `Codec`; `src/Nalix.Network` → `Abstractions`, `Framework` (**does not reference `Codec`**); `src/Nalix.SDK` → `Codec`.
  - **Level 4:** `src/Nalix.Hosting` → `Abstractions`, `Framework`, `Codec`, `Runtime`, `Network`.
  - **Extensions (`extensions/<module>/src/`):** Sit above `Hosting` / `Runtime` / `SDK`, grouped by domain (`observability/`, `traversal/`, `tunneling/`), each split into `src/` (`<Module>`, `<Module>.Contracts`, plus `Nalix.SDK.Traversal` in `traversal/src/`) and `tests/`. Wire `*.Contracts` depend only on `Abstractions` + `Codec`.
- **Centralized build outputs:** `src/Directory.Build.props` redirects all core build outputs to `build/bin/<Configuration>/<Project>/` and intermediate/generated source (`EmitCompilerGeneratedFiles=true`) to `build/obj/<Project>/`. Never assume default `<project>/bin` paths for core assemblies.

## Directory Map

| Path | Owns | Solution / Packaging |
| :--- | :--- | :--- |
| `src/Nalix.*` | 8 core NuGet libraries (`net10.0;net11.0`, `IsPackable=true`, `IsAotCompatible=true`) | `src/Nalix.sln` (`nuget.yml`) |
| `src/Shared` | Internal source files linked into more than one library; no public types | No project of its own (`<Compile Include Link>`) |
| `analyzers/Nalix.Analyzers*` | Roslyn diagnostic analyzer, MEF code fixes, and 7 incremental source generators (`netstandard2.0`) | `analyzers/Nalix.Analyzers.sln` (packed inside `Nalix.Abstractions`) |
| `extensions/traversal/` (`src/`, `tests/`) | NAT hole-punch signaling (`Nalix.Traversal`), shared contracts (`Nalix.Traversal.Contracts`), client SDK traversal (`Nalix.SDK.Traversal`), and both test suites (`IsPackable=false`) | `extensions/traversal/Nalix.Traversal.sln` |
| `extensions/observability/`, `extensions/tunneling/` (`src/`, `tests/`) | Runtime observability and reverse TCP raw-socket tunneling + contracts & tests (`IsPackable=false` — shipped as release zip assets) | `extensions/observability/Nalix.Observability.sln`, `extensions/tunneling/Nalix.Tunneling.sln` |
| `tests/Nalix.*.Tests`, `tests/Shared` | 1 test project per core area (mirroring source folder trees), `Nalix.Analyzers.Tests`, and cross-project `Nalix.Integration.Tests` | `tests/Nalix.Tests.sln` |
| `benchmarks/` | Micro- and end-to-end network comparison benchmarks | `benchmarks/benchmarks.slnx` |
| `samples/` | Runnable reference apps (`HelloWorld`, `ChatRoom`, `UdpDatagram`, `SecureMultiTransportHelloWorld`, `BlazorWasm`, `Backend`) | Per-sample `.sln` |
| `.github/workflows/`, `.github/scripts/` | Sharded CI planner (`ci_plan.py`), CodeQL (`_codeql.yml`), OIDC NuGet publishing (`nuget.yml`), extension release (`release-extensions.yml`) | Validated by `actionlint` + `ci_plan.py plan` |

## Tracing a Feature End-to-End

1. **Contract / Attribute / Opcode:** `src/Nalix.Abstractions/Networking/` (or `extensions/<module>/src/Nalix.<Module>.Contracts/`).
2. **Wire Frame & Crypto / Compression:** `src/Nalix.Codec/ProtocolFrames/` or `DataFrames/`, `Serialization/`, `Security/`.
3. **Compile-Time Generation & Diagnostics:** `analyzers/Nalix.Analyzers.Generators/Internal/KnownNames.cs` → generator class → `analyzers/Nalix.Analyzers/Analyzers/Rules/*.cs`.
4. **Transport Socket / Guard / Hub:** `src/Nalix.Network/Listeners/`, `Connections/`, `Internal/Datagram/`, `Internal/Security/`.
5. **Server Handler & Middleware:** `src/Nalix.Runtime/Handlers/`, `Middleware/Standard/`, `Dispatching/`.
6. **Host Builder Wiring:** `src/Nalix.Hosting/INetworkApplicationBuilder.cs` and `NetworkApplicationBuilder.Extensions.cs` (`Map*`, `Use*`).
7. **Client SDK Flow:** `src/Nalix.SDK/Transport/` and `Transport/Extensions/`.
8. **Tests:** Matching mirrored path in `tests/Nalix.<Project>.Tests/<SameSubfolder>/<Subject>Tests.cs` (or `extensions/<module>/tests/`).
