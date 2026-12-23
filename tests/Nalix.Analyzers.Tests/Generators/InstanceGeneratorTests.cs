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
    public void Generate_InjectableWithRequiredMember_CallsOnlyConstructorThatSetsRequiredMembers()
    {
        const string source = """
            using System.Diagnostics.CodeAnalysis;
            using Nalix.Abstractions.Injection;

            namespace GenHarness.Instance;

            public abstract class NamedBase
            {
                public required string Name { get; init; }
            }

            [Injectable]
            public sealed class RequiredMemberService : NamedBase
            {
                public RequiredMemberService() { }

                [SetsRequiredMembers]
                public RequiredMemberService(string name) => this.Name = name;
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new InstanceGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);

        (string HintName, string Text) generated = result.GeneratedSources.Single();
        Assert.Contains("RequiredMemberService((string)args[0]!)", generated.Text);
        Assert.DoesNotContain("RequiredMemberService()", generated.Text);

        GeneratorDriverHarness.AssertNoCompileErrors(result);
    }

    [Theory]
    [InlineData("[Injectable] public sealed class RequiredOnly { public required int Port; }", "NALIX063")]
    [InlineData("public sealed class RequiredOnly : SingletonBase<RequiredOnly> { public required string Name { get; init; } }", "NALIX065")]
    public void Generate_RequiredMembersWithoutSetsRequiredMembersConstructor_ReportsDiagnosticAndEmitsNothing(string declaration, string expectedId)
    {
        string source = $$"""
            using Nalix.Abstractions.Injection;
            using Nalix.Framework.Injection.DI;

            namespace GenHarness.Instance;

            {{declaration}}
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new InstanceGenerator(), source);

        Assert.Contains(expectedId, result.GeneratorDiagnostics.Select(static d => d.Id));
        Assert.Empty(result.GeneratedSources);
    }

    [Fact]
    public void Generate_SingletonWithRequiredMemberAndSetsRequiredMembersConstructor_EmitsFactoryAndCompiles()
    {
        const string source = """
            using System.Diagnostics.CodeAnalysis;
            using Nalix.Framework.Injection.DI;

            namespace GenHarness.Instance;

            public sealed class RequiredSingleton : SingletonBase<RequiredSingleton>
            {
                [SetsRequiredMembers]
                public RequiredSingleton() => this.Name = "default";

                public required string Name { get; init; }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new InstanceGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        Assert.Contains("RequiredSingleton()", result.GeneratedSources.Single().Text);

        GeneratorDriverHarness.AssertNoCompileErrors(result);
    }

    [Fact]
    public void Generate_AmbiguousConstructors_ReportsNalix064()
    {
        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new InstanceGenerator(), AmbiguousCtorSource);

        string[] ids = [.. result.GeneratorDiagnostics.Select(static d => d.Id)];
        Assert.Contains("NALIX064", ids);
        Assert.Empty(result.GeneratedSources);
    }

    [Fact]
    public void Generate_ConfigConstructorWithSameArgumentShapeAsAnother_ReportsNalix064()
    {
        const string source = """
            using Nalix.Abstractions.Injection;
            using Nalix.Environment.Configuration.Binding;

            namespace GenHarness.Instance.ConfigAmbiguous;

            public sealed partial class SampleConfig : ConfigurationLoader
            {
                public int Port { get; set; } = 80;
            }

            [Injectable]
            public sealed class ConfiguredService
            {
                public ConfiguredService(SampleConfig config, string name) { }
                public ConfiguredService(string name) { }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new InstanceGenerator(), source);

        // The configuration parameter is resolved from ConfigurationManager and takes no argument, so both
        // constructors are called with the same single string argument: the activator cannot tell them apart.
        string[] ids = [.. result.GeneratorDiagnostics.Select(static d => d.Id)];
        Assert.Contains("NALIX064", ids);
    }

    [Fact]
    public void Generate_ConfigConstructorAndConstructorWithMoreArguments_IsNotAmbiguous()
    {
        const string source = """
            using Nalix.Abstractions.Injection;
            using Nalix.Environment.Configuration.Binding;

            namespace GenHarness.Instance.ConfigDistinct;

            public sealed partial class SampleConfig : ConfigurationLoader
            {
                public int Port { get; set; } = 80;
            }

            [Injectable]
            public sealed class ConfiguredService
            {
                public ConfiguredService(SampleConfig config, object state) { }
                public ConfiguredService(object first, object second) { }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new InstanceGenerator(), source);

        // One constructor takes one argument (the configuration is resolved), the other two, so the activator
        // picks by argument count and both can be called.
        Assert.DoesNotContain("NALIX064", result.GeneratorDiagnostics.Select(static d => d.Id));
        string text = result.GeneratedSources.Single().Text;
        Assert.Contains("case 1:", text);
        Assert.Contains("case 2:", text);
        GeneratorDriverHarness.AssertNoCompileErrors(result);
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
