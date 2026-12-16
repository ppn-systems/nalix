# Nalix Continuity & Succession Plan

This document describes how Nalix maintains operational continuity, protects critical release and security infrastructure, and handles maintainer absence or succession.

## Current Continuity Posture

- **Current bus factor:** `1` (`@phcnguyen` currently holds Project Lead, Maintainer, Security Maintainer, and Release Manager responsibilities).
- **Goal:** Onboard at least one additional **Maintainer** and **Release Manager** backup under `ppn-systems` so no single point of failure blocks security patches or releases.

---

## Built-In Technical & Supply-Chain Safeguards

Even while the maintainer team is small, Nalix's repository and release pipeline are designed so no local machine holds irreplaceable release state:

1. **Automated OIDC Publishing:** Core NuGet releases ([`.github/workflows/nuget.yml`](.github/workflows/nuget.yml)) use GitHub OIDC Trusted Publishing and the protected `production` environment rather than static personal machine credentials.
2. **Reproducible Builds & Provenance:** NuGet dependency resolution uses lock files (`packages.lock.json`), and every release attaches `.nupkg`, `.snupkg`, SPDX 2.2 SBOM, `SHA256SUMS.txt`, keyless Sigstore Cosign bundle, and SLSA build provenance to GitHub Releases.
3. **Branch & Tag Protection:** `master` requires passing `CI OK` checks, and `v*` release tags are protected against deletion or force-overwrites.
4. **Self-Contained Documentation & Specs:** Architecture invariants, dependency DAG, coding rules, threat model, and wire/handshake specifications are versioned in-repo ([`AGENTS.md`](AGENTS.md), [`docs/security/THREAT_MODEL.md`](docs/security/THREAT_MODEL.md), [`docs/security/HANDSHAKE_PROTOCOL.md`](docs/security/HANDSHAKE_PROTOCOL.md)).

---

## Critical Asset & Access Inventory

| Asset | Purpose | Current Steward | Continuity / Recovery Notes |
| :--- | :--- | :--- | :--- |
| `ppn-systems` GitHub Organization & `nalix` repo | Source code, CI/CD, Releases, Security Advisories | `@phcnguyen` | Organization Owner role required to add/remove Maintainers and approve `production` environment changes. |
| GitHub `production` Environment | Gate for `.github/workflows/nuget.yml` | `@phcnguyen` | Configured with required reviewer approval and `master` / `v*` branch/tag deployment policy. |
| NuGet.org Package Ownership (`Nalix.*`) | Package registry & Trusted Publishing policy | `@phcnguyen` | Managed under the NuGet.org account/organization linked to OIDC Trusted Publishing. |
| Documentation site (`docs.ppnsys.com`) | Public documentation hosting | `@phcnguyen` | Built from repository docs; source content lives in git. |

---

## Planned Absence, Inactivity, and Succession

### 1. Planned Absence
- Before an extended planned absence (> 14 days), active Maintainers/Release Managers should post a notice in [GitHub Discussions](https://github.com/ppn-systems/Nalix/discussions) and, when co-maintainers exist, designate an acting reviewer/release backup.

### 2. Inactivity & Access Hygiene
- **90 days of inactivity** on the repository or security advisories: remaining active Maintainers (or Project Lead) attempt contact via registered channels.
- **180 days without response:** the inactive account is moved to **Emeritus** status per [`GOVERNANCE.md`](GOVERNANCE.md), and privileged permissions (repository write/admin, `production` environment reviewer, NuGet ownership, CODEOWNERS) are revoked/rotated.

### 3. Unplanned Unavailability of the Project Lead
- If co-owners/maintainers exist in `ppn-systems`, they coordinate to appoint an interim **Project Lead** and rotate `production` environment reviewers and NuGet ownership.
- **Community Fork Guarantee:** Because Nalix is licensed under the permissive [Apache License, Version 2.0](LICENSE) with complete build, test, and protocol specifications in git, if no active `ppn-systems` owner remains reachable after 180 days, any community member may fork the repository, publish under a distinct package/namespace identity, and continue maintenance without legal restriction.

---

## Review Cadence

This continuity plan and the [Governance](GOVERNANCE.md) role table are reviewed at least **annually** or whenever a Maintainer, Security Maintainer, or Release Manager is added or retired.
