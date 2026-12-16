# Nalix Project Governance

Nalix is an open-source project hosted under the `ppn-systems` GitHub organization and licensed under the [Apache License, Version 2.0](LICENSE). This document defines project roles, responsibilities, and how technical and operational decisions are made.

## Governance Model

Nalix follows a **meritocratic, consensus-seeking** governance model:

- Day-to-day maintenance and reviews are handled openly in pull requests and issues.
- Major architectural changes, wire-protocol changes, and breaking public API changes are discussed publicly before implementation.
- **Current state:** `@phcnguyen` currently serves as Project Lead, Maintainer, Security Maintainer, and Release Manager while the project grows its contributor base. As additional co-maintainers are onboarded, responsibilities are distributed across the roles below.

---

## Roles and Responsibilities

| Role | Current Assignment | Scope & Authority |
| :--- | :--- | :--- |
| **Project Lead** | `@phcnguyen` | Overall project direction, final tie-breaker on technical/governance disputes, repository and organization administration, and appointing/retiring maintainers. |
| **Maintainer** | `@phcnguyen` | Reviews and merges pull requests, triages issues, enforces coding/AOT/architecture standards ([`AGENTS.md`](AGENTS.md), [`CONTRIBUTING.md`](CONTRIBUTING.md)), and maintains CI health. |
| **Security Maintainer** | `@phcnguyen` | Triages private [GitHub Security Advisories](https://github.com/ppn-systems/Nalix/security), coordinates patches and CVE disclosures per [`SECURITY.md`](SECURITY.md), and reviews security-critical paths in [`.github/CODEOWNERS`](.github/CODEOWNERS) (`src/Nalix.Codec/Security/`, handshake/session handlers, CI workflows, build props). |
| **Release Manager** | `@phcnguyen` | Approves `production` environment deployments, tags `v*` releases, verifies SLSA provenance / SPDX SBOM / Cosign attestations, and oversees NuGet.org and extension releases (`.github/workflows/nuget.yml`, `.github/workflows/release-extensions.yml`). |
| **Contributor** | Open to anyone | Submits issues, documentation, tests, or pull requests under the DCO and Apache-2.0 terms in [`CONTRIBUTING.md`](CONTRIBUTING.md) and [`CODE_OF_CONDUCT.md`](CODE_OF_CONDUCT.md). |

### Security Requirements for Privileged Roles

All **Maintainer**, **Security Maintainer**, **Release Manager**, and **Project Lead** accounts must have hardware-backed or app-based **two-factor authentication (2FA)** enabled on GitHub and NuGet.org.

---

## Decision-Making Process

1. **Routine Changes (bug fixes, tests, docs, non-breaking improvements):**
   - Handled via pull request using **lazy consensus**: once required CI checks (`CI OK`) pass and at least one uninvolved Maintainer (or CODEOWNER for protected paths) approves without unresolved objections, the PR may be merged into `master`.
2. **Architectural, Wire-Protocol, or Breaking Public API Changes:**
   - Must be proposed first via a [GitHub Discussion](https://github.com/ppn-systems/Nalix/discussions) or design issue describing the motivation, layer impact (`Level 0`–`Level 4` DAG), wire/serialization compatibility, and AOT/allocation impact.
   - Consensus among active Maintainers is sought; if consensus cannot be reached after open discussion, the **Project Lead** makes the final decision.
3. **Security Advisories & Emergency Fixes:**
   - Handled privately by **Security Maintainers** (and invited subject-matter experts on a need-to-know basis) following the disclosure timeline in [`SECURITY.md`](SECURITY.md).
   - Security fixes bypass public RFC discussion until an advisory and patched release are ready.
4. **Releases:**
   - Managed by the **Release Manager** via protected `v*` tags and `production` environment approvals on GitHub Actions.

---

## Role Changes & Emeritus Status

- **Becoming a Maintainer / Security Maintainer / Release Manager:**
  - Contributors who demonstrate sustained, high-quality contributions, sound architectural judgment, and adherence to Nalix's quality and security standards may be nominated by an existing Maintainer or the Project Lead.
  - Appointments require approval from the **Project Lead** (and existing **Security Maintainers** for security roles).
- **Stepping Down & Emeritus Status:**
  - Any role holder may step down voluntarily at any time. Former role holders are recognized as **Emeritus** and have privileged repository/environment access promptly revoked (least privilege).
- **Inactivity:**
  - Extended inactivity and succession procedures are governed by [`CONTINUITY.md`](CONTINUITY.md).

---

## Amending Governance

Changes to this document require a pull request approved by the **Project Lead** (and consensus of active Maintainers when multiple maintainers are active), with a clear rationale in the PR description.
