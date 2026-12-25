// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using Nalix.Analyzers.Generators.Internal;

namespace Nalix.Analyzers.Generators;

/// <summary>
/// Incremental generator that emits Length, ResetForPool and metadata schema for packets.
/// Eliminates runtime reflection and delegate overhead in PacketTypeCache.
/// All wire-size calculations are performed entirely at compile-time;
/// neither WireSizeProvider nor PacketBaseElementSizer is referenced from generated code.
/// </summary>
[Generator]
public sealed partial class PacketSchemaGenerator : IIncrementalGenerator
{
    public readonly struct PacketSchemaModel : IEquatable<PacketSchemaModel>
    {
        public string HintName { get; }
        public string SourceCode { get; }
        public string FullTypeName { get; }
        /// <summary>Gets the expression the module initializer assigns to <c>StaticSize</c>.</summary>
        public string StaticSize { get; }
        public string? GeneratedNamespace { get; }
        public Diagnostic? Diagnostic { get; }

        /// <summary>
        /// Gets whether the packet cannot be named from the module initializer: it has open type parameters (its own or
        /// a containing type's), or it is a private, protected or private protected nested type (CS0122 there). Its
        /// own partial members are still generated; only its <c>PacketSchema&lt;T&gt;</c> line is left out.
        /// </summary>
        public bool CannotBeNamed { get; }

        public PacketSchemaModel(string hintName, string sourceCode, string fullTypeName, string staticSize, string? generatedNamespace, Diagnostic? diagnostic, bool cannotBeNamed = false)
        {
            this.HintName = hintName;
            this.SourceCode = sourceCode;
            this.FullTypeName = fullTypeName;
            this.StaticSize = staticSize;
            this.GeneratedNamespace = generatedNamespace;
            this.Diagnostic = diagnostic;
            this.CannotBeNamed = cannotBeNamed;
        }

        public bool Equals(PacketSchemaModel other)
        {
            if (this.HintName != other.HintName ||
                this.SourceCode != other.SourceCode ||
                this.FullTypeName != other.FullTypeName ||
                this.StaticSize != other.StaticSize ||
                this.GeneratedNamespace != other.GeneratedNamespace ||
                this.CannotBeNamed != other.CannotBeNamed)
            {
                return false;
            }
            if (this.Diagnostic == null && other.Diagnostic == null)
            {
                return true;
            }

            if (this.Diagnostic != null && other.Diagnostic != null)
            {
                return this.Diagnostic.Equals(other.Diagnostic);
            }

            return false;
        }

        public override bool Equals(object obj) => obj is PacketSchemaModel other && this.Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = (hash * 23) + (this.HintName?.GetHashCode() ?? 0);
                hash = (hash * 23) + (this.SourceCode?.GetHashCode() ?? 0);
                hash = (hash * 23) + (this.FullTypeName?.GetHashCode() ?? 0);
                hash = (hash * 23) + (this.StaticSize?.GetHashCode() ?? 0);
                hash = (hash * 23) + (this.GeneratedNamespace?.GetHashCode() ?? 0);
                hash = (hash * 23) + (this.Diagnostic?.GetHashCode() ?? 0);
                hash = (hash * 23) + this.CannotBeNamed.GetHashCode();
                return hash;
            }
        }
    }

    /// <inheritdoc/>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<PacketSchemaModel> provider = context.SyntaxProvider
            .CreateSyntaxProvider(
                predicate: static (node, _) =>
                    node is ClassDeclarationSyntax cds &&
                    !cds.Modifiers.Any(static m =>
                        m.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.AbstractKeyword) ||
                        m.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.StaticKeyword)),
                transform: static (ctx, _) => GetSemanticTarget(ctx))
            .Where(static m => m.FullTypeName != null);

        context.RegisterSourceOutput(provider.Collect(), this.Execute);
    }

    private static PacketSchemaModel GetSemanticTarget(GeneratorSyntaxContext context)
    {
        if (context.Node is not ClassDeclarationSyntax classDef)
        {
            return default;
        }

        if (context.SemanticModel.GetDeclaredSymbol(classDef) is not INamedTypeSymbol symbol)
        {
            return default;
        }

        ITypeSymbol? baseType = symbol.BaseType;
        bool isPacket = false;
        while (baseType != null)
        {
            if (baseType.Name == KnownNames.PacketBaseName && baseType is INamedTypeSymbol { IsGenericType: true })
            {
                isPacket = true;
                break;
            }
            baseType = baseType.BaseType;
        }

        if (!isPacket)
        {
            return default;
        }

        string fullTypeName = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        // A namespace or type named with a keyword is displayed with its verbatim '@' prefix, which a hint name cannot hold.
        string hintName = fullTypeName
            .Replace("global::", "")
            .Replace("@", "")
            .Replace("<", "_").Replace(">", "_")
            .Replace(",", "_").Replace(" ", "");
        string generatedNamespace = SourceGenNamespaces.Get(symbol);

        if (!IS_PARTIAL(symbol))
        {
            return new PacketSchemaModel(
                hintName, "", fullTypeName, "", generatedNamespace,
                Diagnostic.Create(GeneratorDiagnosticDescriptors.PacketClassMustBePartial, symbol.Locations.FirstOrDefault() ?? Location.None, symbol.Name));
        }

        Compilation compilation = context.SemanticModel.Compilation;
        string sourceCode = GENERATE_PACKET_PARTIAL(symbol, compilation, out string staticSize);
        bool cannotBeNamed = symbol.IsGenericType || !compilation.IsSymbolAccessibleWithin(symbol, compilation.Assembly);
        return new PacketSchemaModel(hintName, sourceCode, fullTypeName, staticSize, generatedNamespace, null, cannotBeNamed);
    }

    private void Execute(SourceProductionContext context, ImmutableArray<PacketSchemaModel> targets)
    {
        if (targets.IsDefaultOrEmpty)
        {
            return;
        }

        HashSet<string> processed = new();
        List<PacketSchemaModel> distinctTargets = new();

        foreach (PacketSchemaModel m in targets)
        {
            if (m.Diagnostic != null)
            {
                context.ReportDiagnostic(m.Diagnostic);
            }

            if (m.FullTypeName != null && processed.Add(m.FullTypeName) && !string.IsNullOrEmpty(m.SourceCode))
            {
                distinctTargets.Add(m);
            }
        }

        if (distinctTargets.Count == 0)
        {
            return;
        }

        string generatedNamespace = distinctTargets[0].GeneratedNamespace!;

        StringBuilder initBuilder = new();
        _ = initBuilder.AppendLine("// <auto-generated/>");
        _ = initBuilder.AppendLine("#pragma warning disable");
        _ = initBuilder.AppendLine($"namespace {generatedNamespace};");
        _ = initBuilder.AppendLine();
        _ = initBuilder.AppendLine("internal static class PacketSchemaGenerated");
        _ = initBuilder.AppendLine("{");
        _ = initBuilder.AppendLine("    [System.Runtime.CompilerServices.ModuleInitializer]");
        _ = initBuilder.AppendLine("    internal static void Initialize()");
        _ = initBuilder.AppendLine("    {");

        foreach (PacketSchemaModel m in distinctTargets)
        {
            // A packet nested in a generic type has no closed type to name here, nor has a private nested one, and
            // PacketRegistryGenerator does not register such a packet either; it keeps the default StaticSize.
            if (!m.CannotBeNamed)
            {
                _ = initBuilder.AppendLine($"        global::{KnownNames.PacketBaseNamespace}.{KnownNames.PacketSchemaName}<{m.FullTypeName}>.StaticSize = {m.StaticSize};");
            }

            context.AddSource($"{m.HintName}.Packet.g.cs", SourceText.From(m.SourceCode, Encoding.UTF8));
        }

        _ = initBuilder.AppendLine("    }");
        _ = initBuilder.AppendLine("}");

        context.AddSource("PacketSchemaGenerated.g.cs", SourceText.From(initBuilder.ToString(), Encoding.UTF8));
    }

    private static string GENERATE_PACKET_PARTIAL(INamedTypeSymbol type, Compilation compilation, out string staticSize)
    {
        string ns = type.ContainingNamespace.IsGlobalNamespace
                            ? ""
                            : $"namespace {type.ContainingNamespace.ToDisplayString()};";
        WireSize minSize = default;

        // What the packet's own partial can name, what the module initializer can, and which members of a value of
        // another type the Length getter can read.
        bool InPacket(ITypeSymbol t) => compilation.IsSymbolAccessibleWithin(t, type);
        bool InAssembly(ITypeSymbol t) => compilation.IsSymbolAccessibleWithin(t, compilation.Assembly);
        bool CanReach(ISymbol m, ITypeSymbol owner)
            => SerializationMember.IsReadable(m, compilation, type, owner) && InPacket(GET_MEMBER_TYPE(m));

        List<ISymbol> members = SerializationMember.Resolve(type);

        StringBuilder sb = new();
        _ = sb.AppendLine("// <auto-generated/>");
        // Bare: the getter names types of other assemblies, which may be [Obsolete] or [Experimental].
        _ = sb.AppendLine("#pragma warning disable");
        _ = sb.AppendLine("#nullable enable");
        _ = sb.AppendLine();

        if (!string.IsNullOrEmpty(ns))
        {
            _ = sb.AppendLine(ns);
        }

        _ = sb.AppendLine();

        // Nesting support
        List<INamedTypeSymbol> nesting = new();
        INamedTypeSymbol? parent = type.ContainingType;
        while (parent != null)
        {
            nesting.Insert(0, parent);
            parent = parent.ContainingType;
        }

        foreach (INamedTypeSymbol parentType in nesting)
        {
            _ = sb.AppendLine(PartialTypeDeclaration.GetOpener(parentType));
            _ = sb.AppendLine("{");
        }

        // Reopen the packet with its type parameters and an escaped name, as its containers are: `partial class Name`
        // would declare another, non-generic type or, for a keyword name such as @event, not compile.
        _ = sb.AppendLine(PartialTypeDeclaration.GetOpener(type));
        _ = sb.AppendLine("{");

        // ---- Length property ----
        bool isFixedSize = type.AllInterfaces.Any(i => i.ToDisplayString().Contains(KnownNames.IFixedSizeSerializableName));

        if (isFixedSize)
        {
            WireSize size = default;
            foreach (ISymbol member in members)
            {
                ITypeSymbol memberType = GET_MEMBER_TYPE(member);
                WireSize? known = GET_SIZE(memberType, InPacket, isMember: true);

                // A fixed-size value whose parts the packet cannot name is measured on its default value.
                if (known is null && GET_SIZE(memberType, static _ => true, isMember: true) is not null)
                {
                    known = WireSize.Measured($"default({memberType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})", memberType);
                }

                // 4 is the minimum length-prefix of a dynamic field.
                size += known ?? new WireSize(4);
                minSize += known is null ? new WireSize(4) : GET_MIN_SIZE(memberType, InAssembly);
            }

            _ = sb.AppendLine("    /// <inheritdoc/>");
            _ = sb.AppendLine($"    [global::{KnownNames.SerializationAbstractionsNamespace}.{KnownNames.SerializeIgnoreShortName}]");
            _ = sb.AppendLine($"    public static int Size => {size};");
            _ = sb.AppendLine();
            _ = sb.AppendLine("    /// <inheritdoc/>");
            _ = sb.AppendLine($"    [global::{KnownNames.SerializationAbstractionsNamespace}.{KnownNames.SerializeIgnoreShortName}]");
            _ = sb.AppendLine("    public override int Length => Size;");
        }
        else
        {
            _ = sb.AppendLine("    /// <inheritdoc/>");
            _ = sb.AppendLine($"    [global::{KnownNames.AbstractionsNamespace}.{KnownNames.SkipCleanName}]");
            _ = sb.AppendLine($"    [global::{KnownNames.SerializationAbstractionsNamespace}.{KnownNames.SerializeIgnoreShortName}]");
            _ = sb.AppendLine("    public override int Length");
            _ = sb.AppendLine("    {");
            int attributeStart = sb.Length;
            _ = sb.AppendLine("        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]");
            int attributeLength = sb.Length - attributeStart;
            _ = sb.AppendLine("        get");
            _ = sb.AppendLine("        {");
            _ = sb.AppendLine("            int size = 0;");
            bool hasLoop = false;

            foreach (ISymbol member in members)
            {
                ITypeSymbol memberType = GET_MEMBER_TYPE(member);
                string memberName = SerializationMember.AccessName(member);

                if (GET_SIZE(memberType, InPacket, isMember: true) is { } known)
                {
                    _ = sb.AppendLine($"            size += {known}; // {memberType.Name} {memberName}");
                }
                else
                {
                    hasLoop |= EMIT_SIZE(sb, memberType, $"this.{memberName}", "            ", InPacket, CanReach);
                }

                minSize += GET_MIN_SIZE(memberType, InAssembly);
            }

            // A getter with a loop is left to the JIT: inlined into a caller, the loop compiles worse.
            if (hasLoop)
            {
                _ = sb.Remove(attributeStart, attributeLength);
            }

            _ = sb.AppendLine("            return size;");
            _ = sb.AppendLine("        }");
            _ = sb.AppendLine("    }");
            _ = sb.AppendLine();
        }

        // ---- ResetForPool ----
        bool hasResetOverride = type.GetMembers()
            .OfType<IMethodSymbol>()
            .Any(m => m.Name == "ResetForPool" && m.IsOverride && !m.IsImplicitlyDeclared);

        if (!hasResetOverride)
        {
            _ = sb.AppendLine("    /// <inheritdoc/>");
            _ = sb.AppendLine("    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]");
            _ = sb.AppendLine("    public override void ResetForPool()");
            _ = sb.AppendLine("    {");
            _ = sb.AppendLine("        base.ResetForPool();");
            _ = sb.AppendLine();

            List<ISymbol> resetMembers = RESOLVE_RESET_MEMBERS(type, members);
            foreach (ISymbol member in resetMembers)
            {
                ITypeSymbol memberType = GET_MEMBER_TYPE(member);
                _ = sb.AppendLine(BUILD_RESET_STATEMENT(memberType, SerializationMember.AccessName(member)));
            }

            _ = sb.AppendLine("    }");
        }

        if (sb.ToString().Contains($"{WireSize.MeasureMethodName}("))
        {
            APPEND_MEASURE_METHOD(sb);
        }

        _ = sb.AppendLine("}");

        for (int i = 0; i < nesting.Count; i++)
        {
            _ = sb.AppendLine("}");
        }

        staticSize = minSize.ToString();
        return sb.ToString();
    }

    private static void APPEND_MEASURE_METHOD(StringBuilder sb)
    {
        const string annotation = "System.Diagnostics.CodeAnalysis.DynamicallyAccessedMembers";
        const string all = "System.Diagnostics.CodeAnalysis.DynamicallyAccessedMemberTypes.All";

        _ = sb.AppendLine();
        _ = sb.AppendLine($"    private static int {WireSize.MeasureMethodName}<[{annotation}({all})] T>(T value)");
        _ = sb.AppendLine("    {");
        _ = sb.AppendLine($"        global::{KnownNames.CodecMemoryNamespace}.DataWriter writer = new(256);");
        _ = sb.AppendLine("        try");
        _ = sb.AppendLine("        {");
        _ = sb.AppendLine($"            global::{KnownNames.LiteSerializerNamespace}.{KnownNames.FormatterProviderName}.Get<T>().Serialize(ref writer, value);");
        _ = sb.AppendLine("            return writer.WrittenCount;");
        _ = sb.AppendLine("        }");
        _ = sb.AppendLine("        finally");
        _ = sb.AppendLine("        {");
        _ = sb.AppendLine("            writer.Dispose();");
        _ = sb.AppendLine("        }");
        _ = sb.AppendLine("    }");
    }
}
