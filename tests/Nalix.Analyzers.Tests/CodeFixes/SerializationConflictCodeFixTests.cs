// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Threading.Tasks;
using Nalix.Analyzers.CodeFixes;
using Nalix.Analyzers.Tests.TestSupport;
using Xunit;

namespace Nalix.Analyzers.Tests.CodeFixes;

public sealed class SerializationConflictCodeFixTests
{
    [Fact]
    public async Task Fix_SerializeIgnoreWithSerializeOrder_RemovesSerializeOrder()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    [SerializeIgnore, SerializeOrder(1)]
    public int A { get; set; }
}
""";

        const string fixedSource = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    [SerializeIgnore]
    public int A { get; set; }
}
""";

        await Verifier<SerializationConflictCodeFixProvider>.VerifyCodeFixAsync(
            source,
            fixedSource,
            "NALIX015");
        await Verifier<SerializationConflictCodeFixProvider>.VerifyAnalyzerAsync(fixedSource);
    }

    [Fact]
    public async Task Fix_SerializeOrderWithAttributeSuffixSpelling_RemovesSerializeOrder()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    [SerializeIgnore, SerializeOrderAttribute(1)]
    public int A;
}
""";

        const string fixedSource = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    [SerializeIgnore]
    public int A;
}
""";

        await Verifier<SerializationConflictCodeFixProvider>.VerifyCodeFixAsync(
            source,
            fixedSource,
            "NALIX015");
        await Verifier<SerializationConflictCodeFixProvider>.VerifyAnalyzerAsync(fixedSource);
    }

    [Fact]
    public async Task Fix_SerializeOrderWithQualifiedAttributeSuffixSpelling_RemovesSerializeOrder()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    [SerializeIgnore, Nalix.Abstractions.Serialization.SerializeOrderAttribute(1)]
    public int A { get; set; }
}
""";

        const string fixedSource = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    [SerializeIgnore]
    public int A { get; set; }
}
""";

        await Verifier<SerializationConflictCodeFixProvider>.VerifyCodeFixAsync(
            source,
            fixedSource,
            "NALIX015");
        await Verifier<SerializationConflictCodeFixProvider>.VerifyAnalyzerAsync(fixedSource);
    }

    [Fact]
    public async Task Fix_SerializeOrderWithAliasName_RemovesSerializeOrder()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;
using Order = Nalix.Abstractions.Serialization.SerializeOrderAttribute;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    [SerializeIgnore, Order(1)]
    public int A { get; set; }
}
""";

        const string fixedSource = """
namespace Demo;
using Nalix.Abstractions.Serialization;
using Order = Nalix.Abstractions.Serialization.SerializeOrderAttribute;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    [SerializeIgnore]
    public int A { get; set; }
}
""";

        await Verifier<SerializationConflictCodeFixProvider>.VerifyCodeFixAsync(
            source,
            fixedSource,
            "NALIX015");
        await Verifier<SerializationConflictCodeFixProvider>.VerifyAnalyzerAsync(fixedSource);
    }

    [Fact]
    public async Task Fix_UnrelatedAttributeNamedSerializeOrder_KeepsUnrelatedAttribute()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[System.AttributeUsage(System.AttributeTargets.All)]
public sealed class SerializeOrder : System.Attribute { }

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    [SerializeIgnore, Demo.SerializeOrder, SerializeOrderAttribute(1)]
    public int A { get; set; }
}
""";

        const string fixedSource = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[System.AttributeUsage(System.AttributeTargets.All)]
public sealed class SerializeOrder : System.Attribute { }

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    [SerializeIgnore, Demo.SerializeOrder]
    public int A { get; set; }
}
""";

        await Verifier<SerializationConflictCodeFixProvider>.VerifyCodeFixAsync(
            source,
            fixedSource,
            "NALIX015");
        await Verifier<SerializationConflictCodeFixProvider>.VerifyAnalyzerAsync(fixedSource);
    }

    [Fact]
    public async Task Fix_SerializeOrderAttributeInOwnList_RemovesWholeList()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    [SerializeIgnore]
    [SerializeOrderAttribute(1)]
    public int A { get; set; }
}
""";

        const string fixedSource = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    [SerializeIgnore]
    public int A { get; set; }
}
""";

        await Verifier<SerializationConflictCodeFixProvider>.VerifyCodeFixAsync(
            source,
            fixedSource,
            "NALIX015");
        await Verifier<SerializationConflictCodeFixProvider>.VerifyAnalyzerAsync(fixedSource);
    }

    [Fact]
    public async Task Fix_SerializeOrderListBelowDocComment_KeepsDocComment()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    /// <summary>The first value.</summary>
    [SerializeOrder(1)]
    [SerializeIgnore]
    public int A { get; set; }
}
""";

        const string fixedSource = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    /// <summary>The first value.</summary>
    [SerializeIgnore]
    public int A { get; set; }
}
""";

        await Verifier<SerializationConflictCodeFixProvider>.VerifyCodeFixAsync(
            source,
            fixedSource,
            "NALIX015");
    }

    [Fact]
    public async Task Fix_SerializeOrderOnSameLineAsField_KeepsDocCommentAndIndentation()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    /// <summary>The first value.</summary>
    [SerializeIgnore]
    [SerializeOrder(1)] public int A;
}
""";

        const string fixedSource = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    /// <summary>The first value.</summary>
    [SerializeIgnore]
    public int A;
}
""";

        await Verifier<SerializationConflictCodeFixProvider>.VerifyCodeFixAsync(
            source,
            fixedSource,
            "NALIX015");
    }
}
