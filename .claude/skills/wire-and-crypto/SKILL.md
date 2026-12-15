---
name: wire-and-crypto
description: >-
  Use when defining or changing packets, protocol frames, LiteSerializer formatters,
  BufferLease payload ownership, frame compression/encryption pipelines, or cryptographic
  primitives across Nalix.Abstractions, Nalix.Environment, Nalix.Codec, and Nalix.Framework.
---

# Wire Format, Memory Leases & Cryptography

Covers packet layout (`SerializationMember.cs`), `LiteSerializer`, `FrameTransformer`, `BufferLease` / `ObjectPoolManager`, and `Nalix.Codec.Security`.

## Non-negotiables — Packet & Wire Layout

- **Packet Shape:** Application packets are `public sealed partial class TPacket : PacketBase<TPacket>, IPacketStaticOpcode` decorated with `[Packet]`, `[GenerateFormatter]`, and `[SerializePackable(SerializeLayout.Explicit)]` (plus `IFixedSizeSerializable` only when every wire member has a compile-time fixed width). Forgetting `partial` prevents `PacketSchemaGenerator` from emitting `Length` and `ResetForPool()`.
- **How `SerializationMember.Resolve` (`analyzers/Nalix.Analyzers.Generators/Internal/SerializationMember.cs`) actually orders fields:**
  1. Members carrying `[SerializeHeader(n)]` come **first**, sorted ascending by `n`.
  2. All remaining non-ignored payload members come **second**, sorted ascending by `[SerializeOrder(n)]` — **and any unattributed `public` or `internal` field/property is INCLUDED automatically with sort key `int.MaxValue`!**
  3. **`[SerializeOrder(n)]` is a relative sort key, not an array slot:** numeric gaps (`0, 2`) do not emit empty bytes on the wire, **duplicates (`NALIX014`) are a real bug** (tie-broken by declaration order, so reordering properties swaps wire bytes), and **forgetting `[SerializeIgnore]` on a transient `public`/`internal` property silently appends it to the wire payload!**
  4. An explicit serialization attribute on a member overrides `[SerializeIgnore]` inherited from a backing field (preserving `FrameBase.Header`), whereas `[SerializeIgnore]` on the property or its `_name`/`_camelName` backing field excludes unattributed wrappers.
- **Wire Compatibility:** The wire format is positional (`opcode` + back-to-back fields, no field tags). Never reorder `[SerializeOrder]`, never change an existing field's type (including `T` ↔ `T?`, since `Nullable<T>` prepends a 1-byte presence flag), and never reuse or collide `StaticOpCode` (`NALIX068`, `NALIX106`).
- **Pooled Deserialization & Payload Fields:**
  - Use `IFillableFormatter<T>` on pooled packet paths to populate rented instances in place instead of allocating via `IFormatter<T>`.
  - Packet payload properties typed `BufferLease` eliminate the per-message `byte[]` server allocation (`0 B` payload alloc), transferring lease ownership to the receiver, which **must** release it (suited to gateways, tunnels, and media relays rather than ordinary DTOs).
  - Do not hand-write `Length` or `ResetForPool()` on `PacketBase<T>` unless custom cleanup is required; overriding `ResetForPool()` suppresses the generated reset, so call `base.ResetForPool()` and reset every mutable field (`NALIX107`).

## Non-negotiables — Frame Pipeline & Cryptography

- **Immutable Pipeline Order:** Outbound is strictly **serialize → compress (LZ4) → encrypt (AEAD)**; inbound is **decrypt → decompress → deserialize**. `FrameTransformer`, `FrameCipher`, and `FrameCompression` accept `LeaseRef` inputs (`src.AsRef()`), never raw owning `IBufferLease`.
- **Nonce Exclusivity:** Never generate AEAD nonces outside `EnvelopeCipher`; counter/uniqueness state belongs solely to the cipher engine.
- **X25519 Handshake (`HandshakeX25519`):**
  - Combines **EE** (ephemeral-ephemeral, forward secrecy) + **SE** (static-ephemeral, server identity pinning) via HKDF-Extract.
  - Abort immediately with `DECRYPTION_FAILED` if either EE or SE evaluates to all-zero bytes.
  - `ZeroMemory` all intermediate EE, SE, and master secret buffers immediately after derivation, and never compare secret-named buffers with non-constant-time `SequenceEqual` (`NALIX117`).
  - Handshake HKDF proof labels (e.g. `"nalix-handshake/server-proof"`) are wire constants — changing a single byte breaks every existing client.
- **No Non-Crypto Hashes for Security:** `XxHash32` (`Nalix.Environment`) and `Fnv1a` (`Generators`) are strictly non-cryptographic; use primitives in `Nalix.Codec.Security` (ChaCha20-Poly1305 / AES-GCM / Keccak256 / SHA-256 / HKDF) for security checks.

## Detail Reference — Load When Needed

| Trigger | Reference file |
| :--- | :--- |
| Touching `BufferLease`, `LeaseRef`, `[Borrowed]`, `FragmentAssembler`, `SequenceCounter`, `ObjectPoolManager`, `BufferPoolManager`, or Snowflake IDs | `reference/buffer-lease-and-pooling.md` |
