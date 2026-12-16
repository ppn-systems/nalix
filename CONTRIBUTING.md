# Contributing to Nalix

Thank you for considering contributing to Nalix! It's people like you that make Nalix a great tool for real-time communication and data sharing.

---

## Table of Contents

- [Code of Conduct](#code-of-conduct)
- [Licensing & Developer Certificate of Origin (DCO)](#licensing--developer-certificate-of-origin-dco)
- [Governance & Continuity](#governance--continuity)
- [Development Environment](#development-environment)
- [How to Contribute](#how-to-contribute)
- [Commit Convention](#commit-convention)
- [Coding Standards](#coding-standards)
- [Pull Request Process](#pull-request-process)
- [CI Quality Gates](#ci-quality-gates)
- [Release Automation](#release-automation)
- [Issue Reporting](#issue-reporting)
- [Architecture](#architecture)
- [Community](#community)

---

## Code of Conduct

This project and everyone participating in it is governed by the [Nalix Code of Conduct](CODE_OF_CONDUCT.md). By participating, you are expected to uphold this code. Please report unacceptable behavior via a [private security advisory](https://github.com/ppn-systems/Nalix/security/advisories/new).

---

## Licensing & Developer Certificate of Origin (DCO)

Nalix is licensed under the [Apache License, Version 2.0](LICENSE). Under Section 5 of the Apache-2.0 license, all contributions submitted to this repository are licensed under the same Apache-2.0 terms (**inbound = outbound**); no separate Contributor License Agreement (CLA) is required.

To certify that you have the legal right to submit your work, Nalix uses the [Developer Certificate of Origin (DCO) 1.1](https://developercertificate.org/):

- By adding a `Signed-off-by` line to a commit, you certify that you authored the contribution yourself, or have the right to submit it under the repository's open-source license, and that your contribution is accurate to the best of your knowledge.
- Sign off your commits with `git commit -s`, which appends:

  ```text
  Signed-off-by: Your Name <your.email@example.com>
  ```

- Automated dependency and release bots (such as Dependabot) are exempt from manual DCO sign-off.

---

## Governance & Continuity

- **[GOVERNANCE.md](GOVERNANCE.md)** — Defines project roles (`Project Lead`, `Maintainer`, `Security Maintainer`, `Release Manager`, `Contributor`), decision-making processes, and role promotion/step-down policies.
- **[CONTINUITY.md](CONTINUITY.md)** — Documents operational continuity, critical asset stewardship, inactivity/succession procedures, and bus-factor mitigation.

---

## Development Environment

### Prerequisites

| Tool | Version |
| :--- | :--- |
| [.NET SDK](https://dotnet.microsoft.com/download/dotnet/11.0) | 11.0+ (packages multi-target `.NET 10` and `.NET 11`) |
| IDE | [Visual Studio 2026](https://visualstudio.microsoft.com/vs/) / [VS Code](https://code.visualstudio.com/) / [Rider](https://www.jetbrains.com/rider/) |
| [Git](https://git-scm.com/) | Latest |

### Getting Started

1. **Fork** the repository on GitHub.

2. **Clone** your fork locally:

   ```bash
   git clone https://github.com/<your-username>/Nalix.git
   cd Nalix
   ```

3. **Add upstream** remote:

   ```bash
   git remote add upstream https://github.com/ppn-systems/Nalix.git
   ```

4. **Create a branch** for your work:

   ```bash
   git checkout -b feature/your-feature-name
   ```

5. **Build** the solution to verify everything compiles:

   ```bash
   dotnet build src/Nalix.sln --configuration Release
   ```

---

## How to Contribute

### Workflow

1. Sync with upstream: `git pull upstream master`
2. Create a feature branch.
3. Make your changes.
4. Write or update tests as needed.
5. Run the test suite: `dotnet test tests/Nalix.Tests.sln --configuration Release`
6. Commit with a [conventional message](#commit-convention).
7. Push to your fork and open a Pull Request.

### Types of Contributions

| Type | Description |
| :--- | :--- |
| Features | New functionality or capabilities |
| Bug Fixes | Corrections to existing behavior |
| Documentation | Improvements to docs, comments, or examples |
| Tests | New or improved test coverage |
| Code Quality | Refactoring, formatting, or cleanup |

---

## Commit Convention

We follow the [Conventional Commits](https://www.conventionalcommits.org/) specification for consistent commit history and automated versioning.

### Format

```text
<type>(optional-scope): <short description>

[optional body]

[optional footer]
```

### Commit Types

| Type | Purpose |
| :--- | :--- |
| `feat` | A new feature |
| `fix` | A bug fix |
| `refactor` | Code change (no feature/fix) |
| `perf` | Performance improvement |
| `docs` | Documentation only |
| `test` | Adding or updating tests |
| `build` | Build system or dependencies |
| `ci` | CI/CD pipeline changes |
| `chore` | Maintenance (no production code) |
| `style` | Formatting or non-functional cleanup |
| `revert` | Revert a previous commit |

### Best Practices

- Keep the subject line short, imperative, and lowercase.
- Do not end the subject with a period.
- Use an optional scope to identify the affected package or area.
- Prefer one logical change per commit.

### Version Bump Rules

When release automation is enabled:

| Commit Type | Release |
| :--- | :--- |
| `fix` | Patch (`x.x.+1`) |
| `feat` | Minor (`x.+1.0`) |
| `!` or `BREAKING CHANGE:` footer | Major (`+1.0.0`) |

### Examples

```text
feat(network): add UDP replay guard for authenticated sessions
fix(logging): handle null formatter options in file target
docs(readme): update package overview for Nalix.SDK
test(framework): add coverage for Snowflake overflow handling
build(ci): align release-please changelog types
```

---

## Coding Standards

### C# Code Style

We follow the [Microsoft C# Coding Conventions](https://docs.microsoft.com/en-us/dotnet/csharp/fundamentals/coding-style/coding-conventions) with additional guidelines:

- Use **4 spaces** for indentation (no tabs) and Allman braces (`{` on a new line).
- Always use **explicit type declarations** — never use `var` (target-typed `new()` is fine when the left-hand type is explicit).
- Qualify instance methods, properties, and events with `this.` (`this.Property`, `this.Method()`), and **never** qualify fields (`_camelCase` for private instance, `s_camelCase` for private static, `t_camelCase` for `[ThreadStatic]`, `PascalCase` for `const`).
- Use file-scoped namespaces matching the folder path.
- Use expression-bodied members when appropriate.
- Prefer pattern matching (`is`) over type checking and casting.
- Keep methods short and focused on a single responsibility.
- Write self-documenting code and XML documentation on all public APIs.
- Full compiler-enforced rules are codified in [`.editorconfig`](.editorconfig).

### SOLID Principles

| Principle | Guideline |
| :--- | :--- |
| **S**ingle Responsibility | Each class should have only one reason to change. |
| **O**pen/Closed | Open for extension, closed for modification. |
| **L**iskov Substitution | Derived classes must be substitutable for their base classes. |
| **I**nterface Segregation | Prefer many client-specific interfaces over one general-purpose interface. |
| **D**ependency Inversion | Depend on abstractions, not concretions. |

### Public API Tracking

Every NuGet-packaged project (`IsPackable=true`) is analyzed by `Microsoft.CodeAnalysis.PublicApiAnalyzers`, enabled centrally in `Directory.Build.targets`. Each such project has two files next to its `.csproj`:

- `PublicAPI.Shipped.txt`: the public API of released versions.
- `PublicAPI.Unshipped.txt`: public API added or changed since the last release.

When you add, remove, or change a public member, the build reports `RS0016` (not in the declared API) or `RS0017` (declared but missing). To update:

1. Build in `Release`: `dotnet build src/Nalix.sln -c Release`. Build the extension solutions too if you changed them.
2. Apply the analyzer's code fix. It writes new members to `PublicAPI.Unshipped.txt`: `dotnet format analyzers <project>.csproj --diagnostics RS0016`. Remove `RS0017` entries from the file by hand.
3. Review the diff. Removing or changing a shipped member is a breaking change: mark the commit with `!` or a `BREAKING CHANGE:` footer so the release is a major bump (see [Version Bump Rules](#version-bump-rules)).
4. When a release ships, move the contents of `PublicAPI.Unshipped.txt` into `PublicAPI.Shipped.txt` and leave `#nullable enable` as the only line in `Unshipped`.

Keep the `#nullable enable` line as the first line of both files. Members that exist only in `Debug` builds (for example under `#if DEBUG`) are not part of the released API and should not appear in `Shipped`.

---

## Pull Request Process

1. Ensure your code adheres to the [coding standards](#coding-standards).
2. Update documentation if your changes affect public APIs or behavior.
3. Include relevant tests for your changes.
4. Verify the PR passes all [CI quality gates](#ci-quality-gates).
5. A maintainer will review your PR and may request changes.
6. Once approved, your PR will be merged into the `master` branch.

---

## CI Quality Gates

Pull requests and pushes to `master` must pass the `CI OK` check of the `CI` workflow (`.github/workflows/ci.yml`):

| Check | Description |
| :--- | :--- |
| Build | `src/Nalix.sln` and `extensions/*/*.sln` in Release for every target framework, analyzers and `-warnaserror` on |
| Tests | Every test project on Linux (with coverage uploaded to Codecov), the client-side ones also on Windows |
| Workflow lint | `actionlint` over `.github/workflows` |

CI only runs the parts a change can affect; see [tests/README.md](tests/README.md#continuous-integration).

---

## Release Automation

Releases follow Conventional Commits and are driven from the `master` branch:

- `fix` commits → next **patch** release.
- `feat` commits → next **minor** release.
- `BREAKING CHANGE:` footers or `!` markers → next **major** release.

> **Tip:** Prefer one commit (or squash-merge result) that clearly communicates the highest-severity change so the version bump is unambiguous.

---

## Issue Reporting

When reporting issues, please use the provided templates and include:

1. A clear, descriptive title.
2. Steps to reproduce the issue.
3. Expected behavior.
4. Actual behavior.
5. Environment details (OS, .NET version, etc.).
6. Any relevant logs or screenshots.

---

## Architecture

Nalix is a **layered package stack**. Each package depends only on lower levels — never introduce a circular reference or skip a level.

| Level | Package | Responsibility |
| :--- | :--- | :--- |
| 0 | **Nalix.Abstractions** | Contracts, enums, shared primitives (zero deps; packs analyzers). |
| 1 | **Nalix.Environment** | Low-level IO, buffer leasing, configuration loading. |
| 2 | **Nalix.Codec** | Framing, cryptography, serialization. |
| 2 | **Nalix.Framework** | Identity, DI, task orchestration. |
| 3 | **Nalix.Runtime** | Packet dispatch, middleware pipelines, throttling. |
| 3 | **Nalix.Network** | TCP/UDP transport, connection & session management. |
| 3 | **Nalix.SDK** | Client-side sessions and request/response flows. |
| 4 | **Nalix.Hosting** | Microsoft-style host & builder APIs. |

### Invariants

- **Nullable** enabled everywhere — never disable.
- Prefer `sealed` classes and `readonly struct`.
- **Hot paths are zero-allocation** — use `Span<T>`, pooled buffers, no LINQ.
- Never invent crypto — reuse primitives in `Nalix.Codec.Security`.
- Do not add NuGet dependencies unless explicitly requested.

See [`AGENTS.md`](AGENTS.md) for the full dependency graph and per-package rules.

---

## Community

Join the conversation:

- [GitHub Discussions](https://github.com/ppn-systems/Nalix/discussions)
- [GitHub Issues](https://github.com/ppn-systems/Nalix/issues)

---

<p align="center">
  ❤️ Thank you for contributing to Nalix!
</p>
