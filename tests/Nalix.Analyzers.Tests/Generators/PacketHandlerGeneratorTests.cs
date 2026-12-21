// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Globalization;
using System.Linq;
using Nalix.Analyzers.Generators;
using Nalix.Analyzers.Tests.TestSupport;
using Xunit;

namespace Nalix.Analyzers.Tests.Generators;

/// <summary>
/// Layer 1 (generator-output) tests for <see cref="PacketHandlerGenerator"/>: checks that the permission policy
/// written on a handler method (level and evaluation mode) survives into the generated descriptor.
/// </summary>
public sealed class PacketHandlerGeneratorTests
{
    private const string Source = """
        using System.Collections.Generic;
        using System.Threading.Tasks;
        using Nalix.Abstractions;
        using Nalix.Abstractions.Networking.Packets;
        using Nalix.Abstractions.Networking.Protocols;
        using Nalix.Abstractions.Security;
        using Nalix.Codec.DataFrames;

        namespace GenHarness.Handlers;

        [PacketHandler("Harness")]
        public sealed class HarnessHandlers
        {
            [PacketPermission(PermissionLevel.OBSERVER, PermissionEvaluation.StrictMatch)]
            [PacketOpcode(0x00FE)]
            public static ValueTask<TestPacket> StrictAsync(IPacketContext<TestPacket> context) => default;

            [PacketPermission(PermissionLevel.USER)]
            [PacketOpcode(0x00FD)]
            public static ValueTask<TestPacket> MinimumAsync(IPacketContext<TestPacket> context) => default;
        }

        public sealed partial class TestPacket : PacketBase<TestPacket>
        {
        }
        """;

    [Fact]
    public void Generate_StrictMatchPermission_ForwardsEvaluationToDescriptor()
    {
        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new PacketHandlerGenerator(), Source);

        string text = Assert.Single(result.GeneratedSources.Where(static s => s.HintName.Contains("PacketHandler"))).Text;

