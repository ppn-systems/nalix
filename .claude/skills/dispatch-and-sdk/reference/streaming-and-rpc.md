# Streaming Responses & Typed RPC

Deep rules for multi-frame streaming (`PacketDispatchOptions.Execution.cs`, `StreamExtensions.cs`, `HeaderStreamExtensions.cs`) and source-generated RPC (`RpcClientGenerator`, `RpcExtensions.cs`).

## Packet Streaming (`IAsyncEnumerable<T>` & `StreamAsync`)

- **Sequence Correlation Is Mandatory:**
  - `Nalix.SDK` `StreamExtensions` latches the outbound request's `SequenceId` and **silently drops** every inbound frame whose `SequenceId` does not match.
  - A FAIL or TIMEOUT directive with that `SequenceId` ends the stream with `RequestRejectedException`, after the chunks already received (`Internal/StreamReceiver.cs`).
  - On the server, `PacketDispatchOptions.Execution.cs` sends every yielded item of an `IAsyncEnumerable<T>` handler return through `ReplyAsync` automatically. If streaming frames manually via `IPacketSender`, always call `ReplyAsync` — never `SendAsync`.
- **Stream Packet Interfaces & Terminator Frame:**
  - Stream item packets implement `IPacketStaticOpcode`, `IPacketStreamable` (`IsEndOfStream`), and `IPacketStreamTerminator` (`IsTerminator`).
  - Every stream terminates with an explicit end-of-stream / terminator frame — including an empty (0-item) stream — so the client awaiter completes deterministically instead of hanging until timeout.
  - Rent streamed item instances from the pool (`PacketBase<T>.Create()` / `PacketFactory<T>.Acquire()`) rather than allocating with `new` per row, and honor `context.CancellationToken` while iterating.
- **`HeaderStreamExtensions`:**
  - Coordinates an initial summary/header frame followed by item frames under correlated sequence state; test stream handlers through the real dispatcher pipeline rather than invoking the iterator method directly in isolation.

## Source-Generated Typed RPC (`[RpcService]`)

- **Contract Definition:**
  - Decorate shared client/server RPC interfaces with `[RpcService]` (`Nalix.Abstractions.Networking.Rpc.RpcServiceAttribute`), inspected by `RpcClientGenerator` (`analyzers/Nalix.Analyzers.Generators/RpcClientGenerator.cs`) and validated by `analyzers/Nalix.Analyzers/Analyzers/Rules/RpcServiceRules.cs`.
  - Supported RPC method parameter roles (`RpcParameterKind`): request packet, encryption toggle, `CancellationToken`, `RequestOptions`, response predicate, and typed arguments validated by the analyzer.
- **Client Execution (`Transport/Rpc/RpcCall.cs`, `RpcStream.cs`, `RpcExtensions.cs`):**
  - Generated RPC clients delegate straight to `RequestAsync` / `StreamAsync` with zero runtime reflection (`IsAotCompatible=true`), preserving `RequestOptions` encryption rules and caller `CancellationToken` propagation.
