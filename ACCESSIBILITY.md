# Accessibility Policy

Nalix is committed to making its documentation, developer tooling, APIs, and sample applications accessible and usable for all developers, including people using screen readers, keyboard-only navigation, magnification, and other assistive technologies.

---

## Scope & Targets

Nalix is primarily a headless binary networking framework and SDK for .NET, rather than a UI component library. Our accessibility efforts focus on every developer- and user-facing surface in the ecosystem:

| Surface | Target & Practices |
| :--- | :--- |
| **Documentation & Markdown** | Repository guides (`README.md`, `CONTRIBUTING.md`, package docs) and the [official documentation site](https://docs.ppnsys.com/en-us/) target **WCAG 2.2 Level AA** with logical heading hierarchies, descriptive link text, text alternatives for images, and Markdown tables instead of image-only charts. |
| **Public APIs & XML Docs** | All shipped packages enable XML documentation generation (`GenerateDocumentationFile`) and require XML comments on public APIs so IDE tooltips, symbol browsers, and screen readers receive clear type and parameter descriptions. |
| **Roslyn Analyzers & Code Fixes** | Diagnostics and code fixes in `Nalix.Analyzers` expose stable diagnostic IDs, plain-language messages explaining both the problem and the fix, and keyboard-operable IDE Quick Actions across Visual Studio, VS Code, and JetBrains Rider. |
| **Diagnostics & Console Output** | Exceptions, `DiagnosticLog` events, and console samples communicate severity and connection state through explicit text labels and structured fields — never through color alone. |
| **Web & Interactive Samples** | Browser-based samples such as [`samples/BlazorWasm`](samples/BlazorWasm) aim for semantic HTML controls, keyboard operability, and text-based status and error updates. |

---

## Contributor Guidelines

When contributing code, analyzers, samples, or documentation to Nalix, please keep the following practices in mind:

### Documentation & Diagrams

- Use sequential heading levels (`#`, `##`, `###`) without skipping levels.
- Provide meaningful `alt` text for images, SVG banners, and screenshots.
- Prefer plain-text code blocks, Mermaid diagrams, or Markdown tables for architecture and benchmark data so assistive technologies can read them directly.
- Write descriptive link labels (for example, *"see the [Security Policy](SECURITY.md)"* instead of *"click here"*).

### APIs, Diagnostics & Terminal Output

- Document all new or modified public APIs with concise `<summary>`, `<param>`, `<returns>`, and `<exception>` XML tags.
- Write analyzer diagnostic titles and message formats in direct, unambiguous language without relying on visual formatting cues.
- Do not rely solely on ANSI colors, emojis, or symbols to indicate success, warnings, or errors in logs and sample CLI output.

### Sample Applications

- Prefer native HTML elements (`<button>`, `<input>`, `<label>`, `<section>`) over custom non-semantic elements in web samples.
- Associate form inputs with accessible labels and ensure interactive flows work end-to-end with a keyboard (`Tab`, `Shift+Tab`, `Enter`, `Space`).
- Surface connection state changes and errors as readable DOM text so screen readers and browser tools can perceive them.

---

## Known Limitations

- **Sample UIs:** Interactive samples (such as `samples/BlazorWasm`) are intentionally minimal reference implementations focused on transport and session wiring rather than production UI templates; accessibility improvements to samples are always welcome.
- **Third-Party Platforms:** Code hosting, package distribution, and external documentation infrastructure (such as GitHub and NuGet.org) are governed by their respective platforms' accessibility conformance.

---

## Reporting Accessibility Barriers

If you encounter an accessibility barrier in Nalix documentation, IDE diagnostics, packages, or sample applications, please let us know:

1. **Public Issue:** Open an issue on [GitHub Issues](https://github.com/ppn-systems/Nalix/issues/new/choose) describing the barrier.
2. **Discussion / Questions:** Start a thread in [GitHub Discussions](https://github.com/ppn-systems/Nalix/discussions) for general accessibility feedback or suggestions.
3. **Private Report:** If reporting requires sharing sensitive assistive-technology configurations or personal context you prefer not to post publicly, you may submit a private report via [GitHub Security Advisories](https://github.com/ppn-systems/Nalix/security/advisories/new).

To help us reproduce and resolve the issue quickly, please include where applicable:

- The affected file, documentation URL, package, or diagnostic ID.
- Your operating system, IDE, terminal, or browser version.
- Any assistive technology used (for example, NVDA, JAWS, VoiceOver, Narrator, or keyboard-only navigation).
- What happened versus what you expected.

| Step | Action | Timeline |
| :---: | :--- | :--- |
| 1 | Report acknowledged by maintainers. | Within **48 hours**. |
| 2 | Barrier triaged and reproduced. | — |
| 3 | Fix or accessible workaround tracked to resolution. | — |
