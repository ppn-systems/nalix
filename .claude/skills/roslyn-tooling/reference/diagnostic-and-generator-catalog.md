# Generator & Diagnostic Catalog

Reference map for `analyzers/` and `tests/Nalix.Analyzers.Tests`.

## The 7 Incremental Source Generators (`analyzers/Nalix.Analyzers.Generators/`)

| Generator | Trigger | Emits |
| :--- | :--- | :--- |
| `SerializeFormatterGenerator` | Non-abstract, non-static type with `[GenerateFormatter]` | `IFormatter<T>` (and `IFillableFormatter<T>` when poolable/fillable) plus nested enum/tuple/collection/dictionary/nullable/closed-generic formatters |
| `PacketRegistryGenerator` | `PacketBase<TSelf>` subclass with `[Packet]` | Compile-time opcode registration hooks + duplicate `StaticOpCode` diagnostic (`NALIX068`) |
| `PacketSchemaGenerator` | `partial` `PacketBase<TSelf>` subclass | `Length` (or `Size` for `IFixedSizeSerializable`) and default `ResetForPool()` |
| `PacketHandlerGenerator` | Class with `[PacketHandler]` | AOT-safe handler descriptors and `[Inject]` wiring without runtime reflection |
| `ConfigurationGenerator` | `ConfigurationLoader` subclasses / `ConfigurationManager` bindings | Reflection-free INI property binders and validation metadata |
| `InstanceGenerator` | Types with `[Injectable]` or inheriting `SingletonBase<T>` | AOT-safe `SingletonActivatorCache` factory registrations for `InstanceManager` |
| `RpcClientGenerator` | Interface with `[RpcService]` | Strongly typed AOT client implementation backed by `RequestAsync` / `StreamAsync` |

Generated files emit under `build/obj/<Project>/<Configuration>/<TFM>/generated/Nalix.Analyzers.Generators/...` (`EmitCompilerGeneratedFiles=true`). Run `dotnet build --no-incremental` after changing generator trigger conditions so stale `.g.cs` files are cleared.

## `NALIXxxx` Diagnostic Map (`DiagnosticDescriptors.cs` & `GeneratorDiagnosticDescriptors.cs`)

- **`NALIX001–NALIX038`:** Handler/controller attributes, packet inheritance/CRTP, serialization layout (`NALIX014` duplicate `[SerializeOrder]`), configuration, `RequestOptions` values and middleware.
- **`NALIX039`, `NALIX108–NALIX110`, `NALIX119`:** `IBufferLease` leak and `[Borrowed]` ownership CFG analysis (`NALIX108/109/110/119` = build errors).
- **`NALIX040–NALIX058`, `NALIX071–NALIX078`:** Hosting, handler and packet checks, crypto/logging/pooling/AOT rules.
- **`NALIX059–NALIX069`:** Source generator diagnostics, including duplicate `StaticOpCode` (`NALIX068`).
- **`NALIX100–NALIX105`:** `[RpcService]` shapes, `[Inject]` fields and unresolved required symbols.
- **`NALIX054` (`Rules/PacketHandlerRules.cs`):** Two concrete `[PacketHandler]` types of one namespace share a name. A `name` equal to the attribute's default (`None`) is no name; unnamed handlers are keyed by type (arity included).
- **`NALIX103` (`Rules/RpcServiceRules.cs`):** A non-generic interface without `[RpcService]` with at least one declared `RpcCall<T>`/`RpcStream<T>` method, only when adding the attribute gives a client that compiles: nameable from another file, all members (inherited too) non-static methods that pass `NALIX100`/`101`, no ref return or `out`, valid `Task<T>` response and predicate types, no two with one generator signature key. Keep in step with `RpcClientGenerator`; in doubt, stay silent. Silent without the SDK types.
- **`NALIX106`:** Two `[Packet]` types declare the same `StaticOpCode`.
- **`NALIX107`, `NALIX120`, `NALIX121`:** `ResetForPool()` completeness on `PacketBase<T>` (`107`) and all `IPoolable` types (`120`), plus post-`Return` use (`121`).
- **`NALIX111–NALIX114` (`Rules/HandlerPolicyRules.cs`):** Missing `[PacketPermission]`, invalid `[PacketRateLimit]`/`[PacketTimeout]`, or policy attribute without matching middleware.
- **`NALIX115–NALIX116` (`Rules/RequestOptionsRules.cs`, `Rules/SubscriptionRules.cs`):** Retrying a packet without `[PacketIdempotent]`; discarding `On`/`OnExact`/`SubscribeTemp` `IDisposable`.
- **`NALIX122` (`Rules/SubscriptionRules.cs`):** A subscription callback blocks on a request (`.Result`/`.Wait`/`GetResult` on a wait for the peer).
- **`NALIX123` (`Rules/MiddlewareNextRules.cs`, `Rules/NextCallFlow.cs`):** `IPacketMiddleware<T>.InvokeAsync` calls `next` more than once.
- **`NALIX117` (`Rules/SecretComparisonRules.cs`):** Non-constant-time `SequenceEqual` on secret-named byte data.
- **`NALIX118` (`Rules/ConfigurationValidationRules.cs`):** Validation attributes mismatched to `ConfigurationLoader` property types.

## `Nalix.Analyzers.Tests` Harness Gotcha

- The analyzer test compilation references the full trusted-platform assembly list, **which includes the real compiled `Nalix.Abstractions` assembly**.
- If a test defines a local stub for a Nalix attribute/interface, the stub shadows the real type; any Nalix type **not** stubbed in that test source still resolves to the real `Nalix.Abstractions` symbol!
- Therefore, adding a new analyzer rule keyed on a real `Nalix.Abstractions` attribute (for example `[PacketPermission]`) will also fire inside older test fixtures whose minimal handler snippets omitted that attribute — either isolate new-rule stubs (`PolicyTestSources`) or update affected fixtures deliberately.
- Info-level diagnostics do not print to standard `dotnet build` console output; pass `-p:ErrorLog=out.sarif` when inspecting `DiagnosticSeverity.Info` rules from CLI builds.
- **Full reference and removed IDs (007, 009, 018, 019, 025, 026, 029, 031, 043, 053):** `docs/analyzers/diagnostics.md`.
