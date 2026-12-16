// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Serialization;
using Nalix.Analyzers.CodeFixes;
using Nalix.Analyzers.Tests.TestSupport;
using Xunit;
using System.Threading.Tasks;

namespace Nalix.Analyzers.Tests.CodeFixes;

public sealed class DuplicateSerializeOrderCodeFixTests
{
    [Fact]
    public async Task Fix_DuplicateSerializeOrder_RenumbersDuplicateMember()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    [SerializeOrder(0)]
    public int A { get; set; }

    [SerializeOrder(0)]
    public int B { get; set; }
}
""";

        const string fixedSource = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    [SerializeOrder(1)]
    public int A { get; set; }

    [SerializeOrder(0)]
    public int B { get; set; }
}
""";

        await Verifier<DuplicateSerializeOrderCodeFixProvider>.VerifyCodeFixAsync(
            source,
            fixedSource,
            "NALIX014");
    }

    [Fact]
    public async Task Fix_DuplicateSerializeOrderWithOrdersUsedInBaseType_AssignsOrderUnusedInHierarchy()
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
}

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example : BaseExample
{
    [SerializeOrder(0)]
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

    [SerializeOrder(1)]
    public int Z;
}

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example : BaseExample
{
    [SerializeOrder(2)]
    public int Y;
}
""";

        await Verifier<DuplicateSerializeOrderCodeFixProvider>.VerifyCodeFixWithSyntheticDiagnosticAsync(
            source,
            fixedSource,
            "NALIX014",
            "Member 'Y' uses SerializeOrder 0, which is already used by another member in type 'Example'",
            "Y;");
        await Verifier<DuplicateSerializeOrderCodeFixProvider>.VerifyAnalyzerAsync(fixedSource);
    }

    [Fact]
    public async Task Fix_DuplicateSerializeOrderWithAttributeSuffixSpelling_RenumbersDuplicateMember()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    [SerializeOrderAttribute(0)]
    public int A { get; set; }

    [SerializeOrderAttribute(0)]
    public int B { get; set; }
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

    [SerializeOrderAttribute(1)]
    public int B { get; set; }
}
""";

        await Verifier<DuplicateSerializeOrderCodeFixProvider>.VerifyCodeFixWithSyntheticDiagnosticAsync(
            source,
            fixedSource,
            "NALIX014",
            "Member 'B' uses SerializeOrder 0, which is already used by another member in type 'Example'",
            "B { get; set; }");
        await Verifier<DuplicateSerializeOrderCodeFixProvider>.VerifyAnalyzerAsync(fixedSource);
    }

    [Fact]
    public async Task FixAll_ThreeMembersSharingOneOrder_LeavesNoDuplicates()
    {
        const string source = """
namespace Demo;
using Nalix.Abstractions.Serialization;

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example
{
    [SerializeOrder(0)]
    public int A { get; set; }

    [SerializeOrder(0)]
    public int B { get; set; }

    [SerializeOrder(0)]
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

        await Verifier<DuplicateSerializeOrderCodeFixProvider>.VerifyFixAllAsync(
            source,
            fixedSource,
            "NALIX014",
            actionIndex: 0);
        await Verifier<DuplicateSerializeOrderCodeFixProvider>.VerifyAnalyzerAsync(fixedSource);
    }

    [Fact]
    public async Task Fix_DuplicateSerializeOrderOnBaseMemberWithOrdersUsedInDerivedType_AssignsOrderUnusedInDerivedType()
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
}

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example : BaseExample
{
    [SerializeOrder(1)]
    public int Y;

    [SerializeOrder(2)]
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

    [SerializeOrder(3)]
    public int Z;
}

[SerializePackable(SerializeLayout.Explicit)]
public sealed class Example : BaseExample
{
    [SerializeOrder(1)]
    public int Y;

    [SerializeOrder(2)]
    public int W;
}
""";

        await Verifier<DuplicateSerializeOrderCodeFixProvider>.VerifyCodeFixWithSyntheticDiagnosticAsync(
            source,
            fixedSource,
            "NALIX014",
            "Member 'Z' uses SerializeOrder 1, which is already used by another member in type 'Example'",
            "Z;");
        await Verifier<DuplicateSerializeOrderCodeFixProvider>.VerifyAnalyzerAsync(fixedSource);
    }
}
