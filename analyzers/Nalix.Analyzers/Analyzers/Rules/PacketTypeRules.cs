// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Nalix.Analyzers.Analyzers.Internal;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers.Rules;

/// <summary>
/// Rules for packet types: self type arguments, <c>Deserialize</c> overloads and static opcodes. One instance serves one
/// compilation: it remembers the static opcodes seen so far to find duplicates.
/// </summary>
internal sealed class PacketTypeRules
{
    private readonly ConcurrentDictionary<ushort, INamedTypeSymbol> _globalPacketOpcodes = new();

    internal void AnalyzePacketType(SymbolAnalysisContext context, INamedTypeSymbol typeSymbol, SymbolSet symbols)
    {
        INamedTypeSymbol? baseType = typeSymbol.BaseType;
        bool isPacketBaseSelfType = false;
        if (baseType is not null
            && baseType.IsGenericType
            && SymbolMatching.IsSymbol(baseType.ConstructedFrom, symbols.PacketBaseType))
        {
            ITypeSymbol selfTypeArgument = baseType.TypeArguments[0];
            if (!SymbolMatching.IsSymbol(selfTypeArgument, typeSymbol))
            {
                Location? location = typeSymbol.Locations.FirstOrDefault(static l => l.IsInSource);
                if (location is not null)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.PacketBaseSelfTypeMismatch,
                        location,
                        typeSymbol.Name,
                        selfTypeArgument.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
                }
            }
            else
            {
                isPacketBaseSelfType = true;
            }
        }

