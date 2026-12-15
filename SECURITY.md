# Security Policy

## Supported Versions

Security patches and fixes are provided for the two most recent active branches:

| Branch | Status |
| :--- | :--- |
| `master` | ✅ Latest stable — actively maintained. |

> Older versions will **not** receive security updates. Users are strongly encouraged to upgrade to the latest stable release.

---

## Reporting a Vulnerability

If you discover a potential security vulnerability, **do not open a public issue**.

Instead, report it privately through **GitHub Security Advisories** — use the **Security** tab in the [repository header](https://github.com/ppn-systems/Nalix/security) to create a private advisory.

For more information about private vulnerability reporting, see [GitHub's documentation](https://docs.github.com/en/code-security/security-advisories/guidance-on-reporting-and-writing-information-about-vulnerabilities/privately-reporting-a-security-vulnerability).

---

## Disclosure Process

| Step | Action | Timeline |
| :---: | :--- | :--- |
| 1 | Report acknowledged. | Within **48 hours**. |
| 2 | Issue reviewed and validated by maintainers. | — |
| 3 | Patch prepared on a private branch. | — |
| 4 | Fix released publicly; **CVE ID** assigned if applicable. | — |
| 5 | Reporter credited (unless anonymity requested). | — |

---

## Security Best Practices

When using Nalix packages in production:

- Always use the **latest version** of each `Nalix.*` NuGet package.
- Do **not** disable integrity checks or modify package binaries.
- Validate all inputs and enforce encryption when using networking or cryptographic APIs.
- Review the [official documentation](https://docs.ppnsys.com/en-us/) for recommended security configurations.

---

## Security Architecture & Specifications

- **[Threat Model](docs/security/THREAT_MODEL.md)** — Assets, trust boundaries, STRIDE mitigations, known limitations (including TOFU vs. pinned server keys), and CI/CD supply-chain controls.
- **[Handshake & Wire Security Protocol](docs/security/HANDSHAKE_PROTOCOL.md)** — Normative specification of the X25519 (`EE + SE`) handshake, HKDF-Keccak256 key schedule, AEAD envelope format, PoW gate, rekeying, session resumption, and NDP v1 datagram key derivation.

---

## Package Integrity & Release Verification

> **Note:** Strong-naming (`.snk`) on shipped `.NET` assemblies provides assembly identity only and is **not** a cryptographic security signature.

Every official release published by [`.github/workflows/nuget.yml`](.github/workflows/nuget.yml) includes:
- **SLSA Build Provenance** and **SPDX SBOM** GitHub Artifact Attestations (backed by Sigstore).
- **SPDX** (`*.spdx.json`) and **CycloneDX** (`*.cdx.json`) Software Bill of Materials, `SHA256SUMS.txt`, and a keyless Sigstore Cosign bundle (`SHA256SUMS.txt.sigstore.json`) attached to the GitHub Release.
- Optional **NuGet Authenticode author signing** (`dotnet nuget sign`), which activates automatically when `NUGET_SIGNING_CERT` and `NUGET_SIGNING_CERT_PASSWORD` are configured in the `production` environment.

### Verify a NuGet Package Attestation

```bash
gh attestation verify Nalix.Network.<version>.nupkg --owner ppn-systems
```

### Verify Release Checksums with Cosign

```bash
cosign verify-blob SHA256SUMS.txt \
  --bundle SHA256SUMS.txt.sigstore.json \
  --certificate-identity-regexp "^https://github\.com/ppn-systems/nalix/\.github/workflows/nuget\.yml@" \
  --certificate-oidc-issuer "https://token.actions.githubusercontent.com"
```

---

## Contact

For questions about this policy or secure usage of Nalix libraries, open a [private security advisory](https://github.com/ppn-systems/Nalix/security) or start a [GitHub Discussion](https://github.com/ppn-systems/Nalix/discussions).
