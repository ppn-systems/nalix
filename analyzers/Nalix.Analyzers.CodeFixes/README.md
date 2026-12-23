# Nalix.Analyzers.CodeFixes

> Roslyn-backed automated IDE quick-fixes for Nalix high-performance coding standards.

**Nalix.Analyzers.CodeFixes** works in tandem with `Nalix.Analyzers` to provide seamless, one-click IDE quick-fixes for Nalix's serialization, resource pooling, and networking patterns. It automates compliance with high-performance C# coding rules directly within Visual Studio, Rider, and VS Code.

## Key Code Fix Providers

| Code Fix Provider | Diagnostic ID | Automated Quick-Fix Action |
| :--- | :--- | :--- |
| **`PacketOpcodeCodeFixProvider`** | `NALIX002` | Adds `[PacketOpcode(...)]` to the handler with the next free opcode. |
| **`HandlerPermissionCodeFixProvider`** | `NALIX111` | Adds `[PacketPermission(PermissionLevel.USER)]` to a handler that has none; adjust the level if the handler needs a different one. |
| **`PacketHandlerCodeFixProvider`** | `NALIX008` | Adds `[PacketHandler]` to the registered type when it is declared in the same file. |
| **`PacketRegistryDeserializerCodeFixProvider`** | `NALIX009` | Adds a static `Deserialize(ReadOnlySpan<byte>)` method to the packet type. It does not add `IPacketDeserializer<T>`. |
| **`PacketSelfTypeCodeFixProvider`** | `NALIX010`, `NALIX011` | Changes the type argument of `PacketBase<TSelf>` or `IPacketDeserializer<T>` to the containing type. |
| **`PacketDeserializeCodeFixProvider`** | `NALIX012`, `NALIX052` | Adds a static `Deserialize(ReadOnlySpan<byte>)`; for `NALIX052` the body throws `NotImplementedException`. |
| **`SerializeOrderMissingCodeFixProvider`** | `NALIX013` | Adds `[SerializeOrder(next)]` or `[SerializeIgnore]` to the property or field. |
| **`DuplicateSerializeOrderCodeFixProvider`** | `NALIX014` | Assigns the next available `SerializeOrder` value to the duplicate. |
| **`SerializationConflictCodeFixProvider`** | `NALIX015` | Removes `[SerializeOrder]` from a member that also has `[SerializeIgnore]`. |
| **`ResetForPoolCodeFixProvider`** | `NALIX020` | Adds a `base.ResetForPool()` call to the override. |
| **`ConfigurationIgnoreCodeFixProvider`** | `NALIX023`, `NALIX024` | Adds `[ConfiguredIgnore]` to the property; for `NALIX024` it can also make the setter public. |
| **`MiddlewareCodeFixProvider`** | `NALIX030`, `NALIX032` | Adds `[MiddlewareOrder(0)]` (`NALIX030`) or removes `AlwaysExecute = true` (`NALIX032`). |
| **`DispatchLoopCountCodeFixProvider`** | `NALIX047` | Clamps the dispatch loop count to the range 1 to 64. |
| **`RedundantPacketCastCodeFixProvider`** | `NALIX055` | Removes the redundant cast on `context.Packet`. |
| **`NullMiddlewareCodeFixProvider`** | `NALIX056` | Removes the `WithMiddleware(null)` registration. |
| **`RequestOptionsConsistencyCodeFixProvider`** | `NALIX057` | Sets `RetryCount` to 0. |
| **`GenericPacketHandlerCodeFixProvider`** | `NALIX058` | Removes `[PacketOpcode]` from the generic method. |

The rules themselves are described in the [Nalix diagnostics reference](https://github.com/ppn-systems/nalix/blob/master/docs/analyzers/diagnostics.md).

## Key Namespaces

| Namespace | Purpose | Key Types |
| :--- | :--- | :--- |
| `Nalix.Analyzers.CodeFixes` | Root namespace containing Roslyn-based `CodeFixProvider` classes implementing C# syntax refactoring | `SerializeOrderMissingCodeFixProvider`, `DuplicateSerializeOrderCodeFixProvider`, `ResetForPoolCodeFixProvider` |

## Installation

This package is installed as a development dependency. It executes entirely within the compiler or IDE process and does not add any overhead to production compilation:

```bash
dotnet add package Nalix.Analyzers.CodeFixes
```

## How It Works

When a diagnostic is raised by `Nalix.Analyzers`, the corresponding provider in `Nalix.Analyzers.CodeFixes` registers a C# `CodeAction`. When selected by a developer, the provider:
1. Parses the syntax tree to locate the target node (e.g., class, property, or attribute list).
2. Performs syntax tree manipulation via a `DocumentEditor` (e.g., inserting attributes, adding numeric literals, or generating new methods).
3. Generates a new `Document` containing the refactored, formatted source code, ensuring instant compliance with Nalix standards.

## IDE Integration Guidelines

- **Batch Fix Support:** Most providers implement `WellKnownFixAllProviders.BatchFixer` allowing you to apply corrections solution-wide (e.g., automatically adding missing serialization orders to all properties across 50+ classes in one click).
- **Code Formatting:** The code fix generation matches the project's formatting rules (spacing, naming conventions, and brackets) to maintain a cohesive codebase.
