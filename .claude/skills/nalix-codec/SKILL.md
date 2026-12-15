---
name: nalix-codec
description: >-
  Enforce packet layout rules, frame transformation order, cryptographic invariants,
  and source-generated serialization contracts in Nalix.Codec. Use when defining packets
  or protocol frames, modifying compression or AEAD encryption, or debugging wire serialization.
---

# Nalix.Codec

## Scope

- **Project:** `src/Nalix.Codec` (Dependency Level 2 — depends on `Nalix.Abstractions` and `Nalix.Environment`, plus `Nalix.Analyzers.Generators` as source generator).
- **Inspect first:** `DataFrames/` (`PacketBase<T>`), `ProtocolFrames/`, `Serialization/` (`LiteSerializer`, `FormatterProvider`), `Security/`, and frame pipeline transformers.

## Rules & Invariants

- **Packet Definition Contract:**
  - Application packets use CRTP (`sealed partial class MyPacket : PacketBase<MyPacket>`) so source generators can emit typed formatters, pooling schemas, and registry hooks.
  - Every packet opcode must be globally unique across all registered packets (`NALIX068` and `NALIX106` enforce compile-time uniqueness; `PacketRegistry` throws at runtime on collision).
  - Every serialized member in explicit layouts must carry contiguous `[SerializeOrder(n)]` indices starting at `0`.
- **Immutable Frame Transform Order:**
  - Outbound order is strictly **serialize → compress (LZ4) → encrypt (AEAD)**.
  - Inbound order is strictly **decrypt → decompress → deserialize**.
  - Never swap compression and encryption: ciphertext is high-entropy and incompressible, and compressing after encryption breaks the security/framing contract.
  - Frame transform helpers (`FrameTransformer`, `FrameCipher`, `FrameCompression`) take `LeaseRef` inputs via `src.AsRef()`.
- **Cryptographic Invariants (`Nalix.Codec.Security`):**
  - Never invent custom cryptographic primitives or generate nonces outside `EnvelopeCipher`.
  - X25519 handshake (`HandshakeX25519`) derives its master secret via HKDF-Extract over both ephemeral-ephemeral (EE, forward secrecy) and static-ephemeral (SE, server authentication) shared secrets.
  - Reject handshake immediately (`DECRYPTION_FAILED`) if either EE or SE evaluates to all-zero bytes.
  - Immediately zero (`ZeroMemory`) intermediate stack/heap buffers holding EE, SE, or master secrets after derivation, and compare secret bytes in constant time (`NALIX117`).
  - Handshake HKDF proof labels are wire-protocol constants — changing them breaks compatibility with all deployed clients.
- **Serialization Entry Points:**
  - Callers serialize and deserialize through `LiteSerializer`; never hand-write `IFormatter<T>` for standard packet DTOs when `[GenerateFormatter]` applies.
  - Pooled packet deserialization uses `IFillableFormatter<T>` to populate rented instances in place instead of allocating new objects.

## Procedures

### Defining a New Packet or Protocol Frame

1. Inspect existing packets in `DataFrames/` or `ProtocolFrames/` to match base types (`PacketBase<T>`), interfaces (`IPacketStaticOpcode`, `IFixedSizeSerializable` when fixed-size), and layout attributes.
2. Assign a globally unique opcode and contiguous `[SerializeOrder(n)]` attributes starting from `0`; mark transient fields `[SerializeIgnore]`.
3. Confirm `ResetForPool()` resets all mutable state (rely on `PacketSchemaGenerator` or ensure manual overrides satisfy `NALIX107`).
4. Build the project and verify no `NALIX*` serialization or opcode diagnostics fire.

### Modifying Security or Framing Pipelines

1. Route AEAD sealing/opening exclusively through `EnvelopeCipher` and existing primitives in `Nalix.Codec.Security`.
2. Preserve outbound/inbound stage ordering and `LeaseRef` buffer ownership boundaries.
3. Add or run known-answer, round-trip, and tampered-input tests in `tests/Nalix.Codec.Tests`.

## Gotchas

- **Missing generator analyzer reference fails at runtime:** If a project defining `[GenerateFormatter]` packets lacks the analyzer reference to `Nalix.Analyzers.Generators`, `FormatterProvider` throws a missing-formatter error at runtime.
- **Using `IFormatter<T>` instead of `IFillableFormatter<T>` on pooled paths:** Allocating a fresh packet per inbound frame defeats `PacketBase<T>` object pooling on hot paths.
- **Changing HKDF labels or header byte order:** Any change to handshake transcript/proof labels or frame header fields is a wire-breaking protocol change.
