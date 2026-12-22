// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using Nalix.Analyzers.Generators;
using Nalix.Analyzers.Tests.TestSupport;
using Nalix.Environment.Configuration.Binding;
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
    public void Generate_PropertyOfUnsupportedType_IsLeftOutSoTheOutputCompiles()
    {
        const string source = """
            using Nalix.Environment.Configuration.Binding;

            namespace GenHarness.Config.Unsupported;

            public sealed partial class MixedConfig : ConfigurationLoader
            {
                public int? Port { get; set; }

                public System.Uri? Endpoint { get; set; }

                public string[] Names { get; set; } = [];

                public object? Anything { get; set; }

                public int Timeout { get; set; } = 10;
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new ConfigurationGenerator(), source);

        // Each unsupported type used to fall back to GetString and assign the string to the property (CS0029).
        GeneratorDriverHarness.AssertNoCompileErrors(result);
        string text = result.GeneratedSources.Single().Text;
        Assert.Contains("\"Timeout\"", text);
        Assert.Contains("\"Anything\"", text);
        Assert.DoesNotContain("\"Port\"", text);
        Assert.DoesNotContain("\"Endpoint\"", text);
        Assert.DoesNotContain("\"Names\"", text);
    }

    [Fact]
    public void Generate_OwnTypeNamedTimeSpanOrGuid_IsLeftOutSoTheOutputCompiles()
    {
        const string source = """
            using Nalix.Environment.Configuration.Binding;

            namespace GenHarness.Config.Shadowed;

            public readonly struct TimeSpan { }

            public sealed class Guid { }

            public sealed partial class WindowConfig : ConfigurationLoader
            {
                public TimeSpan Window { get; set; }

                public Guid? Owner { get; set; }

                public System.TimeSpan Delay { get; set; } = System.TimeSpan.FromSeconds(5);

                public System.Guid Id { get; set; }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new ConfigurationGenerator(), source);

        // Only System.TimeSpan and System.Guid have readers; a type of the same name elsewhere was bound through
        // GetTimeSpan or GetGuid, whose result cannot be assigned to it (CS0029), and that broke the build.
        GeneratorDriverHarness.AssertNoCompileErrors(result);
        string text = result.GeneratedSources.Single().Text;
        Assert.Contains("GetTimeSpan(section, \"Delay\")", text);
        Assert.Contains("GetGuid(section, \"Id\")", text);
        Assert.DoesNotContain("\"Window\"", text);
        Assert.DoesNotContain("\"Owner\"", text);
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
    public void Generate_ConfigSplitAcrossPartsWithBaseLists_EmitsBindingOnce()
    {
        const string source = """
            using System;
            using Nalix.Environment.Configuration.Binding;

            namespace GenHarness.Config.Split;

            public sealed partial class SplitConfig
            {
                public string Name { get; set; } = "split";
            }

            public sealed partial class SplitConfig : ConfigurationLoader
            {
                public int Port { get; set; } = 8080;
            }

            public sealed partial class SplitConfig : IComparable<SplitConfig>
            {
                public int CompareTo(SplitConfig? other) => 0;
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new ConfigurationGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        (string HintName, string Text) generated = result.GeneratedSources.Single();
        Assert.Contains("this.Port = _v_Port.Value;", generated.Text);
        Assert.Contains("this.Name = _v_Name;", generated.Text);
    }

    [Fact]
    public void Generate_ConfigInGlobalNamespace_OmitsNamespaceDeclaration()
    {
        const string source = """
            using Nalix.Environment.Configuration.Binding;

            public sealed partial class GlobalConfig : ConfigurationLoader
            {
                public int Port { get; set; } = 8080;
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new ConfigurationGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        (string HintName, string Text) generated = result.GeneratedSources.Single();
        Assert.DoesNotContain("namespace", generated.Text);
        Assert.Contains("partial class GlobalConfig", generated.Text);
    }

    [Fact]
    public void Generate_GenericConfig_EmitsTypeParameterList()
    {
        const string source = """
            using Nalix.Environment.Configuration.Binding;

            namespace GenHarness.Config.Generic;

            public sealed partial class Settings<TMarker> : ConfigurationLoader
                where TMarker : class
            {
                public int Port { get; set; } = 8080;
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new ConfigurationGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        (string HintName, string Text) generated = result.GeneratedSources.Single();
        Assert.Contains("partial class Settings<TMarker>", generated.Text);
        Assert.Contains("if (other is Settings<TMarker> t)", generated.Text);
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

        // IniConfig.GetDouble parses with the invariant culture, so the default must be written with it too:
        // the value goes to WriteValue as is, which formats it with the invariant culture.
        (string HintName, string Text) generated = result.GeneratedSources.Single();
        Assert.Contains(
            "configFile.WriteValue(section, \"Ratio\", (object?)this.Ratio ?? string.Empty);",
            generated.Text);
        Assert.DoesNotContain("this.Ratio.ToString()", generated.Text);

        GeneratorDriverHarness.AssertNoCompileErrors(result);
    }

    [Theory]
    [InlineData("public static string ConfigPath { get; set; } = \"server.ini\";", "ConfigPath")]
    [InlineData("public string this[int index] { get => \"\"; set { } }", "this[]")]
    public void Generate_StaticPropertyOrIndexer_SkipsMemberAndCompiles(string memberDeclaration, string memberName)
    {
        string source = $$"""
            using Nalix.Environment.Configuration.Binding;

            namespace GenHarness.Config.NonInstance;

            public sealed partial class HostConfig : ConfigurationLoader
            {
                {{memberDeclaration}}

                public int Port { get; set; } = 8080;
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new ConfigurationGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        // Only the instance property is bound; neither member can be named through `this.` or `t.`.
        (string HintName, string Text) generated = result.GeneratedSources.Single();
        Assert.Contains("t.Port = this.Port;", generated.Text);
        Assert.DoesNotContain(memberName, generated.Text);
    }

    [Theory]
    [InlineData("", "public string Region { get; init; } = \"eu\";", "Region")]
    [InlineData(", IHasRetries", "int IHasRetries.Retries { get; set; } = 3;", "Retries")]
    public void Generate_InitOnlyOrExplicitInterfaceProperty_SkipsMemberAndCompiles(string interfaces, string memberDeclaration, string memberName)
    {
        string source = $$"""
            using Nalix.Environment.Configuration.Binding;

            namespace GenHarness.Config.NotAssignable;

            public interface IHasRetries
            {
                int Retries { get; set; }
            }

            public sealed partial class ClientConfig : ConfigurationLoader{{interfaces}}
            {
                {{memberDeclaration}}

                public int Port { get; set; } = 8080;
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new ConfigurationGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        // An init-only setter cannot be assigned after construction (CS8852) and an explicit interface
        // implementation has no name to reach through `this.` or `t.`, so neither is bound.
        (string HintName, string Text) generated = result.GeneratedSources.Single();
        Assert.Contains("t.Port = this.Port;", generated.Text);
        Assert.DoesNotContain(memberName, generated.Text);
    }

    [Theory]
    [InlineData("public string Region { get; private set; } = \"eu\";", "Region")]
    [InlineData("public string Region { get; internal set; } = \"eu\";", "Region")]
    [InlineData("public string Region { get; protected set; } = \"eu\";", "Region")]
    [InlineData("internal string Region { get; set; } = \"eu\";", "Region")]
    [InlineData("private string Region { get; set; } = \"eu\";", "Region")]
    public void Generate_PropertyWithoutPublicSetter_IsNotBound(string memberDeclaration, string memberName)
    {
        string source = $$"""
            using Nalix.Environment.Configuration.Binding;

            namespace GenHarness.Config.NonPublic;

            public partial class EdgeConfig : ConfigurationLoader
            {
                {{memberDeclaration}}

                public int Port { get; set; } = 8080;
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new ConfigurationGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        // NALIX024 tells the user such a property is not bound, so it must not be read from or written to the file.
        (string HintName, string Text) generated = result.GeneratedSources.Single();
        Assert.Contains("t.Port = this.Port;", generated.Text);
        Assert.DoesNotContain(memberName, generated.Text);
    }

    [Fact]
    public void Generate_KeywordNamedProperties_EscapesIdentifiers()
    {
        const string source = """
            using System;
            using Nalix.Abstractions.Validation;
            using Nalix.Environment.Configuration.Binding;

            namespace GenHarness.Config.Keywords;

            public enum Mode
            {
                Off,
                On,
            }

            // Neither a string nor an array, so [Length] checks Count; it binds from the INI string by the conversion.
            public sealed class Tags
            {
                public int Count => 1;

                public static implicit operator Tags(string value) => new();
            }

            public sealed partial class KeywordConfig : ConfigurationLoader
            {
                [ValueRange(1, 100)]
                public int @checked { get; set; } = 10;

                [System.ComponentModel.DataAnnotations.Range(1, 100)]
                public int @int { get; set; } = 10;

                [DurationRange("00:00:01", "01:00:00")]
                public TimeSpan @fixed { get; set; } = TimeSpan.FromSeconds(5);

                [Length(1)]
                [Nalix.Abstractions.Validation.Required]
                public string @string { get; set; } = "value";

                [Length(1)]
                public Tags @lock { get; set; } = new();

                [AllowedEnum]
                public Mode @enum { get; set; } = Mode.On;
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new ConfigurationGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        // Identifiers are escaped; the INI keys and validation messages keep the plain name.
        (string HintName, string Text) generated = result.GeneratedSources.Single();
        Assert.Contains("t.@checked = this.@checked;", generated.Text);
        Assert.Contains("configFile.GetInt32(section, \"checked\")", generated.Text);
        Assert.Contains("\"checked must be between 1 and 100.\"", generated.Text);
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

    [Theory]
    [InlineData("ValueRange(0.5, 1.5)", "decimal", "(double)this.Limit < 0.5d || (double)this.Limit > 1.5d")]
    [InlineData("System.ComponentModel.DataAnnotations.Range(0.5, 1.5)", "decimal", "(double)this.Limit < 0.5d || (double)this.Limit > 1.5d")]
    [InlineData("ValueRange(0, double.PositiveInfinity)", "double", "this.Limit < 0d || this.Limit > global::System.Double.PositiveInfinity")]
    [InlineData("ValueRange(double.NegativeInfinity, 0)", "double", "this.Limit < global::System.Double.NegativeInfinity || this.Limit > 0d")]
    [InlineData("ValueRange(double.NaN, 1)", "float", "this.Limit < global::System.Double.NaN || this.Limit > 1d")]
    public void Generate_DoubleRangeOnDecimalOrWithNonFiniteBound_EmitsCompilableCheck(string attribute, string propertyType, string expectedCheck)
    {
        string source = $$"""
            using Nalix.Abstractions.Validation;
            using Nalix.Environment.Configuration.Binding;

            namespace GenHarness.Config.DoubleBounds;

            public sealed partial class LimitConfig : ConfigurationLoader
            {
                [{{attribute}}]
                public {{propertyType}} Limit { get; set; }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new ConfigurationGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        (string HintName, string Text) generated = result.GeneratedSources.Single();
        Assert.Contains($"if ({expectedCheck}) throw", generated.Text);
    }

    [Theory]
    [InlineData("public partial struct Outer", "partial struct Outer")]
    [InlineData("public readonly ref partial struct Outer", "partial struct Outer")]
    [InlineData("public partial record Outer", "partial record Outer")]
    [InlineData("public partial record class Outer", "partial record Outer")]
    [InlineData("public partial record struct Outer", "partial record struct Outer")]
    [InlineData("public partial interface Outer", "partial interface Outer")]
    [InlineData("public static partial class Outer", "partial class Outer")]
    [InlineData("public partial class Outer<TKey> where TKey : notnull", "partial class Outer<TKey>")]
    public void Generate_ConfigNestedInContainer_ReopensContainerWithItsOwnKind(string containerDeclaration, string expectedOpener)
    {
        string source = $$"""
            using Nalix.Environment.Configuration.Binding;

            namespace GenHarness.Config.Nested;

            {{containerDeclaration}}
            {
                public sealed partial class InnerConfig : ConfigurationLoader
                {
                    public int Port { get; set; } = 8080;
                }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new ConfigurationGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        (string HintName, string Text) generated = result.GeneratedSources.Single();
        Assert.Contains(expectedOpener + System.Environment.NewLine, generated.Text);
    }

    [Fact]
    public void Generate_ConfigDerivedFromAnotherConfig_ChainsToInheritedBinding()
    {
        const string source = """
            using Nalix.Environment.Configuration.Binding;

            namespace GenHarness.Config.Inherited;

            public partial class ServerConfig : ConfigurationLoader
            {
                public int Port { get; set; } = 1;
            }

            public sealed partial class GameServerConfig : ServerConfig
            {
                public string Name { get; set; } = "game";
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new ConfigurationGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        string derived = result.GeneratedSources.Single(static s => s.HintName.Contains("GameServerConfig")).Text;
        Assert.Contains("base.BindProperties(configFile, section);", derived);
        Assert.Contains("base.ValidateDataAnnotations();", derived);

        // Clone goes through CopyPropertiesTo: the inherited Port must be copied along with the class's own Name.
        using MemoryStream image = new();
        Assert.True(result.OutputCompilation.Emit(image).Success);
        image.Position = 0;

        AssemblyLoadContext context = new(nameof(Generate_ConfigDerivedFromAnotherConfig_ChainsToInheritedBinding), isCollectible: true);
        try
        {
            Type configType = context.LoadFromStream(image).GetType("GenHarness.Config.Inherited.GameServerConfig", throwOnError: true)!;
            ConfigurationLoader original = (ConfigurationLoader)Activator.CreateInstance(configType)!;
            configType.GetProperty("Port")!.SetValue(original, 42);
            configType.GetProperty("Name")!.SetValue(original, "lobby");

            object clone = typeof(ConfigurationLoader).GetMethod(nameof(ConfigurationLoader.Clone))!
                .MakeGenericMethod(configType)
                .Invoke(original, null)!;

            Assert.Equal(42, configType.GetProperty("Port")!.GetValue(clone));
            Assert.Equal("lobby", configType.GetProperty("Name")!.GetValue(clone));
        }
        finally
        {
            context.Unload();
        }
    }

    [Fact]
    public void Generate_NullableEnumProperty_BindsValueFromIni()
    {
        const string source = """
            using Nalix.Environment.Configuration.Binding;

            namespace GenHarness.Config.NullableEnum;

            public enum Mode { Off, On }

            public sealed partial class ModeConfig : ConfigurationLoader
            {
                public Mode? Current { get; set; }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new ConfigurationGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);
        Assert.Contains("configFile.GetEnum<global::GenHarness.Config.NullableEnum.Mode>(section, \"Current\")", result.GeneratedSources.Single().Text);

        using MemoryStream image = new();
        Assert.True(result.OutputCompilation.Emit(image).Success);
        image.Position = 0;

        string path = Path.Combine(Path.GetTempPath(), $"nalix-nullable-enum-{Guid.NewGuid():N}.ini");
        File.WriteAllText(path, "[Modes]\nCurrent = On\n");
        AssemblyLoadContext context = new(nameof(Generate_NullableEnumProperty_BindsValueFromIni), isCollectible: true);
        try
        {
            Type configType = context.LoadFromStream(image).GetType("GenHarness.Config.NullableEnum.ModeConfig", throwOnError: true)!;
            object config = Activator.CreateInstance(configType)!;

            _ = configType.GetMethod("BindProperties", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                .Invoke(config, [new IniConfig(path), "Modes"]);

            Assert.Equal("On", configType.GetProperty("Current")!.GetValue(config)!.ToString());
        }
        finally
        {
            context.Unload();
            File.Delete(path);
        }
    }

    [Fact]
    public void Generate_EnumWhoseNamespaceIsShadowedByAType_QualifiesEnumGlobally()
    {
        const string source = """
            using Lobby.Settings;
            using Nalix.Abstractions.Validation;
            using Nalix.Environment.Configuration.Binding;

            namespace Lobby
            {
                // Named like its namespace: inside Lobby.Server, "Lobby" binds to this class, not to the namespace.
                public sealed class Lobby { }
            }

            namespace Lobby.Settings
            {
                public enum LogMode { Quiet, Verbose }
            }

            namespace Lobby.Server
            {
                public sealed partial class LobbyConfig : ConfigurationLoader
                {
                    [AllowedEnum]
                    public LogMode Mode { get; set; }

                    public LogMode? Fallback { get; set; }
                }
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new ConfigurationGenerator(), source);

        Assert.Empty(result.GeneratorDiagnostics);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        string generated = result.GeneratedSources.Single().Text;
        Assert.Contains("configFile.GetEnum<global::Lobby.Settings.LogMode>(section, \"Mode\")", generated);
        Assert.Contains("configFile.GetEnum<global::Lobby.Settings.LogMode>(section, \"Fallback\")", generated);
        Assert.Contains("typeof(global::Lobby.Settings.LogMode)", generated);
    }

    [Fact]
    public void Generate_SameSourceTwice_EmitsIdenticalOutput() =>
        GeneratorDriverHarness.AssertDeterministic(new ConfigurationGenerator(), ConfigSource);
}
