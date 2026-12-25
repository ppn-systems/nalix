// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Analyzers.Generators;
using Nalix.Analyzers.Tests.TestSupport;
using Xunit;

namespace Nalix.Analyzers.Tests.Generators;

/// <summary>
/// Packets that carry types of another assembly, built as two real assemblies and run: what <c>Length</c> says is
/// compared with what the formatters write.
/// </summary>
public sealed class PacketSchemaCrossAssemblyTests
{
    private const string Library = """
        using System;
        using System.Diagnostics.CodeAnalysis;
        using Nalix.Abstractions.Serialization;

        namespace Lib;

        internal struct Secret { public long A; public long B; }

        [GenerateFormatter]
        public struct LibStruct
        {
            [SerializeOrder(0)] public byte Tag;
            [SerializeOrder(1)] internal Secret Hidden;

            public static LibStruct Make() => new() { Tag = 1, Hidden = new Secret { A = 2, B = 3 } };
        }

        [GenerateFormatter]
        public sealed class LibClass
        {
            [SerializeOrder(0)] public byte Tag;
            // Protected: the compiler shows a consumer no internal member of a class at all.
            [SerializeOrder(1)] protected internal string Note = "";

            public static LibClass Create() => new();

            public static LibClass Make() => new() { Tag = 1, Note = "note" };
        }

        [Experimental("LIB001")]
        public struct ExperimentalRaw { public byte A; public long B; }

        [Obsolete("old")]
        public struct ObsoleteRaw { public byte A; public long B; }

        #pragma warning disable LIB001, CS0618
        [GenerateFormatter]
        public struct MarkedStruct
        {
            [SerializeOrder(0)] public ExperimentalRaw Experimental;
            [SerializeOrder(1)] public ObsoleteRaw Obsolete;
        }
        #pragma warning restore LIB001, CS0618
        """;

    [Theory]
    [InlineData("Lib.LibStruct", "Lib.LibStruct.Make()")]
    [InlineData("Lib.LibStruct?", "Lib.LibStruct.Make()")]
    [InlineData("Lib.LibStruct[]", "new[] { Lib.LibStruct.Make(), Lib.LibStruct.Make() }")]
    [InlineData("List<Lib.LibStruct>", "new List<Lib.LibStruct> { Lib.LibStruct.Make(), Lib.LibStruct.Make() }")]
    [InlineData("Lib.LibClass", "Lib.LibClass.Make()")]
    public void Length_TypeWithInternalMembersOfAnotherAssembly_EqualsTheBytesWritten(string memberType, string value)
    {
        (IPacket packet, int staticSize) = BuildAndCreate(memberType, value, fixedSize: false);

        AssertSizes(packet, staticSize);
    }

    [Fact]
    public void Size_FixedSizePacketWithInternalMembersOfAnotherAssembly_EqualsTheBytesWritten()
    {
        (IPacket packet, int staticSize) = BuildAndCreate("Lib.LibStruct", "Lib.LibStruct.Make()", fixedSize: true);

        AssertSizes(packet, staticSize);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Generate_ObsoleteAndExperimentalStructsOfAnotherAssembly_CompileWithWarningsAsErrors(bool fixedSize)
    {
        GeneratorDriverHarness.Result result = RunConsumer(BuildLibrary(), "Lib.MarkedStruct", "default", fixedSize);

        ImmutableArray<Diagnostic> diagnostics = result.OutputCompilation
            .WithOptions(result.OutputCompilation.Options.WithGeneralDiagnosticOption(ReportDiagnostic.Error))
            .GetDiagnostics();

        Assert.DoesNotContain(diagnostics, static d => d.Severity >= DiagnosticSeverity.Warning);
    }

    private static void AssertSizes(IPacket packet, int staticSize)
    {
        byte[] written = packet.Serialize();

        Assert.Equal(written.Length, packet.Length);
        Assert.Equal(packet.Length, packet.Serialize(new byte[packet.Length]));
        Assert.InRange(staticSize, 1, written.Length);
    }

    // The library names its own [Experimental] struct, as one with <NoWarn>LIB001</NoWarn> does.
    private static byte[] BuildLibrary()
    {
        CSharpCompilation library = GeneratorDriverHarness.Run(new SerializeFormatterGenerator(), Library, "Lib").OutputCompilation;

        return GeneratorDriverHarness.Emit(library.WithOptions(library.Options.WithSpecificDiagnosticOptions(
            ImmutableDictionary<string, ReportDiagnostic>.Empty.Add("LIB001", ReportDiagnostic.Suppress))));
    }

    private static GeneratorDriverHarness.Result RunConsumer(byte[] library, string memberType, string value, bool fixedSize)
    {
        string source = $$"""
            #nullable enable
            using System.Collections.Generic;
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Abstractions.Serialization;
            using Nalix.Codec.DataFrames;

            namespace App;

            [Packet]
            [GenerateFormatter]
            [SerializePackable(SerializeLayout.Explicit)]
            public sealed partial class P : PacketBase<P>, IPacketStaticOpcode{{(fixedSize ? ", IFixedSizeSerializable" : "")}}
            {
                public static ushort StaticOpCode => 6501;

                [SerializeOrder(0)] public {{memberType}} Value { get; set; } = default!;

                public static P Make() => new() { Value = {{value}} };

                public static int ReadStaticSize() => PacketSchema<P>.StaticSize;
            }
            """;

        return GeneratorDriverHarness.RunReferencing(
            [new SerializeFormatterGenerator(), new PacketSchemaGenerator()], source, library, "App");
    }

    private static (IPacket Packet, int StaticSize) BuildAndCreate(string memberType, string value, bool fixedSize)
    {
        byte[] library = BuildLibrary();
        byte[] consumer = GeneratorDriverHarness.Emit(RunConsumer(library, memberType, value, fixedSize).OutputCompilation);

        AssemblyLoadContext context = new("two-assemblies", isCollectible: true);
        Assembly lib = context.LoadFromStream(new MemoryStream(library));
        Assembly app = context.LoadFromStream(new MemoryStream(consumer));
        foreach (Module module in lib.GetModules().Concat(app.GetModules()))
        {
            System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(module.ModuleHandle);
        }

        Type type = app.GetType("App.P", throwOnError: true)!;
        IPacket packet = (IPacket)type.GetMethod("Make")!.Invoke(null, null)!;
        return (packet, (int)type.GetMethod("ReadStaticSize")!.Invoke(null, null)!);
    }
}
