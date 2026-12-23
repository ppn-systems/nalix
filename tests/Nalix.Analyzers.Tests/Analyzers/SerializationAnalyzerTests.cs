// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Serialization;
using Nalix.Analyzers.CodeFixes;
using Nalix.Analyzers.Tests.TestSupport;
using Xunit;
using System.Threading.Tasks;

namespace Nalix.Analyzers.Tests.Analyzers;

public sealed class SerializationAnalyzerTests
{
    [Fact]
    public async Task Analyze_NegativeSerializeOrderMember_ReportsNalix021()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    [SerializeOrder(-1)]
    public int Value { get; set; }
}
""";

        await Verifier<SerializeOrderMissingCodeFixProvider>.VerifyAnalyzerAsync(
            source,
            "NALIX021");
    }

    [Fact]
    public async Task Analyze_ExplicitMemberWithoutSerializeOrder_ReportsNalix013()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class ExplicitPacket
{
    public int A { get; set; }
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsAsync(source, "NALIX013");
    }

    [Fact]
    public async Task Analyze_DuplicateSerializeOrder_ReportsNalix014()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class ExplicitPacket
{
    [SerializeOrder(1)]
    public int A { get; set; }

    [SerializeOrder(1)]
    public int B { get; set; }
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsAsync(source, "NALIX014", "NALIX014");
    }

    [Fact]
    public async Task Analyze_HeaderInBaseAndOrderInDerived_ReportsNoDiagnostic()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public abstract class BasePacket
{
    [SerializeHeader(0)]
    public int Header { get; set; }
}

[SerializePackable(SerializeLayout.Explicit)]
public sealed class DerivedPacket : BasePacket
{
    [SerializeOrder(0)]
    public int Payload { get; set; }
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsAsync(source);
    }

    [Fact]
    public async Task Analyze_SerializeIgnoreWithOrder_ReportsNalix015()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class ExplicitPacket
{
    [SerializeIgnore]
    [SerializeOrder(2)]
    public int A { get; set; }
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsAsync(source, "NALIX015");
    }

    [Fact]
    public async Task Analyze_DynamicSizeOnFixedSizeMember_ReportsNalix016()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class ExplicitPacket
{
    [SerializeOrder(1)]
    [SerializeDynamicSize]
    public int A { get; set; }
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsAsync(source, "NALIX016");
    }

    [Fact]
    public async Task Analyze_NegativeSerializeOrder_ReportsNalix021()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class ExplicitPacket
{
    [SerializeOrder(-1)]
    public int A { get; set; }
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsAsync(source, "NALIX021");
    }

    [Fact]
    public async Task Analyze_LargeSerializeOrderGap_ReportsNalix046()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class ExplicitPacket
{
    [SerializeOrder(1)]
    public int A { get; set; }

    [SerializeOrder(200)]
    public int B { get; set; }
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsAsync(source, "NALIX046");
    }

    [Fact]
    public async Task Analyze_FixedSizeTypeWithDynamicMember_ReportsNalix051()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class FixedType : IFixedSizeSerializable
{
    [SerializeOrder(1)]
    public string Name { get; set; } = string.Empty;

    public static int Size => 10;
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsAsync(source, "NALIX051");
    }

    [Fact]
    public async Task Analyze_FixedSizeTypeWithNullableMembers_ReportsNalix051()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

public enum Mode : byte { A, B }

public sealed class FixedType : IFixedSizeSerializable
{
    public int? Count { get; set; }

    public Mode? Mode { get; set; }

    public static int Size => 8;
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsAsync(source, "NALIX051", "NALIX051");
    }

    [Fact]
    public async Task Analyze_FixedSizeTypeWithCollectionMembers_ReportsNalix051()
    {
        const string source = """
namespace Demo;
using System;
using System.Collections.Generic;
using Nalix.Abstractions.Serialization;

public sealed class FixedType : IFixedSizeSerializable
{
    public List<int> Items { get; set; } = [];

    public Dictionary<int, int> Map { get; set; } = [];

    public Memory<byte> Payload { get; set; }

    public static int Size => 12;
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsAsync(source, "NALIX051", "NALIX051", "NALIX051");
    }

    [Fact]
    public async Task Analyze_FixedSizeTypeWithFixedMembers_ReportsNoDiagnostic()
    {
        const string source = """
namespace Demo;
using System;
using Nalix.Abstractions.Serialization;

public enum Mode : byte { A, B }

public struct Point { public int X; public int Y; }

public sealed class Inner : IFixedSizeSerializable
{
    public int Value { get; set; }

    public static int Size => 4;
}

public sealed class FixedType<T> : IFixedSizeSerializable
{
    private readonly object _gate = new();
    private string _cache = string.Empty;

    public int Count { get; set; }

    public Mode Mode { get; set; }

    public Guid Id { get; set; }

    public DateTime At { get; set; }

    public decimal Amount { get; set; }

    public Point Position { get; set; }

    public Inner Nested { get; set; } = new();

    public T Value { get; set; } = default!;

    [SerializeIgnore]
    public string Label { get; set; } = string.Empty;

    public string this[int index] => _cache;

    public static int Size => 64;
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsAsync(source);
    }

    [Fact]
    public async Task Analyze_FixedSizeTypeWithOrderedPrivateDynamicField_ReportsNalix051()
    {
        const string source = """
namespace Demo;
using System.Collections.Generic;
using Nalix.Abstractions.Serialization;

public sealed class FixedType : IFixedSizeSerializable
{
    [SerializeOrder(0)]
    private List<int> _items = [];

    public static int Size => 4;
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsAsync(source, "NALIX051");
    }

    [Fact]
    public async Task Analyze_ExplicitTypeWithIndexer_ReportsNoDiagnostic()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class IndexedPacket
{
    [SerializeOrder(0)]
    public int[] Items { get; set; } = [];

    public int this[int index] => Items[index];
}
""";

        await AnalyzerTestHarness.AssertDiagnosticIdsAsync(source);
    }

    [Theory]
    [InlineData("public int View => A + 1;")]
    [InlineData("public int View { get => A + 1; }")]
    [InlineData("public int View { get { return A + 1; } }")]
    [InlineData("public partial int View { get; } public partial int View { get => A + 1; }")]
    public async Task Analyze_ExplicitComputedProperty_ReportsNoDiagnostic(string member)
    {
        await AnalyzerTestHarness.AssertDiagnosticIdsAsync(ExplicitLayoutSource(member));
    }

    [Theory]
    [InlineData("public int Other { get; }")]
    [InlineData("public int Other { get; } = 1;")]
    [InlineData("public int Other { get => field; }")]
    [InlineData("public partial int Other { get; } public partial int Other { get => field; }")]
    [InlineData("public int Other { get => A; set => A = value; }")]
    [InlineData("public int Other { get => A; init => A = value; }")]
    [InlineData("public int Other;")]
    public async Task Analyze_ExplicitStoringMemberWithoutOrder_ReportsNalix013(string member)
    {
        await AnalyzerTestHarness.AssertDiagnosticIdsAsync(ExplicitLayoutSource(member), "NALIX013");
    }

    private static string ExplicitLayoutSource(string member) => $$"""
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class ExplicitPacket
{
    [SerializeOrder(1)]
    public int A { get; set; }

    {{member}}
}
""";
}