        foreach (INamedTypeSymbol implementedInterface in typeSymbol.AllInterfaces.OfType<INamedTypeSymbol>())
        {
            if (!implementedInterface.IsGenericType
                || !SymbolMatching.IsSymbol(implementedInterface.ConstructedFrom, symbols.PacketDeserializerType))
            {
                continue;
            }

            ITypeSymbol selfTypeArgument = implementedInterface.TypeArguments[0];
            if (!SymbolMatching.IsSymbol(selfTypeArgument, typeSymbol))
            {
                Location? location = typeSymbol.Locations.FirstOrDefault(static l => l.IsInSource);
                if (location is not null)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.PacketDeserializerSelfTypeMismatch,
                        location,
                        typeSymbol.Name,
                        selfTypeArgument.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
                }
            }
        }

        if (isPacketBaseSelfType)
        {
            AnalyzePacketBaseDeserializeContract(context, typeSymbol);

            if (HasPacketRegistrationAttribute(typeSymbol, symbols)
                && PacketShape.TryGetPacketStaticOpCode(typeSymbol, context.CancellationToken, out ushort staticOpCode, out Location? opCodeLocation))
            {
                INamedTypeSymbol existing = _globalPacketOpcodes.GetOrAdd(staticOpCode, typeSymbol);
                if (!SymbolMatching.IsSymbol(existing, typeSymbol) && opCodeLocation is not null)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.DuplicatePacketStaticOpCode,
                        opCodeLocation,
                        typeSymbol.Name,
                        staticOpCode,
                        existing.Name));
                }
            }
        }
    }

    private static bool HasPacketRegistrationAttribute(INamedTypeSymbol typeSymbol, SymbolSet symbols)
    {
        if (SymbolMatching.HasAttribute(typeSymbol, symbols.PacketAttribute))
        {
            return true;
        }

        foreach (AttributeData attr in typeSymbol.GetAttributes())
        {
            if (attr.AttributeClass?.Name is "Packet" or "PacketAttribute")
            {
                return true;
            }
        }

        return false;
    }

    internal static void AnalyzeDeserializeOverloads(SymbolAnalysisContext context, INamedTypeSymbol typeSymbol, SymbolSet symbols)
    {
        // NALIX052 is a packet-shape rule. Skip utility/static helper types that
        // happen to expose Deserialize overloads (for example LiteSerializer).
        bool isPacketLikeType =
            PacketShape.InheritsPacketBase(typeSymbol, symbols)
            || SymbolMatching.Implements(typeSymbol, symbols.PacketInterface)
            || typeSymbol.AllInterfaces
                .OfType<INamedTypeSymbol>()
                .Any(interfaceSymbol =>
                    interfaceSymbol.IsGenericType
                    && SymbolMatching.IsSymbol(interfaceSymbol.ConstructedFrom, symbols.PacketDeserializerType));

        if (!isPacketLikeType)
        {
            return;
        }

        bool hasAnyDeserialize = false;
        bool hasReadOnlySpanDeserialize = false;

        foreach (IMethodSymbol method in EnumerateDeserializeMethods(typeSymbol))
        {
            if (!method.IsStatic
                || method.DeclaredAccessibility != Accessibility.Public)
            {
                continue;
            }

            hasAnyDeserialize = true;

            if (IsValidPacketDeserializeSignature(method, typeSymbol))
            {
                hasReadOnlySpanDeserialize = true;
                break;
            }
        }

        if (hasAnyDeserialize && !hasReadOnlySpanDeserialize)
        {
            DiagnosticReporter.Report(context, DiagnosticDescriptors.PacketDeserializeSpanOverloadMissing, typeSymbol, typeSymbol.Name);
        }
    }

    private static void AnalyzePacketBaseDeserializeContract(SymbolAnalysisContext context, INamedTypeSymbol typeSymbol)
    {
        ImmutableArray<IMethodSymbol> declaredSpanDeserializeMethods = [.. typeSymbol.GetMembers("Deserialize")
            .OfType<IMethodSymbol>()
            .Where(static method =>
                method.MethodKind == MethodKind.Ordinary
                && IsReadOnlySpanByteType(method.Parameters.FirstOrDefault()?.Type))];

        if (declaredSpanDeserializeMethods.Length > 0)
        {
            if (declaredSpanDeserializeMethods.Any(method => IsValidPacketDeserializeSignature(method, typeSymbol)))
            {
                return;
            }

            DiagnosticReporter.Report(context, DiagnosticDescriptors.PacketDeserializeSignatureInvalid, typeSymbol, typeSymbol.Name);
            return;
        }

        foreach (IMethodSymbol method in EnumerateDeserializeMethods(typeSymbol))
        {
            if (IsValidPacketDeserializeSignature(method, typeSymbol))
            {
                return;
            }
        }

        DiagnosticReporter.Report(context, DiagnosticDescriptors.PacketBaseMissingDeserializeMethod, typeSymbol, typeSymbol.Name);
    }

    private static bool IsValidPacketDeserializeSignature(IMethodSymbol method, INamedTypeSymbol containingType)
        => method.IsStatic
           && method.DeclaredAccessibility == Accessibility.Public
           && method.Parameters.Length == 1
           && IsReadOnlySpanByteType(method.Parameters[0].Type)
           && SymbolMatching.IsSymbol(method.ReturnType, containingType);

    private static IEnumerable<IMethodSymbol> EnumerateDeserializeMethods(INamedTypeSymbol typeSymbol)
    {
        for (INamedTypeSymbol? current = typeSymbol; current is not null; current = current.BaseType)
        {
            foreach (IMethodSymbol method in current.GetMembers("Deserialize")
                .OfType<IMethodSymbol>()
                .Where(static method => method.MethodKind == MethodKind.Ordinary))
            {
                yield return method;
            }
        }
    }

    private static bool IsReadOnlySpanByteType(ITypeSymbol? type)
        => type is INamedTypeSymbol parameterType
           && parameterType.OriginalDefinition.MetadataName == "ReadOnlySpan`1"
           && parameterType.OriginalDefinition.ContainingNamespace.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == "global::System"
           && parameterType.TypeArguments.Length == 1
           && parameterType.TypeArguments[0].SpecialType == SpecialType.System_Byte;
}
