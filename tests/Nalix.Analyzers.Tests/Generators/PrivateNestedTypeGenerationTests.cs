// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Microsoft.CodeAnalysis;
using Nalix.Analyzers.Generators;
using Nalix.Analyzers.Tests.TestSupport;
using Xunit;

namespace Nalix.Analyzers.Tests.Generators;

/// <summary>
/// A private nested type cannot be named from the top-level code the generators emit (CS0122). The generators must
/// leave it out of that code, as <see cref="InstanceGenerator"/> does, instead of breaking the build.
/// </summary>
public sealed class PrivateNestedTypeGenerationTests
{
    [Fact]
    public void SerializeFormatterGenerator_PrivateNestedType_IsSkippedSoTheOutputCompiles()
    {
        const string source = """
            using Nalix.Abstractions.Serialization;

            namespace GenHarness.PrivateNested;

            public partial class Outer
            {
                [GenerateFormatter]
                private partial struct Inner
                {
                    [SerializeOrder(0)]
                    public int A;
                }
            }
            """;

        AssertCompiles([new SerializeFormatterGenerator()], source);
    }

    [Fact]
    public void PacketSchemaAndRegistryGenerators_PrivateNestedPacket_IsLeftOutOfTopLevelCodeSoTheOutputCompiles()
    {
        const string source = """
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Codec.DataFrames;

            namespace GenHarness.PrivateNested;

            [Packet]
            public sealed partial class PublicPacket : PacketBase<PublicPacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 0x00F3;
            }

            public partial class Outer
            {
                [Packet]
                private sealed partial class HiddenPacket : PacketBase<HiddenPacket>, IPacketStaticOpcode
                {
                    public static ushort StaticOpCode => 0x00F4;
                }
            }
            """;

        GeneratorDriverHarness.Result result = AssertCompiles([new PacketSchemaGenerator(), new PacketRegistryGenerator()], source);

        // The accessible packet is still generated for.
        Assert.Contains(result.GeneratedSources, static s => s.Text.Contains("PublicPacket", System.StringComparison.Ordinal));
    }

    private static GeneratorDriverHarness.Result AssertCompiles(IIncrementalGenerator[] generators, string source)
    {
        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(generators, source);
        GeneratorDriverHarness.AssertNoCompileErrors(result);
        return result;
    }
}