        Assert.Contains("PacketPermissionAttribute((global::Nalix.Abstractions.Security.PermissionLevel)22, (global::Nalix.Abstractions.Security.PermissionEvaluation)1)", text);
    }

    [Fact]
    public void Generate_SingleArgumentPermission_KeepsMinimumLevelDefault()
    {
        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(new PacketHandlerGenerator(), Source);

        string text = Assert.Single(result.GeneratedSources.Where(static s => s.HintName.Contains("PacketHandler"))).Text;

        Assert.Contains("PacketPermissionAttribute((global::Nalix.Abstractions.Security.PermissionLevel)100)", text);
        Assert.DoesNotContain("PacketPermissionAttribute((global::Nalix.Abstractions.Security.PermissionLevel)100,", text);
    }

    private static string InjectedController(string namespaceLine, string containerOpen, string containerClose) => $$"""
        using System.Threading.Tasks;
        using Nalix.Abstractions.Injection;
        using Nalix.Abstractions.Networking.Packets;
        using Nalix.Codec.DataFrames;
        {{namespaceLine}}

        public sealed class InjectedService
        {
        }

        [Packet]
        public sealed partial class InjectPacket : PacketBase<InjectPacket>, IPacketStaticOpcode
        {
            public static ushort StaticOpCode => 0x00FD;
        }

        {{containerOpen}}
        [PacketHandler("Harness")]
        public sealed partial class InjectedHandlers
        {
            [Inject]
            private InjectedService _service = null!;

            [PacketOpcode(0x00FE)]
            public ValueTask<InjectPacket> HandleAsync(IPacketContext<InjectPacket> context) => default;
        }
        {{containerClose}}
        """;

    private static string GeneratedInjectPartial(string source)
    {
        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(
            [new PacketHandlerGenerator(), new PacketSchemaGenerator(), new PacketRegistryGenerator()], source);
        GeneratorDriverHarness.AssertNoCompileErrors(result);
        return Assert.Single(result.GeneratedSources.Where(static s => s.HintName.EndsWith("_Inject.g.cs", System.StringComparison.Ordinal))).Text;
    }

    [Fact]
    public void Generate_InjectedMemberWithInitializer_KeepsItWhenNothingIsRegistered()
    {
        string source = """
            using System.Threading.Tasks;
            using Nalix.Abstractions.Injection;
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Codec.DataFrames;
            namespace GenHarness.Handlers;

            public sealed class InjectedService
            {
                public static readonly InjectedService Default = new();
            }

            [Packet]
            public sealed partial class InjectPacket : PacketBase<InjectPacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 0x00FD;
            }

            [PacketHandler("Harness")]
            public static partial class InjectedHandlers
            {
                [Inject]
                private static InjectedService s_withDefault = InjectedService.Default;

                [Inject]
                private static InjectedService? s_plain;

                [PacketOpcode(0x00FE)]
                public static ValueTask<InjectPacket> HandleAsync(IPacketContext<InjectPacket> context) => default;
            }
            """;

        string text = GeneratedInjectPartial(source);

        // The initializer stays in place when no instance is registered; a member without one is assigned as before.
        Assert.Contains("s_withDefault = global::Nalix.Framework.Injection.InstanceManager.Instance.GetExistingInstance<global::GenHarness.Handlers.InjectedService>() ?? s_withDefault;", text);
        Assert.Contains("s_plain = global::Nalix.Framework.Injection.InstanceManager.Instance.GetExistingInstance<global::GenHarness.Handlers.InjectedService>()!;", text);
    }

    [Fact]
    public void Generate_InjectedControllerInGlobalNamespace_OmitsNamespaceDeclaration()
    {
        string text = GeneratedInjectPartial(InjectedController("", "", ""));

        Assert.DoesNotContain("namespace", text);
        Assert.Contains("partial class InjectedHandlers", text);
    }

    [Fact]
    public void Generate_InjectedControllerNestedInClass_ReopensContainingType()
    {
        string text = GeneratedInjectPartial(InjectedController(
            "namespace GenHarness.Handlers;", "public static partial class Outer\n{", "}"));

        Assert.Contains("namespace GenHarness.Handlers", text);
        Assert.Contains("partial class Outer", text);
        Assert.True(
            text.IndexOf("partial class Outer", System.StringComparison.Ordinal)
                < text.IndexOf("partial class InjectedHandlers", System.StringComparison.Ordinal),
            text);
    }

    [Theory]
    [InlineData("public partial struct Outer\n{", "partial struct Outer")]
    [InlineData("public partial record Outer\n{", "partial record Outer")]
    [InlineData("public partial record struct Outer\n{", "partial record struct Outer")]
    [InlineData("public partial interface IOuter\n{", "partial interface IOuter")]
    public void Generate_InjectedControllerNestedInNonClassType_ReopensWithMatchingKeyword(string containerOpen, string expectedOpener)
    {
        string text = GeneratedInjectPartial(InjectedController("namespace GenHarness.Handlers;", containerOpen, "}"));

        Assert.Contains(expectedOpener, text);
    }

    [Fact]
    public void Generate_InjectedRecordController_ReopensAsRecord()
    {
        string source = InjectedController("namespace GenHarness.Handlers;", "", "")
            .Replace("public sealed partial class InjectedHandlers", "public sealed partial record InjectedHandlers", System.StringComparison.Ordinal);

        string text = GeneratedInjectPartial(source);

        Assert.Contains("partial record InjectedHandlers", text);
    }

    [Fact]
    public void ControllerModel_DifferentKeywordOrContainerKind_IsNotEqual()
    {
        static PacketHandlerGenerator.ControllerModel Model(string keyword, string container) => new(
            "global::GenHarness.Outer.Handlers", "Handlers", keyword, false, "GenHarness", "GenHarness",
            [container], true, [], [], []);

        Assert.Equal(Model("class", "struct Outer"), Model("class", "struct Outer"));
        Assert.NotEqual(Model("record", "struct Outer"), Model("class", "struct Outer"));
        Assert.NotEqual(Model("class", "class Outer"), Model("class", "struct Outer"));
    }

    private static string Handler(string attributes) => $$"""
        using System.Threading.Tasks;
        using Nalix.Abstractions.Networking.Packets;
        using Nalix.Abstractions.Networking.Protocols;
        using Nalix.Abstractions.Security;
        using Nalix.Abstractions;
        using Nalix.Abstractions.Networking;
        using Nalix.Abstractions.Networking.Packets;
        using Nalix.Codec.DataFrames;

        namespace GenHarness.Handlers;

        [Packet]
        public sealed partial class TestPacket : PacketBase<TestPacket>, IPacketStaticOpcode
        {
            public static ushort StaticOpCode => 0x00FD;
        }

        [PacketHandler("Harness")]
        public sealed class HarnessHandlers
        {
            {{attributes}}
            [PacketOpcode(0x00FE)]
            public static ValueTask<TestPacket> HandleAsync(IPacketContext<TestPacket> context) => default;
        }
        """;

    private static string GeneratedHandler(string source)
    {
        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(
            [new PacketHandlerGenerator(), new PacketSchemaGenerator(), new PacketRegistryGenerator()], source);
        GeneratorDriverHarness.AssertNoCompileErrors(result);
        return Assert.Single(result.GeneratedSources.Where(static s => s.HintName.Contains("PacketHandler"))).Text;
    }

    [Fact]
    public void Generate_RateLimitNamedArguments_AreForwarded()
    {
        string text = GeneratedHandler(Handler(
            """[PacketRateLimit(5, 2, PolicyId = "auth", HardLockoutSeconds = 900, MaxSoftViolations = 2)]"""));

        Assert.Contains("PacketRateLimitAttribute(5, 2) { PolicyId = \"auth\", HardLockoutSeconds = 900, MaxSoftViolations = 2 }", text);
    }

    [Theory]
    [InlineData("private InjectedService @event = null!;", "Instance.@event = ")]
    [InlineData("private static InjectedService @class = null!;", "            @class = ")]
    public void Generate_KeywordNamedInjectMember_EscapesIdentifier(string member, string expectedAssignment)
    {
        string source = $$"""
            using System.Threading.Tasks;
            using Nalix.Abstractions.Injection;
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Codec.DataFrames;

            namespace GenHarness.Handlers;

            public sealed class InjectedService
            {
            }

            [Packet]
            public sealed partial class InjectPacket : PacketBase<InjectPacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 0x00FD;
            }

            [PacketHandler("Harness")]
            public sealed partial class InjectedHandlers
            {
                [Inject]
                {{member}}

                [PacketOpcode(0x00FE)]
                public ValueTask<InjectPacket> HandleAsync(IPacketContext<InjectPacket> context) => default;
            }
            """;

        GeneratorDriverHarness.Result result = GeneratorDriverHarness.Run(
            [new PacketHandlerGenerator(), new PacketSchemaGenerator(), new PacketRegistryGenerator()], source);
        GeneratorDriverHarness.AssertNoCompileErrors(result);

        string text = Assert.Single(result.GeneratedSources.Where(static s => s.HintName.EndsWith("_Inject.g.cs", System.StringComparison.Ordinal))).Text;
        Assert.Contains(expectedAssignment, text);
    }

    [Fact]
    public void Generate_KeywordNamedHandlerMethods_EscapesInvocations()
    {
        const string source = """
            using System.Threading.Tasks;
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Codec.DataFrames;

            namespace GenHarness.Handlers;

            [Packet]
            public sealed partial class KeywordPacket : PacketBase<KeywordPacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 0x00FC;
            }

            [PacketHandler("Harness")]
            public sealed class KeywordHandlers
            {
                [PacketOpcode(0x00FE)]
                public ValueTask @event(IPacketContext<KeywordPacket> context) => default;

                [PacketOpcode(0x00FD)]
                public static void @class(IPacketContext<KeywordPacket> context)
                {
                }
            }
            """;

        // The call keeps the verbatim prefix; the registered method name is the plain one.
        string text = GeneratedHandler(source);
        Assert.Contains(").@event(", text);
        Assert.Contains("global::GenHarness.Handlers.KeywordHandlers.@class(", text);
        Assert.Contains("methodName: \"event\",", text);
        Assert.Contains("methodName: \"class\",", text);
    }

    [Fact]
    public void Generate_RateLimitFractionalBurst_IsInvariantCultureUnderCommaLocale()
    {
        CultureInfo previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            string text = GeneratedHandler(Handler("[PacketRateLimit(5, 1.5)]"));

            Assert.Contains("PacketRateLimitAttribute(5, 1.5)", text);
            Assert.DoesNotContain("1,5", text);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void Generate_BareEncryptionAttribute_IsForwardedAsEnabled()
    {
        string text = GeneratedHandler(Handler("[PacketEncryption]"));

        Assert.Contains("encryption: new global::Nalix.Abstractions.Networking.Packets.PacketEncryptionAttribute(true", text);
        Assert.DoesNotContain("encryption: null", text);
    }

    [Fact]
    public void Generate_CustomAttributeNegativeEnumArgument_ParenthesizesValue()
    {
        const string source = """
            using System;
            using System.Threading.Tasks;
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Codec.DataFrames;

            namespace GenHarness.Handlers;

            public enum Priority
            {
                Low = -1,
                High = 1,
            }

            [AttributeUsage(AttributeTargets.Method)]
            public sealed class HandlerPriorityAttribute : Attribute
            {
                public HandlerPriorityAttribute(Priority value) { }

                public Priority Fallback { get; set; }
            }

            [Packet]
            public sealed partial class TestPacket : PacketBase<TestPacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 0x00FD;
            }

            [PacketHandler("Harness")]
            public sealed class HarnessHandlers
            {
                [HandlerPriority(Priority.Low, Fallback = Priority.High)]
                [PacketOpcode(0x00FE)]
                public static ValueTask<TestPacket> HandleAsync(IPacketContext<TestPacket> context) => default;
            }
            """;

        string text = GeneratedHandler(source);

        Assert.Contains("HandlerPriorityAttribute((global::GenHarness.Handlers.Priority)(-1)) { Fallback = (global::GenHarness.Handlers.Priority)1 }", text);
    }

    [Fact]
    public void Generate_EncryptionAlgorithmType_IsForwarded()
    {
        string text = GeneratedHandler(Handler("[PacketEncryption(true, CipherSuiteType.Chacha20Poly1305)]"));

        Assert.Contains("PacketEncryptionAttribute(true, (global::Nalix.Abstractions.Security.CipherSuiteType)", text);
    }

    [Fact]
    public void Generate_TimeoutAndDelivery_AreForwarded()
    {
        string text = GeneratedHandler(Handler(
            "[PacketTimeout(1500)]\n            [PacketDelivery(Nalix.Abstractions.Networking.Datagrams.DeliveryMethod.Unreliable, 2)]"));

        Assert.Contains("PacketTimeoutAttribute((int)1500)", text);
        Assert.Contains("PacketDeliveryAttribute((global::Nalix.Abstractions.Networking.Datagrams.DeliveryMethod)0, 2)", text);
    }

    [Fact]
    public void Generate_CustomAttributeWithBuiltInTypeArguments_Compiles()
    {
        const string source = """
            using System;
            using System.Threading.Tasks;
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Codec.DataFrames;

            namespace GenHarness.Handlers;

            [AttributeUsage(AttributeTargets.Method)]
            public sealed class HandlerTagsAttribute : Attribute
            {
                public HandlerTagsAttribute(Type payload, params string[] tags) { }
            }

            [Packet]
            public sealed partial class TestPacket : PacketBase<TestPacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 0x00FD;
            }

            [PacketHandler("Harness")]
            public sealed class HarnessHandlers
            {
                [HandlerTags(typeof(int), "auth", "login")]
                [PacketOpcode(0x00FE)]
                public static ValueTask<TestPacket> HandleAsync(IPacketContext<TestPacket> context) => default;
            }
            """;

        string text = GeneratedHandler(source);

        Assert.Contains("new global::GenHarness.Handlers.HandlerTagsAttribute(typeof(int), new string[] { \"auth\", \"login\" })", text);
    }

    [Fact]
    public void Generate_FromScopeParameters_ResolvesServicesInsideTryBeforeTheCall()
    {
        const string source = """
            #nullable enable
            using System.Threading.Tasks;
            using Nalix.Abstractions.Injection;
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Codec.DataFrames;

            namespace GenHarness.Handlers;

            public interface IRequiredService
            {
            }

            public interface IOptionalService
            {
            }

            [Packet]
            public sealed partial class TestPacket : PacketBase<TestPacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 0x00FD;
            }

            [PacketHandler("Harness")]
            public sealed class HarnessHandlers
            {
                [PacketOpcode(0x00FE)]
                public static ValueTask HandleAsync(
                    IPacketContext<TestPacket> context,
                    [FromScope] IRequiredService required,
                    [FromScope] IOptionalService? optional) => default;
            }
            """;

        string text = GeneratedHandler(source);

        // A missing service must fail the invoker's ValueTask (FAIL reply, error hook) and return the bridged
        // context, instead of throwing out of the invoker before the handler's own try.
        int declarationIndex = text.IndexOf("global::GenHarness.Handlers.IOptionalService? __scoped_optional_1;", System.StringComparison.Ordinal);
        Assert.True(declarationIndex >= 0, "a nullable service is declared with its annotation");
        int tryIndex = text.IndexOf("try", declarationIndex, System.StringComparison.Ordinal);
        int requiredIndex = text.IndexOf("__scoped_required_0 = context.Scope.GetRequiredService<global::GenHarness.Handlers.IRequiredService>();", System.StringComparison.Ordinal);
        int optionalIndex = text.IndexOf("__scoped_optional_1 = context.Scope.GetService<global::GenHarness.Handlers.IOptionalService>();", System.StringComparison.Ordinal);
        int returnIndex = text.IndexOf("global::Nalix.Runtime.Dispatching.PacketContextBridge.Return(concreteContext);", requiredIndex, System.StringComparison.Ordinal);
        int callIndex = text.IndexOf("HarnessHandlers.HandleAsync(", System.StringComparison.Ordinal);

        Assert.InRange(tryIndex, declarationIndex, requiredIndex);
        Assert.True(requiredIndex < optionalIndex, "the services are resolved in parameter order");
        Assert.InRange(returnIndex, optionalIndex, callIndex);
        Assert.DoesNotContain("var __scoped_", text);
    }

    [Fact]
    public void Generate_GenericHandlerMethods_AreSkippedSoTheOutputCompiles()
    {
        const string source = """
            using System.Threading.Tasks;
            using Nalix.Abstractions.Networking.Packets;
            using Nalix.Codec.DataFrames;

            namespace GenHarness.Handlers;

            [Packet]
            public sealed partial class GenericPacket : PacketBase<GenericPacket>, IPacketStaticOpcode
            {
                public static ushort StaticOpCode => 0x00FB;
            }

            [PacketHandler("Harness")]
            public sealed class GenericHandlers
            {
                [PacketOpcode(0x00FE)]
                public static ValueTask<T> Echo<T>(IPacketContext<T> context) where T : IPacket => default;

                [PacketOpcode(0x00FD)]
                public static ValueTask Ignore<T>(IPacketContext<GenericPacket> context) => default;

                [PacketOpcode(0x00FC)]
                public ValueTask HandleAsync(IPacketContext<GenericPacket> context) => default;
            }
            """;

        // GeneratedHandler fails on any compile error; the generic methods used to produce CS0411 and CS0246.
        string text = GeneratedHandler(source);
        Assert.Contains("methodName: \"HandleAsync\",", text);
        Assert.DoesNotContain("methodName: \"Echo\",", text);
        Assert.DoesNotContain("methodName: \"Ignore\",", text);
    }
}
