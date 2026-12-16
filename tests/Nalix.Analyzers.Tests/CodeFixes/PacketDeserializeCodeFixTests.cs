// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Analyzers.CodeFixes;
using Nalix.Analyzers.Tests.TestSupport;
using Xunit;
using System.Threading.Tasks;

namespace Nalix.Analyzers.Tests.CodeFixes;

public sealed class PacketDeserializeCodeFixTests
{
    [Fact]
    public async Task Fix_GenericPacketMissingSpanDeserialize_UsesConstructedPacketType()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Networking.Packets;

public sealed class EnvelopePacket<TPayload> : IPacket
{
    public static EnvelopePacket<TPayload> Deserialize(byte[] buffer) => new();
}
""";

        const string fixedSource = """
namespace Demo;
using Nalix.Abstractions.Networking.Packets;

public sealed class EnvelopePacket<TPayload> : IPacket
{
    public static EnvelopePacket<TPayload> Deserialize(byte[] buffer) => new();
    public static EnvelopePacket<TPayload> Deserialize(ReadOnlySpan<byte> buffer) => throw new global::System.NotImplementedException();
}
""";

        await Verifier<PacketDeserializeCodeFixProvider>.VerifyCodeFixAsync(source, fixedSource, "NALIX052");
    }

    [Fact]
    public async Task Fix_GenericPacketBaseMissingDeserialize_UsesConstructedPacketType()
    {
        const string source = """
namespace Demo;
using Nalix.Codec.DataFrames;

public sealed class EnvelopePacket<TPayload> : PacketBase<EnvelopePacket<TPayload>>, IPacketStaticOpcode
{
    public static ushort StaticOpCode => 9999;
}
""";

        const string fixedSource = """
namespace Demo;
using Nalix.Codec.DataFrames;

public sealed class EnvelopePacket<TPayload> : PacketBase<EnvelopePacket<TPayload>>, IPacketStaticOpcode
{
    public static ushort StaticOpCode => 9999;

    public static new EnvelopePacket<TPayload> Deserialize(ReadOnlySpan<byte> buffer) => PacketBase<EnvelopePacket<TPayload>>.Deserialize(buffer);
}
""";

        await Verifier<PacketDeserializeCodeFixProvider>.VerifyCodeFixWithSyntheticDiagnosticAsync(
            source,
            fixedSource,
            "NALIX012",
            "Packet type 'EnvelopePacket' inherits from PacketBase<EnvelopePacket> but no accessible 'public static EnvelopePacket Deserialize(ReadOnlySpan<byte>)' was found in its inheritance chain",
            "EnvelopePacket");
    }
}
