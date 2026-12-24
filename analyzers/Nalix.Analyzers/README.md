# Nalix.Analyzers

> Roslyn-based static code analyzer enforcing high-performance coding standards, serialization correctness, and resource safety in Nalix projects.

**Nalix.Analyzers** is the developer guardrail of the Nalix networking framework. It provides real-time feedback in your IDE and during CI/CD to identify API pitfalls, enforce allocation-free code paths, and guarantee binary serialization correctness.

## Key Features

| Feature | Description | Key Target |
| :--- | :--- | :--- |
| ⚡ **Performance Auditing** | Identifies heap allocations (`new` keywords) and boxing in performance-critical message routing pathways. | Hot Path Methods |
| 📦 **Serialization Safety** | Enforces `SerializeOrder` uniqueness, explicit layout boundaries, and header region integrity. | [SerializePackable] Types |
| 🛡️ **Opcode Integrity** | Prevents duplicate routing opcodes globally or locally and flags system-reserved opcode range usage. | [PacketHandler] Handlers |
| 💧 **Resource Leak Prevention** | Tracks the lifecycle of pooled `IBufferLease` leases to prevent memory leakage or double disposals. | IBufferLease variables |

---

## Diagnostic Rules

Every rule, with its severity, when it is reported and how to fix it, is described in the [Nalix diagnostics reference](https://github.com/ppn-systems/nalix/blob/master/docs/analyzers/diagnostics.md). The same reference lists the removed IDs. Each diagnostic's help link in the IDE opens its entry there.

| Area | Examples |
| :--- | :--- |
| Packet handlers, dispatch and middleware | duplicate or missing opcodes, unsupported handler signatures, missing `[PacketPermission]` |
| Packets and serialization | `SerializeOrder` and `SerializeHeader` mistakes, `Deserialize` signatures, duplicate `StaticOpCode` |
| Pooling and leases | `IBufferLease` leaks, double release and use after release, members that `ResetForPool()` misses |
| Client SDK and configuration | `[RpcService]` shapes, request retry options, configuration property binding |
| Nalix core assemblies only | cryptography, reflection, exception filtering and allocation rules |

---

## Key Namespaces

| Namespace | Purpose | Key Types |
| :--- | :--- | :--- |
| `Nalix.Analyzers` | Root namespace containing Roslyn diagnostic analyzers analyzing syntax nodes and semantic models | `NalixUsageAnalyzer` |
| `Nalix.Analyzers.Diagnostics` | Definitions and rule metadata for all compiler and IDE diagnostic codes | `DiagnosticDescriptors` |

## Installation

This package is installed as a development dependency. It executes within the compiler and IDE process and does not add runtime assembly weight:

```bash
dotnet add package Nalix.Analyzers
```

The analyzer will automatically provide real-time suggestions in Visual Studio, Rider, and VS Code. Most diagnostics include automated **Quick Fixes** provided by `Nalix.Analyzers.CodeFixes`.

## IDE Diagnostics and Warnings

- **Real-Time Analysis:** Suggestions and error squiggles appear live as you type.
- **CI/CD Integration:** Warnings and errors are captured during compilation (`dotnet build`), ensuring that high-performance standards are enforced during continuous integration before code is merged.
