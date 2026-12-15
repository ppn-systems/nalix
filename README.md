<p align="center">
  <img src="assets/banner.svg" alt="Nalix Banner" width="100%">
</p>

<p align="center">
  <a href="https://dotnet.microsoft.com/"><img src="https://img.shields.io/badge/.NET-10.0-blueviolet?logo=dotnet&logoColor=white" alt=".NET"></a>
  <a href="https://www.nuget.org/packages/Nalix.Network"><img src="https://img.shields.io/nuget/v/Nalix.Network?logo=nuget&label=NuGet" alt="NuGet"></a>
  <a href="https://www.nuget.org/packages/Nalix.Network"><img src="https://img.shields.io/nuget/dt/Nalix.Network?logo=nuget&label=Downloads" alt="Downloads"></a>
  <a href="https://github.com/ppn-systems/nalix/actions/workflows/ci.yml"><img src="https://github.com/ppn-systems/nalix/actions/workflows/ci.yml/badge.svg?branch=master" alt="CI"></a>
  <a href="LICENSE"><img src="https://img.shields.io/github/license/ppn-systems/nalix" alt="License"></a>
</p>

<p align="center">
  <b><a href="https://docs.ppnsys.com/en-us/">Documentation</a></b> · <b><a href="samples/">Samples</a></b> · <b><a href="https://docs.ppnsys.com/en-us/benchmarks/network-comparison">Benchmarks</a></b> · <b><a href="CONTRIBUTING.md">Contributing</a></b>
</p>

---

**Nalix** is low-latency binary realtime networking for .NET 10 and .NET 11 — for Blazor WebAssembly, MAUI and game servers — with a pooled, near-zero-allocation hot path (~56 B per message on the server over TCP, the lowest of the frameworks measured below) and built-in X25519 + AEAD encryption.

You define packets as plain C# classes, write handlers keyed by opcode, and talk to the server over TCP, UDP or WebSocket from the Nalix client SDK. There is no HTTP layer in between.

## Table of Contents

