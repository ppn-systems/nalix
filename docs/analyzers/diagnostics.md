# Nalix diagnostics reference

Every `NALIXxxxx` diagnostic reported by `Nalix.Analyzers` and by the source generators in `Nalix.Analyzers.Generators`.

The severity listed for each rule is its default. This repository's `.editorconfig` changes some of them for its own builds: `dotnet_analyzer_diagnostic.severity = warning` reports every `Nalix.Analyzers` rule without an entry of its own as a warning (this raises the `Info` rules and lowers NALIX075, NALIX100, NALIX101, NALIX102, NALIX104 and NALIX106 from `Error`), and NALIX076, NALIX108, NALIX109, NALIX110 and NALIX119 are set to `error`. The source generator diagnostics keep their defaults.

"Nalix core assemblies" are Abstractions, Codec, Environment, Framework, Network, Runtime, SDK, Observability, Observability.Extensions and Hosting.

`Nalix.Analyzers` rules that check a type as a whole skip abstract classes, so members of an abstract base class are checked only where an entry says inherited members are included.

## Diagnostics

### NALIX001

Title: `Packet controller contains duplicate PacketOpcode` · Severity: `Warning` · Category: `Usage`

Reported when two public or internal methods of one `[PacketHandler]` class declare the same `[PacketOpcode]` value. An opcode selects one handler, so give each method its own value. For the same opcode in two classes see [NALIX036](#nalix036).

### NALIX002

Title: `Packet controller handler should declare PacketOpcode` · Severity: `Warning` · Category: `Usage`

Reported on a public or internal method of a `[PacketHandler]` type that has no `[PacketOpcode]` but looks like a handler: an ordinary, non-override method with one to three parameters whose first is an `IPacket` or a packet context. Without the attribute the method is never dispatched. The code fix **Add [PacketOpcode(...)]** suggests the next free opcode from `0x0100` among the handler classes of the namespace. If the method is not a handler, make it private.

### NALIX003

Title: `Packet controller handler has unsupported signature` · Severity: `Warning` · Category: `Usage`

Reported on a `[PacketOpcode]` method whose first parameter is not `IPacketContext<T>` or `PacketContext<T>`, or that has a further parameter which is not a reference type marked `[FromScope]`. The handler source generator cannot call such a method. Change the signature.

### NALIX004

Title: `PacketContext<T> does not match dispatch packet type` · Severity: `Warning` · Category: `Usage`

Looks only at parameters declared as the concrete `PacketContext<T>`, not `IPacketContext<T>`. It is reported when the same class also has an older handler that takes a packet directly and uses another type, and at `WithHandler<C>()` when a public handler's `T` is not exactly the dispatcher's packet type. Use the dispatcher's packet type, or register the class on a matching dispatcher.

### NALIX005

Title: `Registered controller handler packet type does not match dispatcher type` · Severity: `Warning` · Category: `Usage`

Reported at `WithHandler<C>()` when a public `[PacketOpcode]` method of `C` takes a packet as its first parameter and that packet type is not assignable to the dispatcher's packet type. Methods that take a packet context are not checked here. Change the parameter type or register the class on the matching dispatcher.

### NALIX006

Title: `Registered middleware type does not match dispatcher packet type` · Severity: `Warning` · Category: `Usage`

Reported at `WithMiddleware(...)` when the argument's type implements no `IPacketMiddleware<X>` to which the dispatcher's packet type can be assigned. Register middleware written for the dispatcher's packet type or one of its base types.

### NALIX008

Title: `Registered handler controller is missing PacketHandler` · Severity: `Warning` · Category: `Usage`

Reported when `PacketDispatchOptions.WithHandler<C>()` registers a class without `[PacketHandler]`. The code fix **Add [PacketHandler]** adds the attribute when `C` is declared in the same file.

### NALIX010

Title: `PacketBase<TSelf> should use the containing packet type` · Severity: `Warning` · Category: `Usage`

Reported on a non-abstract class whose direct base is `PacketBase<X>` with `X` other than the class itself. Indirect base classes are not checked. The base class uses `TSelf` to create and deserialize the packet. Use the containing type; the code fix **Fix PacketBase&lt;TSelf&gt; to use containing type** does this.

### NALIX011

Title: `IPacketDeserializer<T> should use the containing packet type` · Severity: `Warning` · Category: `Usage`

Reported when a type implements `IPacketDeserializer<X>`, directly or through a base, with `X` other than the type itself. The code fix **Fix IPacketDeserializer&lt;T&gt; to use containing type** applies when the interface is written in the type's own base list.

### NALIX012

Title: `PacketBase packet should expose static Deserialize` · Severity: `Warning` · Category: `Usage`

Reported on a type whose direct base is `PacketBase<Self>` when no `Deserialize(ReadOnlySpan<byte>)` returning the type is declared or inherited. The `PacketBase<TSelf>` shipped in `Nalix.Codec` already declares one, so with that library the rule is not reported in practice. The code fix **Add Deserialize(ReadOnlySpan&lt;byte&gt;)** adds a method that calls `PacketBase<T>.Deserialize`.

### NALIX013

Title: `Explicit serialization member should declare SerializeOrder` · Severity: `Warning` · Category: `Serialization`

Reported in a non-abstract `[SerializePackable(SerializeLayout.Explicit)]` type for each instance field or property, private and inherited ones included, that has none of `[SerializeHeader]`, `[SerializeOrder]` or `[SerializeIgnore]`. Indexers and computed properties (no setter or `init`, no backing field) are not reported. Decide whether the member is sent: the code fixes are **Add [SerializeOrder(next)]** and **Add [SerializeIgnore]**.

### NALIX014

Title: `SerializeOrder value is duplicated` · Severity: `Warning` · Category: `Serialization`

Reported when two members of a `[SerializePackable]` type, inherited members included, use the same `[SerializeOrder]` value. `[SerializeHeader]` values are not compared. The code fix **Assign next available SerializeOrder** renumbers the duplicate; with Fix All the first holder keeps its value.

### NALIX015

Title: `SerializeIgnore conflicts with SerializeOrder` · Severity: `Warning` · Category: `Serialization`

Reported on a member of a `[SerializePackable]` type that has both `[SerializeIgnore]` and `[SerializeOrder]`. The two ask for opposite things, so keep one. The code fix **Remove [SerializeOrder(...)]** keeps the member ignored. Inherited members are included.

### NALIX016

Title: `SerializeDynamicSize is unnecessary on fixed-size member` · Severity: `Info` · Category: `Serialization`

Reported when `[SerializeDynamicSize]` is on a member whose type is a value type, or a built-in type other than `string` and arrays. Such a member does not need the attribute. Remove it. Inherited members are included.

### NALIX017

Title: `Packet Deserialize signature is invalid` · Severity: `Warning` · Category: `Usage`

Reported on a type whose direct base is `PacketBase<Self>` when it declares `Deserialize` methods that take a `ReadOnlySpan<byte>` first, but none of them is `public static`, has that single parameter and returns the type. Fix the signature of the method.

### NALIX020

Title: `Packet ResetForPool should call base.ResetForPool` · Severity: `Warning` · Category: `Lifecycle`

Reported when a type derived from `PacketBase` overrides `ResetForPool()` without calling `base.ResetForPool()`. The base method resets the packet header; without the call the previous values stay on the pooled packet. The code fix **Add base.ResetForPool()** inserts the call as the first statement.

### NALIX021

Title: `SerializeOrder should not be negative` · Severity: `Warning` · Category: `Serialization`

Reported when a `[SerializeHeader]` or `[SerializeOrder]` value on a member of a `[SerializePackable]` type is negative. Use zero or a positive value. Inherited members are included.

### NALIX022

Title: `SerializeHeader(0) is reserved on PacketBase types` · Severity: `Warning` · Category: `Serialization`

Reported on `[SerializeHeader(0)]` on a member declared in a `[SerializePackable]` type derived from `PacketBase`. Header slot 0 is used by the packet internals. Use another slot.

### NALIX023

Title: `Configuration property type is not supported` · Severity: `Warning` · Category: `Configuration`

Reported on a public instance property with a public setter in a `ConfigurationLoader` subclass whose type the loader cannot bind. Bindable types are `char`, `string`, `bool`, the integer types, `float`, `double`, `decimal`, `DateTime`, `Guid`, `TimeSpan`, enums and nullable enums. Properties with `[ConfiguredIgnore]` are skipped. Change the type, or use the code fix **Add [ConfiguredIgnore]**. Properties declared on an abstract base class are not checked, neither there nor on a subclass.

### NALIX024

Title: `Configuration property is not bindable` · Severity: `Info` · Category: `Configuration`

Reported on a public property of a `ConfigurationLoader` subclass that has no setter, an `init` accessor, or a non-public setter, because the loader does not bind it. The code fixes are **Add [ConfiguredIgnore]** and, when the property has an accessor list, **Make setter public** (which turns `init` into `set`). Properties declared on an abstract base class are not checked, neither there nor on a subclass.

### NALIX027

Title: `RequestOptions RetryCount should not be negative` · Severity: `Warning` · Category: `SDK`

Reported when a negative constant is passed to `RequestOptions.WithRetry(...)`. An object initializer that sets `RetryCount` is not checked. The value is also rejected at run time. Pass zero or more.

### NALIX028

Title: `RequestOptions TimeoutMs should not be negative` · Severity: `Warning` · Category: `SDK`

Reported when a negative constant is passed to `RequestOptions.WithTimeout(...)`. An object initializer that sets `TimeoutMs` is not checked. The value is also rejected at run time. Pass zero or more; zero waits without a limit.

### NALIX030

Title: `Packet middleware should declare MiddlewareOrder` · Severity: `Info` · Category: `Middleware`

Reported on a non-abstract `IPacketMiddleware<T>` implementation when neither it nor a base class has `[MiddlewareOrder]`. Declare the order so the position in the pipeline is explicit. The code fix is **Add [MiddlewareOrder(0)]**; choose the value you need.

### NALIX032

Title: `Inbound middleware ignores AlwaysExecute` · Severity: `Info` · Category: `Middleware`

Reported on `[MiddlewareStage]` with the inbound stage and `AlwaysExecute = true`. Inbound middleware ignores `AlwaysExecute`, so the setting has no effect. The code fix **Remove AlwaysExecute = true** removes it.

### NALIX033

Title: `Registered middleware shares MiddlewareOrder with another middleware in the same chain` · Severity: `Info` · Category: `Middleware`

Reported when a `WithMiddleware` call registers middleware whose order equals that of one registered earlier in the same fluent chain. Registrations in separate statements are not compared. Give them different orders if their relative position matters.

### NALIX034

Title: `SerializeHeader conflicts with SerializeOrder` · Severity: `Warning` · Category: `Serialization`

Reported on a member of a `[SerializePackable]` type that has both `[SerializeHeader]` and `[SerializeOrder]`. A member is in the header or in the body, so keep one. Inherited members are included.

### NALIX035

Title: `PacketOpcode is in reserved range` · Severity: `Warning` · Category: `Usage`

Reported when a handler uses an opcode below `0x0100` and neither the method nor its type has `[ReservedOpcodePermitted]`. That range is kept for system packets. Choose an opcode from `0x0100` up.

### NALIX036

Title: `PacketOpcode is already used in a different controller` · Severity: `Warning` · Category: `Usage`

Reported when two `[PacketHandler]` classes **in the same namespace** use the same opcode. Classes in different namespaces are not compared, although the title does not say so. Change one of the opcodes.

### NALIX037

Title: `Potential allocation in hot path` · Severity: `Info` · Category: `Performance`

Reported in `[PacketOpcode]` methods and in `InvokeAsync` of `IPacketMiddleware<T>` types for allocations: `new` of a reference type, arrays, non-empty collection expressions, boxing, capturing lambdas, delegates made from instance methods, and LINQ. Not reported for `string`, exception, `StringBuilder` and `CancellationTokenSource` creation, zero-length arrays, constant `ReadOnlySpan` data, or code in `throw`, `catch`, attributes and `IsEnabled` branches. These paths run for every packet, so pool, cache or avoid the allocation.

### NALIX038

Title: `OpCode in documentation does not match attribute` · Severity: `Info` · Category: `Documentation`

Reported when the XML documentation of a `[PacketOpcode]` method mentions hexadecimal values of one to four digits (`0x...`) and none of them equals the opcode. Correct the comment or the attribute.

### NALIX039

Title: `Potential IBufferLease leak` · Severity: `Warning` · Category: `Usage`

Reported when a lease-typed local or owning parameter is certainly still owned where the method exits, or where its variable is overwritten. A lease that is stored, returned, passed by `ref`, to a delegate or to a generic parameter, captured by a lambda or retained counts as handed off, and parameters of methods that return `bool` are not tracked. A lease that is never released does not return its buffer to the pool. Dispose it, for example with `using`, or hand it off.

### NALIX040

Title: `NetworkApplicationBuilder should configure BufferPoolManager` · Severity: `Info` · Category: `Performance`

Reported at `Build()` on a `NetworkApplicationBuilder` when the whole configuration is visible and has no `UseBufferPoolManager(...)` call. Configure it if the default buffer pool does not suit the application.

The configuration is visible when the chain that ends in `Build()` is made of the builder's own methods and starts at `NetworkApplication.CreateBuilder()` or `new NetworkApplicationBuilder(...)`, directly or through a local that is assigned only by its declaration and is only used to call those methods. Calls in that declaration and in every chain that starts at the local count, including calls made under a condition. Nothing is reported otherwise, for example when the builder is a parameter, field or property, comes from another method, goes through an extension method such as `UseSessions()`, or when the local is reassigned, passed, returned, stored or captured by a lambda or local function.

### NALIX041

Title: `NetworkApplicationBuilder should configure ConnectionHub` · Severity: `Info` · Category: `Usage`

Reported at `Build()` on a `NetworkApplicationBuilder` when the whole configuration is visible (see [NALIX040](#nalix040)) and has no `UseConnectionHub(...)` call. Configure it if the default hub does not suit the application.

### NALIX042

Title: `NetworkApplicationBuilder handler type is not constructible` · Severity: `Warning` · Category: `Usage`

Reported at `MapHandlers<T>()` when `T` is not a class, is abstract, or is a type parameter. Constructors are not examined, so a concrete class without a usable constructor passes. Map a concrete class.

### NALIX044

Title: `NetworkApplicationBuilder should configure a listener` · Severity: `Info` · Category: `Usage`

Reported at `Build()` on a `NetworkApplicationBuilder` when the whole configuration is visible (see [NALIX040](#nalix040)) and has no `MapTcp`, `MapWebSocket` or `AddListener` call, nor an obsolete `ListenTcp` or `ListenWebSocket` call. Map a listener.

### NALIX045

Title: `NetworkApplicationBuilder should configure a stream listener with datagram bindings` · Severity: `Info` · Category: `Usage`

Reported at `Build()` when the whole configuration is visible (see [NALIX040](#nalix040)) and has a `MapDatagram` call but none of the listener calls of [NALIX044](#nalix044). Datagram sessions get their ticket over a stream session, so map a stream listener too.

### NALIX046

Title: `SerializeOrder gap is unusually large` · Severity: `Info` · Category: `Serialization`

Reported when two consecutive `[SerializeOrder]` values of a `[SerializePackable]` type differ by 128 or more. It is skipped while the type has duplicate values. A large gap is often a typing mistake; renumber the members if so. Inherited members are included.

### NALIX047

Title: `Dispatch loop count is out of supported range` · Severity: `Warning` · Category: `Usage`

Reported when `WithDispatchLoopCount` receives a constant outside 1 to 64. The code fix **Clamp dispatch loop count to supported range** replaces it with 1 or 64.

### NALIX048

Title: `Packet controller handler return type is unsupported` · Severity: `Warning` · Category: `Usage`

Reported on an opcode method whose return type is not `void`, `Task`, `ValueTask`, `IPacket`, `byte[]`, `Memory<byte>`, `ReadOnlyMemory<byte>`, a `Task` or `ValueTask` of one of these, or `IAsyncEnumerable<IPacket>`. Return one of the supported types.

### NALIX050

Title: `PacketOpcode is declared on a non-controller type` · Severity: `Info` · Category: `Usage`

Reported on a `[PacketOpcode]` method in a type without `[PacketHandler]`, where the attribute has no effect. Add `[PacketHandler]` to the type or remove the attribute.

### NALIX051

Title: `IFixedSizeSerializable type contains dynamic serialization member` · Severity: `Warning` · Category: `Serialization`

Reported on a type implementing `IFixedSizeSerializable` for each member it declares, public, internal or attributed and not ignored, whose size is not fixed: a `string`, an array, an `IPacket`, a nullable value type, or another type that is neither unmanaged nor fixed-size. The declared size would then be wrong. Use fixed-size members or do not implement the interface.

### NALIX052

Title: `Packet Deserialize overload should include ReadOnlySpan<byte>` · Severity: `Warning` · Category: `Usage`

Reported on a packet type that has `public static Deserialize` methods, inherited ones included, but none that takes a `ReadOnlySpan<byte>` and returns the type itself. The code fix **Add Deserialize(ReadOnlySpan&lt;byte&gt;)** adds an overload that throws `NotImplementedException`; write its body.

### NALIX054

Title: `PacketHandler name is duplicated` · Severity: `Info` · Category: `Usage`

Reported on a concrete `[PacketHandler]` type whose name another one of the same namespace already uses, compared without case.

A handler has an explicit name only when its `name` argument differs from the attribute's default, `None`. So `[PacketHandler]`, `[PacketHandler(version: "2.0")]`, `[PacketHandler(isActive: false)]` and `[PacketHandler("None")]` are all unnamed. An unnamed handler is known by its type. A top-level one is reported against a handler of the same namespace whose name is its type name. A nested one is compared only with the other unnamed handlers of the same containing type, so a named handler never matches it. `Foo` and `Foo<T>` are different types. Give each handler its own name.

### NALIX055

Title: `Redundant cast on PacketContext<T>.Packet` · Severity: `Info` · Category: `Usage`

Reported on a cast `(T)context.Packet` in a method whose first parameter is a packet context of `T`: the property already has that type. The code fix **Remove redundant cast** removes it.

### NALIX056

Title: `Middleware registration uses null` · Severity: `Warning` · Category: `Usage`

Reported when the argument of `WithMiddleware` is a constant null: `null`, `default` or a `const` that is null. The code fix **Remove null middleware registration** removes the call.

### NALIX057

Title: `RequestOptions uses infinite timeout with retries` · Severity: `Info` · Category: `SDK`

Reported on `RequestAsync` or `TryRequestAsync` when the options written at the call have `TimeoutMs = 0` and a constant `RetryCount` above zero: a request with no timeout never times out, so the retries do not happen. Options held in a variable are not followed, and nothing is reported when `RetryOnRejection` may be true. The code fix is **Set RetryCount to 0**; set a timeout instead if you want retries.

### NALIX058

Title: `Packet handler method should not be generic` · Severity: `Warning` · Category: `Usage`

Reported on a generic `[PacketOpcode]` method in a handler type. The dispatcher cannot supply the type argument. Make the method non-generic, or use the code fix **Remove [PacketOpcode] from generic method** if it is not a handler.

### NALIX059

Title: `Missing static Create() method` · Severity: `Error` · Category: `Nalix.Codec.Serialization`

Source generator. Reported on a `[GenerateFormatter]` class (not a record) when neither it nor a base has a public or internal `static Create()` and it has no `init`-only or `required` members. Structs, records and inaccessible types are not checked. The formatter needs a way to create the instance. Add the `Create()` method.

### NALIX060

Title: `Packet class must be partial` · Severity: `Error` · Category: `Nalix.Codec.Serialization`

Source generator. Reported on a non-abstract, non-static class that derives, at any depth, from a generic `PacketBase` and is not declared `partial`. The generator adds code to the class. Add `partial`.

### NALIX063

Title: `No accessible constructor found` · Severity: `Error` · Category: `Nalix.Framework.Injection`

Source generator. Reported on a non-abstract, non-generic, accessible `[Injectable]` type that has no public or internal constructor it can use; with `required` members only a `[SetsRequiredMembers]` constructor counts. Add such a constructor.

### NALIX064

Title: `Ambiguous constructors in injectable class` · Severity: `Error` · Category: `Nalix.Framework.Injection`

Source generator. Reported on an `[Injectable]` type with two constructors that take the same number of non-`ConfigurationLoader` parameters, unless at some position their types count as disjoint. Two types count as disjoint only when neither is `object`, neither converts implicitly to the other, and they are two value types, a value type and a sealed class, or two classes of which at least one is sealed and neither derives from the other. So two unrelated interfaces, or two unrelated unsealed classes, are not enough. Remove a constructor, change a parameter count, or make one position use types that count as disjoint, such as `int` and `string`.

### NALIX065

Title: `SingletonBase subclass missing accessible parameterless constructor` · Severity: `Warning` · Category: `Nalix.Framework.Injection`

Source generator. Reported on a non-abstract, non-generic `SingletonBase<T>` subclass without an accessible parameterless constructor. Add one.

### NALIX066

Title: `Unsupported [RpcService] method return type` · Severity: `Error` · Category: `Nalix.SDK.Transport`

Source generator. Reported when a method of an `[RpcService]` interface returns something other than `ValueTask`, `ValueTask<T>`, `Task`, `Task<T>`, `RpcCall<T>` or `RpcStream<T>`. It is reported without a source location. Change the return type; [NALIX100](#nalix100) marks the method.

### NALIX067

Title: `Handler method dropped from dispatch table` · Severity: `Error` · Category: `Nalix.Runtime.Dispatching`

Source generator. Reported when a handler parameter after the first lacks `[FromScope]` or is not a reference type. The method is left out of the dispatch table, so its opcode has no handler. Mark the parameter `[FromScope]` with a reference type, or remove it.

### NALIX068

Title: `Duplicate packet StaticOpCode` · Severity: `Error` · Category: `Nalix.Codec.DataFrames`

Source generator. Reported when two `[Packet]` types have the same `StaticOpCode`. The registry can map an opcode to one type only. Change one value. [NALIX106](#nalix106) reports the same clash from the analyzer.

### NALIX069

Title: `Generic [RpcService] interface is not supported` · Severity: `Error` · Category: `Nalix.SDK.Transport`

Source generator. Reported on an `[RpcService]` interface that is generic or nested in a generic type. Declare a non-generic interface outside generic types.

### NALIX071

Title: `Use Nalix crypto abstractions instead of System.Security.Cryptography` · Severity: `Warning` · Category: `Security`

Checked only in the Nalix core assemblies. Reported on calls to and creations from `System.Security.Cryptography`; `FixedTimeEquals` and the platform types `OsCsprng`, `OsRandom` and `PlatformCsprng` are allowed. Use the Nalix cryptography abstractions.

### NALIX072

Title: `Use zero-allocation endpoint formatting in hot paths` · Severity: `Info` · Category: `Performance`

Checked only in the Nalix core assemblies, anywhere in them and not only in hot paths as the title says. Reported on `IPAddress.ToString()` and on `Address` of `INetworkEndpoint` or `SocketEndpoint`, which allocate a string. Code behind an `IsEnabled` guard, arguments of `TryFormatAddress` and the endpoint implementations are exempt. Use `TryFormatAddress` or other span-based formatting.

### NALIX073

Title: `catch(Exception) should filter through ExceptionClassifier.IsNonFatal()` · Severity: `Warning` · Category: `Correctness`

Checked only in the Nalix core assemblies. Reported on `catch (Exception)` without a filter that calls `ExceptionClassifier.IsNonFatal` or only type-tests for non-fatal exceptions; a bare `catch` is not reported. Such a clause can swallow fatal errors. Add the filter.

### NALIX074

Title: `Avoid eager string formatting in diagnostic logging` · Severity: `Info` · Category: `Performance`

Checked only in the Nalix core assemblies. Reported when the message of a `DiagnosticLog` is built by interpolation, concatenation, `string.Format`, `Concat` or `Join` without an `IsEnabled` guard, so the string is allocated even when nothing listens. Guard it with `IsEnabled`.

### NALIX075

Title: `PacketScope<T> must be disposed` · Severity: `Error` · Category: `Pooling`

Reported on a local of type `PacketScope<T>` that is not declared with `using` and is not passed to `DisposeOnCompletionAsync` in the same block. A manual `Dispose()` call is still reported. An undisposed scope does not return its packet to the pool. Declare the local with `using`.

### NALIX076

Title: `Packet context must not escape handler scope` · Severity: `Warning` · Category: `Correctness`

In applications, checked in `[PacketOpcode]` handlers of `[PacketHandler]` types and in `IPacketMiddleware<T>.InvokeAsync`, for the context received, its `Packet` and locals assigned from them once: storing them in a member reachable from `this` or a static, adding them to a long-lived collection, using them in abandoned `Task.Run`, `StartNew` or `QueueUserWorkItem` work, or in an event subscription. Awaited or returned work is allowed. The Nalix core assemblies are checked by type everywhere. The context and packet are pooled and reused after the handler returns, so copy what you need first:

```csharp
int id = context.Packet.Id;            // copy the value
_ = Task.Run(() => this.Audit(id));    // not context.Packet.Id
```

### NALIX078

Title: `Avoid unbounded reflection in AOT-sensitive Nalix Core code` · Severity: `Warning` · Category: `AOT`

Checked only in the Nalix core assemblies. Reported on `Assembly.GetTypes` and `GetExportedTypes`, `AppDomain.GetAssemblies`, `LambdaExpression.Compile`, `MakeGenericType`, `MakeGenericMethod`, `Type.GetType(string)`, `Assembly.GetType(string)`, `Invoke` on methods and constructors, and `GetValue`/`SetValue` on properties and fields. `Activator.CreateInstance` is not detected, and `[DynamicallyAccessedMembers]` annotations do not suppress the report. Use a source-generated or compile-time alternative.

### NALIX100

Title: `RpcService method has invalid return type` · Severity: `Error` · Category: `Usage`

Reported on a method of an `[RpcService]` interface whose return type is not `ValueTask`, `ValueTask<T>`, `Task`, `Task<T>`, `RpcCall<T>` or `RpcStream<T>`. The message lists fewer types; `Task` is accepted. Change the return type.

### NALIX101

Title: `RpcService method has invalid parameters` · Severity: `Error` · Category: `Usage`

Reported on a method of an `[RpcService]` interface whose first parameter is not an `IPacket`, or whose other parameters are not `RequestOptions`, `CancellationToken`, `bool?` or `Func<T, bool>`; a plain `bool` is rejected. Change the signature.

### NALIX102

Title: `RpcService interface contains non-method members` · Severity: `Error` · Category: `Usage`

Reported on a member of an `[RpcService]` interface that is not a method, such as a property, event or nested type. Only methods can be generated. Move it elsewhere.

### NALIX103

Title: `RpcService interface is missing attribute` · Severity: `Info` · Category: `Usage`

Reported once, on the name of an interface without `[RpcService]` for which all of these hold:

- it is not generic and not nested in a generic type ([NALIX069](#nalix069));
- neither it nor a containing type is file-local, `private`, `protected` or `private protected`, so that the generated client can name it;
- it declares at least one member, and every member it declares or inherits is an ordinary, non-static method;
- every such method has a return type and parameters that pass the checks of [NALIX100](#nalix100) and [NALIX101](#nalix101);
- no method returns by `ref` or `ref readonly` or has an `out` parameter;
- the `T` of a `Task<T>` or `ValueTask<T>` is a class (or a type parameter constrained to one) that is an `IPacket` and an `IPacketStaticOpcode`;
- in a method with a response type, the response converts implicitly to the `X` of a `Func<X, bool>` parameter;
- no two members, declared or inherited, have the same name and parameter types, ignoring return type, `ref` kind and generic arity, because the generator implements only one of them;
- at least one method it declares returns `RpcCall<T>` or `RpcStream<T>`, so interfaces that only return `Task` or `ValueTask` are not reported.

Nothing is reported when the `Nalix.SDK` types cannot be resolved. Add `[RpcService]` to have a client generated.

### NALIX104

Title: `[Inject] field cannot be readonly` · Severity: `Error` · Category: `Usage`

Reported on an `[Inject]` field declared `readonly`, which injection cannot assign. Remove `readonly`.

### NALIX105

Title: `Nalix analyzer disabled: required symbol could not be resolved` · Severity: `Warning` · Category: `Usage`

Reported once per compilation, without a location, when `PacketOpcodeAttribute`, `PacketHandlerAttribute` or `IPacket` cannot be resolved. No other analyzer rule runs then. Check the references to the Nalix packages.

### NALIX106

Title: `Packet StaticOpCode is already used by another packet` · Severity: `Error` · Category: `Usage`

Reported when two `[Packet]` types that derive directly from `PacketBase<Self>` declare the same constant `StaticOpCode`. Change one value. The source generator reports [NALIX068](#nalix068) for the same clash.

### NALIX107

Title: `Packet ResetForPool does not reset mutable member` · Severity: `Warning` · Category: `Lifecycle`

Reported when a packet overrides `ResetForPool()` and a mutable field or auto-property declared in the type is not touched by it, by `OnRent()` or by helper methods up to two calls deep, so the old value reaches the next user. Members marked `[SkipClean]` or `[Inject]` and pool state are exempt. Reset the member. Non-packet types are covered by [NALIX120](#nalix120).

### NALIX108

Title: `IBufferLease released more than once` · Severity: `Warning` · Category: `Lifecycle`

Reported when a lease is disposed, or passed to an owning (not `[Borrowed]`) parameter, although it was already released on at least one path to that point, or when a `using` lease is disposed explicitly or passed to an owning parameter, because it is disposed again at the end of its scope. Branches, loops, `try`/`catch`/`finally` and aliases are followed. Leases are pooled, so the second release can free another owner's buffer. Release it once.

### NALIX109

Title: `IBufferLease used after release` · Severity: `Warning` · Category: `Lifecycle`

Reported when a lease is read or passed on after `Dispose()` or an ownership transfer on at least one path to that point. The buffer may already belong to someone else. Move the use before the release, or call `Retain()`.

### NALIX110

Title: `Borrowed IBufferLease is released or stored` · Severity: `Warning` · Category: `Lifecycle`

Reported when a `[Borrowed]` lease is disposed (also through an alias), passed to an owning parameter, returned, stored (or its `Memory`) in a field or property not marked `[Borrowed]`, or captured by a lambda queued to `Task` or `ThreadPool`, without `Retain()` first. One `Retain()` allows one release. A parameter inherits `[Borrowed]` from the interface member or base method it implements, and `[NoDispose]` is treated the same way.

### NALIX111

Title: `Packet handler is missing [PacketPermission]` · Severity: `Warning` · Category: `Security`

Reported on a handler method (public or internal, non-generic, with a supported signature and return type, in a concrete non-generic `[PacketHandler]` type) without `[PacketPermission]`. The dispatcher is fail-closed, so every packet for it is rejected with `UNAUTHORIZED`. The code fix **Add [PacketPermission(PermissionLevel.USER)]** adds it; choose the level the handler needs.

### NALIX112

Title: `PacketRateLimit has a non-positive value` · Severity: `Warning` · Category: `Usage`

Reported on a method with `[PacketRateLimit]` whose `RequestsPerSecond` is zero or less (the limiter then skips the handler) or whose `Burst` is zero or less (every request is denied). Use positive values.

### NALIX113

Title: `PacketTimeout is not positive` · Severity: `Warning` · Category: `Usage`

Reported on a method with `[PacketTimeout]` whose value is zero or less, which `TimeoutMiddleware` treats as no timeout. Use a positive value or remove the attribute.

### NALIX114

Title: `Handler policy attribute has no middleware that enforces it` · Severity: `Info` · Category: `Usage`

Reported when `[PacketRateLimit]` or `[PacketTimeout]` is used in a project that calls `NetworkApplicationBuilder.Build()` but never creates `RateLimitMiddleware` or `TimeoutMiddleware` (or a subclass), so the attribute is not enforced. Not reported for handler libraries without a `Build()` call. A project that registers the middleware from another assembly is still reported.

### NALIX115

Title: `Request is retried but its packet is not marked [PacketIdempotent]` · Severity: `Info` · Category: `SDK`

Reported on `RequestAsync` or `TryRequestAsync` with a constant `RetryCount` above zero and a request whose exact type lacks `[PacketIdempotent]`. A timeout does not prove the server skipped the request. Mark the packet if repeating it is safe, or do not retry.

### NALIX116

Title: `Packet subscription is discarded` · Severity: `Info` · Category: `SDK`

Reported when the `IDisposable` returned by `On`, `OnExact` or `SubscribeTemp` is discarded, so the handler cannot be removed. `OnOnce` is exempt. Keep the value and dispose it.

### NALIX117

Title: `Secret is compared with a non-constant-time method` · Severity: `Info` · Category: `Security`

Reported on `SequenceEqual` over `byte` data when the name of a compared local, field, property or parameter has one of these words: tag, mac, hmac, signature, proof, challenge, secret, token, password, passphrase or credential. The name is split into words at case changes, underscores and digits and matched word by word, so a plural such as `tags` does not match. Names with the word `address` or `addr`, and comparisons with a constant or UTF-8 literal, are skipped. The comparison stops at the first difference and leaks timing. Use a constant-time comparison such as `CryptographicOperations.FixedTimeEquals`.

### NALIX118

Title: `Configuration validation attribute does not fit its property` · Severity: `Warning` · Category: `Configuration`

Reported on a bindable property of a `ConfigurationLoader` subclass for: `[ValueRange]` or `[DurationRange]` with a minimum above the maximum, an unparsable `[DurationRange]` bound, `[ValueRange]` on a non-numeric property, `[DurationRange]` on a non-`TimeSpan` property, `[Length]` on a non-`string` property, `[AllowedEnum]` on a non-enum, or `[Required]` on a non-nullable value type. Some of these break the generated code and others are silently skipped. Fix or remove the attribute. Properties declared on an abstract base class are not checked, neither there nor on a subclass.

### NALIX119

Title: `[Borrowed] is declared only on the implementation` · Severity: `Warning` · Category: `Lifecycle`

Reported when an implementation or override marks a lease parameter `[Borrowed]` although the interface member or base method takes ownership. Callers through the base declaration hand the lease over and never release it. Put the attribute on the base declaration or remove it.

### NALIX120

Title: `ResetForPool does not reset mutable member` · Severity: `Warning` · Category: `Lifecycle`

Reported when an `IPoolable` type other than a packet declares `ResetForPool()` and has a mutable field or auto-property that neither it nor `OnRent()` touches, so the value carries over to the next renter. Reset it, or mark it `[SkipClean]` if it must survive. Packets are covered by [NALIX107](#nalix107).

### NALIX121

Title: `Pooled object used after it was returned to the pool` · Severity: `Warning` · Category: `Lifecycle`

Reported when an `IPoolable` object is used, or returned again, after `pool.Return(x)` or `x.Return()` ran on at least one path to that point. Lease types are covered by the lease rules instead. Do not touch the object after returning it.

### NALIX122

Title: `Subscription callback blocks on a request` · Severity: `Warning` · Category: `SDK`

Reported when the message handler of `On`, `OnExact`, `OnOnce` or `SubscribeTemp` blocks with `.Result`, `.Wait(...)` or `.GetAwaiter().GetResult()` on `RequestAsync`, `TryRequestAsync`, `RequestWithStreamAsync`, `CollectStreamAsync`, `StreamIntoAsync`, `PingAsync`, `SyncTimeAsync`, `HandshakeAsync`, `RekeyAsync`, `UpdateCipherAsync`, `ResumeSessionAsync`, `ConnectWithResumeAsync`, `ConnectWithResumeDetailedAsync`, `AwaitPacketAsync`, `AwaitControlAsync` or a method of an `[RpcService]` interface, directly or through a local. The local must be initialised in its declaration with the call and never written again. The handler runs on the receive loop, which is the only reader of the response, so the response cannot be read while the callback blocks. With a custom `Dispatcher` the callback blocks that dispatcher instead. Use the asynchronous handler overload (`On<T>(async p => ...)`) and await.

Limits:

- Only the handler's own body is read: not the calls it makes, nested lambdas such as `Task.Run(() => ...)`, the predicate, the disconnect callback or raw `OnMessageReceived` handlers.
- A method or local function handler is read only when it is declared in the same file as the subscription and cannot be overridden.
- `[RpcService]` methods that return `Task` or `ValueTask` only send, so they are not reported.
- Nothing is reported after an `await`, `await foreach` or `await using` of the handler has ended, in source order.
- A wait on a local is not reported after the handler has read its `IsCompleted`, `IsCompletedSuccessfully`, `IsFaulted`, `IsCanceled` or `Status`. Only the first wait on a local is reported.

### NALIX123

Title: `Middleware calls next more than once` · Severity: `Warning` · Category: `Middleware`

Reported in `InvokeAsync` of `IPacketMiddleware<T>` types, on a call of the `next` parameter (`next(...)` or `next.Invoke(...)`), when:

- every path to the call has already called `next` (the later call is reported);
- the call can run again after itself, in a loop or through a `catch`, filter or `finally` around it, as in a retry loop;
- the call stands in a `catch` or `finally` whose `try` block starts by calling `next`, so the first call certainly began.

Once the handler has run, the pipeline has moved on to its outbound stage. A second call does not run the handler again and can complete without an error, so a retry turns a failed handler into an apparent success. Call `next` once, and let the client retry.

Limits:

- Conditions are not evaluated, so a second call that only some paths reach after a first one is not reported: the safe `if (a) await next(ct); if (!a) await next(ct);`, and also the unsafe `if (a) await next(ct); await next(ct);`.
- A call in a loop is reported even when a flag lets it run only once (`if (!sent) { sent = true; await next(ct); }`).
- Not followed: `next` passed to a method, local function or lambda, calls inside nested functions, and copies of `next` in a local or field. Nothing is reported when the body assigns `next` or passes it by reference.
- A `catch` or `finally` is not reported when its `try` block does other work before `next`, such as a method call in an argument.
- Very large bodies, and bodies with very many `try`/`finally` or `using` blocks, are not analysed.

## Removed diagnostics

These IDs were removed and must not be used again.

| ID | Former title | Reason |
| :--- | :--- | :--- |
| NALIX007 | Buffer middleware ignores stage attribute | `INetworkBufferMiddleware` was removed. |
| NALIX009 | Registered packet type is missing static Deserialize | `PacketRegistryFactory` was removed after `Nalix.Codec` 12.2.1. |
| NALIX018 | Registered packet type must be concrete | `PacketRegistryFactory` was removed after `Nalix.Codec` 12.2.1. |
| NALIX019 | Buffer middleware type invalid | `INetworkBufferMiddleware` was removed. |
| NALIX025 | Packet metadata provider clears Opcode | `IPacketMetadataProvider` and `PacketMetadataBuilder` were removed. |
| NALIX026 | Packet metadata provider overwrites Opcode without guard | `IPacketMetadataProvider` and `PacketMetadataBuilder` were removed. |
| NALIX029 | Encrypted RequestAsync requires TcpSession | The restriction was removed: encrypted requests no longer require a `TcpSession`. |
| NALIX031 | Buffer middleware missing order | `INetworkBufferMiddleware` was removed. |
| NALIX043 | NetworkApplicationBuilder metadata provider type is not constructible | `AddMetadataProvider` was removed. |
| NALIX053 | Encrypted RequestAsync requires TcpSession (options variable path) | Removed with NALIX029, for the same reason. |
