// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Serialization;
using Nalix.Analyzers.CodeFixes;
using Nalix.Analyzers.Tests.TestSupport;
using Xunit;
using System.Threading.Tasks;

namespace Nalix.Analyzers.Tests.CodeFixes;

public sealed class SerializeOrderMissingCodeFixTests
{
    [Fact]
    public async Task Fix_MissingSerializeOrderWithSecondAction_AssignsNextOrder()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    [SerializeOrder(0)]
    public int A { get; set; }

    public int Value { get; set; }
}
""";

        const string fixedSource = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    [SerializeOrder(0)]
    public int A { get; set; }

    [SerializeOrder(1)]
    public int Value { get; set; }
}
""";

        await Verifier<SerializeOrderMissingCodeFixProvider>.VerifyCodeFixAsync(
            source,
            fixedSource,
            "NALIX013",
            actionIndex: 1);
    }

    [Fact]
    public async Task Fix_MissingSerializeOrderOnDocumentedMember_KeepsDocCommentAboveAttribute()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    /// <summary>The first value.</summary>
    [SerializeOrder(0)]
    public int A { get; set; }

    /// <summary>The second value.</summary>
    public int Value { get; set; }
}
""";

        const string fixedSource = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    /// <summary>The first value.</summary>
    [SerializeOrder(0)]
    public int A { get; set; }

    /// <summary>The second value.</summary>
    [SerializeOrder(1)]
    public int Value { get; set; }
}
""";

        await Verifier<SerializeOrderMissingCodeFixProvider>.VerifyCodeFixAsync(
            source,
            fixedSource,
            "NALIX013",
            actionIndex: 1);
    }

    [Fact]
    public async Task Fix_MissingSerializeOrder_AddsSerializeIgnore()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    public int Value { get; set; }
}
""";

        const string fixedSource = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    [SerializeIgnore]
    public int Value { get; set; }
}
""";

        await Verifier<SerializeOrderMissingCodeFixProvider>.VerifyCodeFixAsync(
            source,
            fixedSource,
            "NALIX013");
    }

    [Fact]
    public async Task Fix_MissingSerializeOrderWithOrderUsedInBaseType_AssignsOrderUnusedInHierarchy()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public class BaseExample
{
    [SerializeOrder(0)]
    public int X;
}

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example : BaseExample
{
    public int Y;
}
""";

        const string fixedSource = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public class BaseExample
{
    [SerializeOrder(0)]
    public int X;
}

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example : BaseExample
{
    [SerializeOrder(1)]
    public int Y;
}
""";

        await Verifier<SerializeOrderMissingCodeFixProvider>.VerifyCodeFixAsync(
            source,
            fixedSource,
            "NALIX013",
            actionIndex: 1);
        await Verifier<SerializeOrderMissingCodeFixProvider>.VerifyAnalyzerAsync(fixedSource);
    }

    [Fact]
    public async Task Fix_MissingSerializeOrderWithOrderUsedInOtherPartialPart_AssignsOrderUnusedInType()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class Example
{
    [SerializeOrder(0)]
    public int A { get; set; }
}

public sealed partial class Example
{
    public int Value { get; set; }
}
""";

        const string fixedSource = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed partial class Example
{
    [SerializeOrder(0)]
    public int A { get; set; }
}

public sealed partial class Example
{
    [SerializeOrder(1)]
    public int Value { get; set; }
}
""";

        await Verifier<SerializeOrderMissingCodeFixProvider>.VerifyCodeFixAsync(
            source,
            fixedSource,
            "NALIX013",
            actionIndex: 1);
        await Verifier<SerializeOrderMissingCodeFixProvider>.VerifyAnalyzerAsync(fixedSource);
    }

    [Fact]
    public async Task Fix_MissingSerializeOrderWithAttributeSuffixSpelling_AssignsNextOrder()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    [SerializeOrderAttribute(0)]
    public int A { get; set; }

    public int Value { get; set; }
}
""";

        const string fixedSource = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    [SerializeOrderAttribute(0)]
    public int A { get; set; }

    [SerializeOrder(1)]
    public int Value { get; set; }
}
""";

        await Verifier<SerializeOrderMissingCodeFixProvider>.VerifyCodeFixAsync(
            source,
            fixedSource,
            "NALIX013",
            actionIndex: 1);
        await Verifier<SerializeOrderMissingCodeFixProvider>.VerifyAnalyzerAsync(fixedSource);
    }

    [Fact]
    public async Task FixAll_SeveralMembersMissingSerializeOrder_AssignsDistinctOrders()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    [SerializeOrder(0)]
    public int A { get; set; }

    public int B { get; set; }

    public int C { get; set; }
}
""";

        const string fixedSource = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    [SerializeOrder(0)]
    public int A { get; set; }

    [SerializeOrder(1)]
    public int B { get; set; }

    [SerializeOrder(2)]
    public int C { get; set; }
}
""";

        await Verifier<SerializeOrderMissingCodeFixProvider>.VerifyFixAllAsync(
            source,
            fixedSource,
            "NALIX013",
            actionIndex: 1);
        await Verifier<SerializeOrderMissingCodeFixProvider>.VerifyAnalyzerAsync(fixedSource);
    }

    [Fact]
    public async Task FixAll_SeveralMembersMissingSerializeOrder_AddsSerializeIgnoreToEach()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    public int B { get; set; }

    public int C { get; set; }
}
""";

        const string fixedSource = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    [SerializeIgnore]
    public int B { get; set; }

    [SerializeIgnore]
    public int C { get; set; }
}
""";

        await Verifier<SerializeOrderMissingCodeFixProvider>.VerifyFixAllAsync(
            source,
            fixedSource,
            "NALIX013",
            actionIndex: 0);
    }

    [Fact]
    public async Task Fix_MissingSerializeOrderInBaseTypeWithOrdersUsedInDerivedType_AssignsOrderUnusedInDerivedType()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public class BaseExample
{
    [SerializeOrder(0)]
    public int X;

    [SerializeOrder(1)]
    public int Z;
    public int Added;
}

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example : BaseExample
{
    [SerializeOrder(2)]
    public int Y;

    [SerializeOrder(3)]
    public int W;
}
""";

        const string fixedSource = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public class BaseExample
{
    [SerializeOrder(0)]
    public int X;

    [SerializeOrder(1)]
    public int Z;
    [SerializeOrder(4)]
    public int Added;
}

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example : BaseExample
{
    [SerializeOrder(2)]
    public int Y;

    [SerializeOrder(3)]
    public int W;
}
""";

        await Verifier<SerializeOrderMissingCodeFixProvider>.VerifyCodeFixAsync(
            source,
            fixedSource,
            "NALIX013",
            actionIndex: 1);
        await Verifier<SerializeOrderMissingCodeFixProvider>.VerifyAnalyzerAsync(fixedSource);
    }
}
