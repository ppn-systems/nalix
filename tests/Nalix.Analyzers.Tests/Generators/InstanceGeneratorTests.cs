// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Linq;
using Nalix.Analyzers.Generators;
using Nalix.Analyzers.Tests.TestSupport;
using Xunit;

namespace Nalix.Analyzers.Tests.Generators;

/// <summary>
/// Layer 1 (generator-output) tests for <see cref="InstanceGenerator"/>.
/// </summary>
public sealed class InstanceGeneratorTests
{
    private const string InjectableSource = """
        using Nalix.Abstractions.Injection;

        namespace GenHarness.Instance;

        [Injectable]
        public sealed class InjectableService
        {
            public InjectableService() { }
        }
        """;

    private const string SingletonSource = """
        using Nalix.Framework.Injection.DI;

        namespace GenHarness.Instance;

        public sealed class MySingleton : SingletonBase<MySingleton>
        {
            public MySingleton() { }
        }
        """;

    private const string SingletonMissingParameterlessCtorSource = """
        using Nalix.Framework.Injection.DI;

        namespace GenHarness.Instance;

        public sealed class BadSingleton : SingletonBase<BadSingleton>
        {
            public BadSingleton(int seed) { }
        }
        """;

    private const string AmbiguousCtorSource = """
        using Nalix.Abstractions.Injection;

        namespace GenHarness.Instance;

        [Injectable]
        public sealed class AmbiguousService
        {
            public AmbiguousService(object a) { }
            public AmbiguousService(string b) { }
        }
        """;

    [Fact]
    public void Generate_InjectableService_EmitsActivator()
    {
        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new InstanceGenerator(), InjectableSource);

        Assert.Empty(result.GeneratorDiagnostics);

        (string HintName, string Text) source = result.GeneratedSources.Single();
        Assert.Contains("RegisterActivator", source.Text);
        Assert.Contains("InjectableService", source.Text);

        GeneratorDriverHarness.AssertNoCompileErrors(result);
    }

    [Fact]
    public void Generate_SingletonBaseSubclass_EmitsFactory()
    {
        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new InstanceGenerator(), SingletonSource);

        Assert.Empty(result.GeneratorDiagnostics);

        (string HintName, string Text) source = result.GeneratedSources.Single();
        Assert.Contains("SingletonActivatorCache", source.Text);
        Assert.Contains("MySingleton", source.Text);

        GeneratorDriverHarness.AssertNoCompileErrors(result);
    }

    [Theory]
    [InlineData("[Injectable] private sealed class Hidden { public Hidden() { } }")]
    [InlineData("[Injectable] protected sealed class Hidden { public Hidden() { } }")]
    [InlineData("[Injectable] private protected sealed class Hidden { public Hidden() { } }")]
    [InlineData("private static class Inner { [Injectable] public sealed class Hidden { public Hidden() { } } }")]
    [InlineData("protected sealed class Hidden : SingletonBase<Hidden> { public Hidden() { } }")]
    [InlineData("private protected sealed class Hidden : SingletonBase<Hidden> { public Hidden() { } }")]
    public void Generate_NestedTypeInaccessibleFromGeneratedCode_SkipsTypeAndCompiles(string nestedDeclaration)
    {
        string source = $$"""
            using Nalix.Abstractions.Injection;
            using Nalix.Framework.Injection.DI;

            namespace GenHarness.Instance;

            [Injectable]
            public sealed class VisibleService
            {
                public VisibleService() { }
            }

            public class Container
            {
                {{nestedDeclaration}}
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new InstanceGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);

        (string HintName, string Text) generated = result.GeneratedSources.Single();
        Assert.Contains("VisibleService", generated.Text);
        Assert.DoesNotContain("Hidden", generated.Text);

        GeneratorDriverHarness.AssertNoCompileErrors(result);
    }

    [Fact]
    public void Generate_SingletonWithoutParameterlessCtor_ReportsNalix065()
    {
        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new InstanceGenerator(), SingletonMissingParameterlessCtorSource);

        string[] ids = [.. result.GeneratorDiagnostics.Select(static d => d.Id)];
        Assert.Contains("NALIX065", ids);
        Assert.Empty(result.GeneratedSources);
    }

    [Fact]
    public void Generate_AmbiguousConstructors_ReportsNalix064()
    {
        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new InstanceGenerator(), AmbiguousCtorSource);

        string[] ids = [.. result.GeneratorDiagnostics.Select(static d => d.Id)];
        Assert.Contains("NALIX064", ids);
        Assert.Empty(result.GeneratedSources);
    }

    [Theory]
    [InlineData("my-app", "namespace my_app.AutoGenerated;")]
    [InlineData("2048", "namespace _2048.AutoGenerated;")]
    [InlineData("Game.event", "namespace Game.@event.AutoGenerated;")]
    [InlineData("Contoso.Net-Core.1st", "namespace Contoso.Net_Core._1st.AutoGenerated;")]
    public void Generate_AssemblyNameThatIsNotANamespace_EmitsValidNamespaceAndCompiles(string assemblyName, string expectedNamespace)
    {
        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new InstanceGenerator(), InjectableSource, assemblyName);

        Assert.Empty(result.GeneratorDiagnostics);

        (string HintName, string Text) source = result.GeneratedSources.Single();
        Assert.Contains(expectedNamespace, source.Text);

        GeneratorDriverHarness.AssertNoCompileErrors(result);
    }

    [Fact]
    public void Generate_SameSourceTwice_EmitsIdenticalOutput() =>
        GeneratorDriverHarness.AssertDeterministic(new InstanceGenerator(), InjectableSource);
}
