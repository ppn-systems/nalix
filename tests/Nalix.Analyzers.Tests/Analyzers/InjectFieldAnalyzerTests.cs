// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Threading.Tasks;
using Nalix.Analyzers.Tests.TestSupport;
using Xunit;

namespace Nalix.Analyzers.Tests.Analyzers;

public sealed class InjectFieldAnalyzerTests
{
    [Fact]
    public Task Analyze_ReadOnlyInjectField_ReportsNalix104() => AnalyzerTestHarness.AssertDiagnosticIdsAsync("""
namespace Demo;
using Nalix.Abstractions.Injection;

public sealed class Service { }

public sealed class Holder
{
    [Inject]
    private readonly Service _service = null!;
}
""", "NALIX104");

    [Fact]
    public Task Analyze_ReadOnlyInjectFieldThroughAlias_ReportsNalix104() => AnalyzerTestHarness.AssertDiagnosticIdsAsync("""
namespace Demo;
using Dependency = Nalix.Abstractions.Injection.InjectAttribute;

public sealed class Service { }

public sealed class Holder
{
    [Dependency]
    private readonly Service _service = null!;
}
""", "NALIX104");

    [Fact]
    public Task Analyze_ReadOnlyFieldWithAnotherLibrarysInjectAttribute_ReportsNoDiagnostic() => AnalyzerTestHarness.AssertDiagnosticIdsAsync("""
namespace Demo;

[System.AttributeUsage(System.AttributeTargets.Field)]
public sealed class InjectAttribute : System.Attribute { }

public sealed class Service { }

public sealed class Holder
{
    [Inject]
    private readonly Service _service = null!;
}
""");

    [Fact]
    public Task Analyze_WritableInjectField_ReportsNoDiagnostic() => AnalyzerTestHarness.AssertDiagnosticIdsAsync("""
namespace Demo;
using Nalix.Abstractions.Injection;

public sealed class Service { }

public sealed class Holder
{
    [Inject]
    private Service _service = null!;
}
""");
}