- [Features](#-features)
- [Why Nalix](#-why-nalix)
- [Benchmarks](#-benchmarks)
- [Quick Start](#-quick-start)
- [Samples](#-samples)
- [Requirements](#-requirements)
- [Architecture](#%EF%B8%8F-architecture)
- [Packages](#-nuget-packages)
- [Installation](#-installation)
- [Contributing](#%EF%B8%8F-contributing)
- [Security](#%EF%B8%8F-security)
- [License](#-license)

---

## ✨ Features

| Category | Highlights |
| :--- | :--- |
| **Security built in** | X25519 handshake with server identity pinning, ChaCha20-Poly1305 per packet, and session resumption. No certificates needed. |
| **Multi-transport** | TCP, UDP and WebSocket behind one packet model; browser clients through Blazor WebAssembly. |
| **Performance** | Source-generated serializers, pooled buffers and packets, and shard-aware dispatch. |
| **Middleware pipeline** | Permission, rate limiting, timeout and traffic shaping built in, or plug in your own. |
| **Developer experience** | Attribute-based packet routing, fluent builder APIs, and Roslyn analyzers that catch mistakes at compile time. |
| **Native AOT** | Every package is trimmable and AOT-compatible. |

---

## 🤔 Why Nalix

How Nalix compares with the usual .NET choices for realtime traffic (competitor columns are based on each project's public documentation as of September 2026; corrections welcome):

| | **Nalix** | **SignalR** | **gRPC (.NET)** | **MagicOnion** |
| :--- | :--- | :--- | :--- | :--- |
| Wire format | Custom binary frames, source-generated serializers | JSON or MessagePack over HTTP transports | Protobuf over HTTP/2 | MessagePack over gRPC (HTTP/2) |
| Encryption and handshake | Built in: X25519 handshake with server key pinning, ChaCha20-Poly1305 per packet; no certificate needed | TLS (HTTPS) | TLS | TLS |
| Session resume after reconnect | Yes (session token resume) | Stateful reconnect (.NET 8+) | No | No |
| Transports | TCP, UDP, WebSocket | WebSocket, SSE, long polling | HTTP/2 (HTTP/3) | HTTP/2 |
| Native AOT | Yes (`IsAotCompatible` on every package) | Partial | Yes | Via source generator |
| Browser (Blazor WASM) client | Yes, over WebSocket ([sample](samples/BlazorWasm)) | Yes | gRPC-Web only | No |
| Server middleware | Permission, rate limit, timeout, plus your own | Hub filters | Interceptors | Filters |

**When NOT to use Nalix:**

- You need **HTTP/REST interop**, proxies or API gateways that understand HTTP semantics. Use gRPC or plain ASP.NET Core.
- You have **polyglot clients** (JavaScript, Go, Python, Java). The only client SDK is .NET; gRPC and SignalR have clients for many languages.
- You are on **.NET 8/9 or .NET Framework**. Nalix targets .NET 10 and .NET 11 (.NET 8 and 9 reached end of support on November 10, 2026).
- You are building a **Unity** client. Unity does not run .NET 10, so the SDK cannot be used there today; MagicOnion supports Unity.

---

## 📈 Benchmarks

End-to-end echo over loopback, every framework with its own client, same machine:
Ubuntu 24.04 (4 vCPU Intel Xeon @ 2.10 GHz), .NET 10 runtime 10.0.15 (SDK 11.0.100-rc.3), Release, default configuration, median of 3 runs. 32 B payload unless noted.
All 14 configurations were benchmarked in one pass on 2026-11-22. Raw data and all cells: **[full comparison](https://docs.ppnsys.com/en-us/benchmarks/network-comparison)**.

| Library | p50 latency (µs) | p99 latency (µs) | ops/s, 64 clients | ops/s, 64 clients, 1 KB | server alloc/op (B) | server CPU/op (µs) |
| :--- | ---: | ---: | ---: | ---: | ---: | ---: |
| **Nalix TCP** | **56.7** | **120.0** | 97,029 | 86,232 | **56** | 23.4 |
| *Nalix TCP, inline dispatcher (opt-in)* | 56.8 | 122.7 | **135,884** | **92,857** | **56** | **15.0** |
| Nalix WebSocket | 64.5 | 137.5 | 91,565 | 76,881 | **56** | 20.9 |
| SignalR (WebSocket, MessagePack) | 79.8 | 175.7 | 79,533 | 69,339 | 672 | 21.0 |
| gRPC bidi stream (h2c) | 70.4 | 145.0 | 75,682 | 63,399 | 264 | 24.9 |
| gRPC unary (h2c) | 99.6 | 262.9 | 63,040 | 56,136 | 968 | 28.4 |
| MagicOnion StreamingHub | 81.3 | 197.3 | 72,165 | 58,927 | 200 | 26.5 |
| MagicOnion unary | 115.1 | 308.7 | 58,445 | 53,808 | 1,432 | 30.3 |
| *Nalix TCP + X25519/ChaCha20-Poly1305* | 58.4 | 137.3 | 86,507 | 66,910 | **56** | 26.1 |
| *gRPC bidi stream + TLS* | 105.2 | 289.1 | 51,805 | 49,251 | 809 | 36.2 |

Latency is one client, sequential calls; allocation and CPU are per message at 64 clients.

- **Nalix wins** single-client latency among the full frameworks (p50 56.7 µs vs 70.4 µs for gRPC bidi stream and 79.8 µs for SignalR) and server allocations per message (**56 B**, lowest among full-featured frameworks). A hand-written raw socket (28.5 µs) and a raw Kestrel WebSocket echo (50.7 µs) are faster.
- **Throughput:** at 64 clients Nalix TCP reaches **97k ops/s** at 32 B (SignalR 80k, gRPC bidi stream 76k) and **86k ops/s** at 1 KB (SignalR 69k, gRPC bidi stream 63k). All frameworks are CPU-bound on this 4-core machine.
- **Inline dispatcher:** `ConfigureDispatch(opts => new InlinePacketDispatcher(opts))` hands each packet straight to a thread-pool work item instead of the dispatch channel. For short handlers that do not block it reaches **136k ops/s** at 32 B with **15.0 µs** of server CPU per message, on par with the raw Kestrel WebSocket echo (134k).
- **Pooled payload (opt-in):** declaring a packet's payload as a `BufferLease` instead of `byte[]` removes the per-message server allocation: 56 B → **0 B** at 32 B and 1,048 B → **0 B** at 1 KB, and the Gen0 collections that came with it (1,048 B/op meant 209-308 Gen0 per run at 1 KB). 64-client throughput moved by -7.5% to +10% with no consistent direction (five cells up, five down) and server CPU did not move consistently either; p50 at 32 B was 4-17 µs higher in all five before/after pairs (the `byte[]` run always went first, so run order is not ruled out), and client allocation rose by 56 B/op. The receiver owns the lease and must release it, so it suits payloads that are forwarded without being read (gateways, tunnels, media frames), not ordinary DTOs. Method and per-variant numbers: [pooled payload](https://docs.ppnsys.com/en-us/benchmarks/network-comparison#pooled-payload-opt-in).
- **Encrypted transport:** Nalix AEAD beats gRPC over TLS on p50 (**58.4 µs** vs 105.2 µs), on 64-client throughput (87k vs 52k ops/s at 32 B; 67k vs 49k at 1 KB) and on allocations (**56 B/op** vs 809 B).

> **Caveats:** Loopback on a 4-vCPU cloud VM where the load generator and server share the same cores; absolute numbers move between runs and machines, so compare rows within one table. Absolute capacity on bare metal with dedicated network hardware will differ. Encrypted rows use per-packet AEAD vs TLS stream transport.

Micro-benchmarks (serialization, codec, memory) are in [benchmarks](https://docs.ppnsys.com/en-us/benchmarks/).

---

## 🚀 Quick Start

A request/response round trip, taken from [`samples/HelloWorld`](samples/HelloWorld). Define a packet (shared by client and server):

```csharp
[Packet]
[GenerateFormatter]
[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class HelloRequestPacket
    : PacketBase<HelloRequestPacket>,
      IFixedSizeSerializable,
      IPacketStaticOpcode
{
    public static ushort StaticOpCode => 0x7001;

    [SerializeOrder(0)]
    public byte Greeting { get; set; }
}
// HelloResponsePacket is the same shape: opcode 0x7002, one byte `Message`.
```

Handle it on the server and start a TCP listener:

```csharp
[PacketHandler("HelloWorld.Greetings")]
public static class HelloHandlers
{
    [PacketOpcode(0x7001)]
    public static async ValueTask HandleHelloAsync(IPacketContext<HelloRequestPacket> context)
    {
        // Rent a response packet from the pool (zero-allocation on repeat calls).
        using PacketScope<HelloResponsePacket> lease = PacketFactory<HelloResponsePacket>.Acquire();
        HelloResponsePacket response = lease.Value;
        response.Message = 1; // "Hello from Nalix!"

        await context.Sender.SendAsync(response).ConfigureAwait(false);
    }
}

await using NetworkApplication app = NetworkApplication.CreateBuilder()
    .MapHandlers(typeof(HelloHandlers))
    .MapTcp<DefaultProtocol>().OnPort(57206).Bind()
    .Build();

await app.RunAsync();
```

Call it from the client:

```csharp
using TcpSession session = new(new TransportOptions { Address = "127.0.0.1", Port = 57206 });
await session.ConnectAsync();

HelloResponsePacket response = await session.RequestAsync<HelloResponsePacket>(
    new HelloRequestPacket(), // Greeting defaults to 1
    RequestOptions.Default.WithTimeout(5_000));
```

To encrypt the connection, add `.UseSecureConnections()` to the server builder and `await session.HandshakeAsync();` after connecting on the client. Requests are then encrypted when you set `TransportOptions.EncryptRequestsByDefault = true` (or pass `RequestOptions.Default.WithEncrypt()` per call); it defaults to `false` so deployments that already wrap the transport in TLS are not encrypted twice. See [`samples/SecureMultiTransportHelloWorld`](samples/SecureMultiTransportHelloWorld).

Run it: `dotnet run --project samples/HelloWorld/HelloWorld.Server`, then `dotnet run --project samples/HelloWorld/HelloWorld.Client` in a second terminal. The snippets above are trimmed from the sample (doc comments, logging and Ctrl+C handling removed) and use the current `MapTcp` API; the sample itself builds and runs as-is against its pinned package version.

## 📂 Samples

Runnable end-to-end projects, from beginner to production-grade:

| Sample | Demonstrates |
| :--- | :--- |
| **[HelloWorld](samples/HelloWorld)** | Minimal TCP client/server — request/response packets, `[PacketHandler]`, graceful shutdown. Start here. |
| **[ChatRoom](samples/ChatRoom)** | Server push — broadcasting to all clients via `IConnectionBroadcaster`, `session.On<T>()` on the client. |
| **[UdpDatagram](samples/UdpDatagram)** | UDP with delivery guarantees — `MapDatagram`, ticket over TCP, `DatagramSession`, reliable request/response and unreliable streaming via `DeliveryMethod`. |
| **[SecureMultiTransportHelloWorld](samples/SecureMultiTransportHelloWorld)** | TCP + UDP + WebSocket under one secure session — X25519 handshake, AEAD encryption, datagram (NDP) session. |
| **[BlazorWasm](samples/BlazorWasm)** | Browser client — Blazor WebAssembly over WebSocket with the X25519 handshake, request/response, server push, reconnect, DI-registered session. [Guide](https://docs.ppnsys.com/en-us/guides/blazor-wasm) |

---

## 🔧 Requirements

| Requirement | Version |
| :--- | :--- |
| .NET SDK | [10.0+](https://dotnet.microsoft.com/download/dotnet/10.0) — packages target **.NET 10 and .NET 11**; building the repository needs the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) |
| C# Language | 14+ |
| IDE | [Visual Studio 2026](https://visualstudio.microsoft.com/downloads/) / [VS Code](https://code.visualstudio.com/) / [Rider](https://www.jetbrains.com/rider/) |

Every package targets `net10.0` and `net11.0`, built from the same sources with no per-target code. The hot path relies on recent runtime and language features (C# 14, `Span<T>`/`ref struct` APIs, static abstract interface members for packet opcodes and formatters), so older runtimes are not targeted; both targets stay trimmable and Native AOT-compatible.

---

## 🏛️ Architecture

Nalix is a layered stack — each package depends only on lower levels, so you install just the layers you need. There are **no circular references**.

```plaintext
Level 4  Nalix.Hosting        Host & builder APIs, bootstrap
Level 3  Nalix.Runtime        Dispatch, middleware, throttling
         Nalix.Network        TCP/UDP transport, sessions
         Nalix.SDK            Client-side sessions & requests
Level 2  Nalix.Codec          Framing, crypto, serialization
         Nalix.Framework      Identity, DI, task orchestration
Level 1  Nalix.Environment    IO primitives, buffer leasing
Level 0  Nalix.Abstractions   Contracts, enums (zero deps)
```

---

## 📦 NuGet Packages

Nalix is composed of several modular packages — install only what you need.

### 🏗️ Foundation

| Package | Description |
| :--- | :--- |
| **[Nalix.Abstractions](src/Nalix.Abstractions)** | Base abstractions, enums, and shared contracts for the Nalix ecosystem. |
| **[Nalix.Codec](src/Nalix.Codec)** | High-performance framing, cryptography, and serialization. |
| **[Nalix.Environment](src/Nalix.Environment)** | Low-level IO primitives, buffer leasing, and configuration loading. |
| **[Nalix.Framework](src/Nalix.Framework)** | High-performance core: identity (Snowflake IDs), DI, object and buffer pooling, task orchestration, and diagnostics. |
| **[Nalix.Runtime](src/Nalix.Runtime)** | Packet dispatching, middleware pipelines, protection primitives, and throttling. |

### 📡 Networking & Hosting

| Package | Description |
| :--- | :--- |
| **[Nalix.Network](src/Nalix.Network)** | High-performance TCP/UDP transport, connection management, and session persistence. |
| **[Nalix.Hosting](src/Nalix.Hosting)** | Microsoft-style host and builder APIs for quick bootstrapping. |

### 🛠️ Utilities & Tooling

| Package | Description |
| :--- | :--- |
| **[Nalix.SDK](src/Nalix.SDK)** | Client-side SDK: transport sessions, request/response patterns, and encryption. |
| **[Nalix.Analyzers](analyzers/Nalix.Analyzers)** | Roslyn analyzers, code fixes, and source generators — packed into `Nalix.Abstractions`. |

---

## 📦 Installation

```bash
# Core server setup
dotnet add package Nalix.Hosting

# Optional: client SDK
dotnet add package Nalix.SDK

# Optional: Roslyn analyzers + source generators (packed into Abstractions)
dotnet add package Nalix.Abstractions
```

---

## 🛠️ Contributing

Please read [CONTRIBUTING.md](CONTRIBUTING.md) for the development workflow, commit conventions, and pull request guidelines. Follow our [Code of Conduct](CODE_OF_CONDUCT.md) and [Accessibility Policy](ACCESSIBILITY.md), and submit PRs with proper documentation and tests.

## 🛡️ Security

Please review our [Security Policy](SECURITY.md) for supported versions and vulnerability reporting procedures.

## 📜 License

Nalix is copyright &copy; PhcNguyen — provided under the [Apache License, Version 2.0](http://apache.org/licenses/LICENSE-2.0.html).

## 📬 Contact

For questions, suggestions, or support, open an issue on [GitHub Issues](https://github.com/ppn-systems/Nalix/issues) or start a [GitHub Discussion](https://github.com/ppn-systems/Nalix/discussions).

