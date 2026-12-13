// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Globalization;
using System.Linq;
using Nalix.Analyzers.Generators;
using Nalix.Analyzers.Tests.TestSupport;
using Xunit;

namespace Nalix.Analyzers.Tests.Generators;

/// <summary>
/// Layer 1 (generator-output) tests for <see cref="ConfigurationGenerator"/>.
/// </summary>
public sealed class ConfigurationGeneratorTests
{
    private const string ConfigSource = """
        using Nalix.Abstractions;
        using Nalix.Abstractions.Validation;
        using Nalix.Environment.Configuration.Binding;

        namespace GenHarness.Config;

        [IniComment("Sample section")]
        public sealed partial class SampleConfig : ConfigurationLoader
        {
            [IniComment("Timeout in seconds")]
            [ValueRange(1, 100)]
            public int Timeout { get; set; } = 10;

            public string Name { get; set; } = "default";
        }
        """;

    [Fact]
    public void Generate_ConfigurationLoaderSubclass_EmitsBindingMembers()
    {
        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new ConfigurationGenerator(), ConfigSource);

        Assert.Empty(result.GeneratorDiagnostics);

        (string HintName, string Text) source = result.GeneratedSources.Single();
        Assert.Contains("BindProperties", source.Text);
        Assert.Contains("CopyPropertiesTo", source.Text);
        Assert.Contains("ValidateDataAnnotations", source.Text);
        Assert.Contains("Timeout", source.Text);

        GeneratorDriverHarness.AssertNoCompileErrors(result);
    }

    [Fact]
    public void Generate_ClassNotDerivedFromConfigurationLoader_EmitsNothing()
    {
        const string source = """
            namespace GenHarness.Config.Empty;

            public sealed class NotAConfig
            {
                public int Value { get; set; }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new ConfigurationGenerator(), source);

        Assert.Empty(result.GeneratedSources);
        Assert.Empty(result.GeneratorDiagnostics);
    }

    [Fact]
    public void Generate_NumericPropertyDefault_WritesWithInvariantCulture()
    {
        const string source = """
            using Nalix.Environment.Configuration.Binding;

            namespace GenHarness.Config.Culture;

            public sealed partial class FractionConfig : ConfigurationLoader
            {
                public double Ratio { get; set; } = 0.5;
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new ConfigurationGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);

        // IniConfig.GetDouble parses with the invariant culture, so the default must be written with it too.
        (string HintName, string Text) generated = result.GeneratedSources.Single();
        Assert.Contains(
            "configFile.WriteValue(section, \"Ratio\", global::System.Convert.ToString(this.Ratio, global::System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty);",
            generated.Text);
        Assert.DoesNotContain("this.Ratio.ToString()", generated.Text);

        GeneratorDriverHarness.AssertNoCompileErrors(result);
    }

    [Fact]
    public void Generate_FractionalValueRangeUnderCommaDecimalCulture_EmitsInvariantLiterals()
    {
        const string source = """
            using Nalix.Abstractions.Validation;
            using Nalix.Environment.Configuration.Binding;

            namespace GenHarness.Config.RangeCulture;

            public sealed partial class RatioConfig : ConfigurationLoader
            {
                [ValueRange(0.5, 1.5)]
                public double Ratio { get; set; } = 1.0;
            }
            """;

        CultureInfo previous = CultureInfo.CurrentCulture;
        GeneratorDriverHarness.Result result;
        try
        {
            // The compiler runs generators under the developer's own culture; de-DE writes 0.5 as "0,5".
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            result = GeneratorDriverHarness.Run(new ConfigurationGenerator(), source);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }

        Assert.Empty(result.GeneratorDiagnostics);

        (string HintName, string Text) generated = result.GeneratedSources.Single();
        Assert.Contains("this.Ratio < 0.5d || this.Ratio > 1.5d", generated.Text);
        Assert.Contains("Ratio must be between 0.5 and 1.5.", generated.Text);

        GeneratorDriverHarness.AssertNoCompileErrors(result);
    }

    [Fact]
    public void Generate_SameSourceTwice_EmitsIdenticalOutput() =>
        GeneratorDriverHarness.AssertDeterministic(new ConfigurationGenerator(), ConfigSource);
}
