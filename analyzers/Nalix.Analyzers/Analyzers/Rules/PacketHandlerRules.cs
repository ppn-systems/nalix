// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Nalix.Analyzers.Analyzers.Internal;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers.Rules;

/// <summary>
/// Rules for <c>[PacketHandler]</c> types and their <c>[PacketOpcode]</c> methods. One instance serves one compilation:
/// it remembers the opcodes and handler names seen so far to find duplicates.
/// </summary>
internal sealed class PacketHandlerRules
{
    private readonly ConcurrentDictionary<string, (IMethodSymbol Method, INamedTypeSymbol Controller)> _globalOpcodes = new();
    private readonly ConcurrentDictionary<string, INamedTypeSymbol> _controllerNames = new(StringComparer.OrdinalIgnoreCase);

    internal void AnalyzeControllerType(SymbolAnalysisContext context, INamedTypeSymbol typeSymbol, SymbolSet symbols)
    {
        string ns = typeSymbol.ContainingNamespace.ToDisplayString();
        string? explicitName = HandlerShape.GetPacketHandlerName(typeSymbol, symbols.ControllerAttribute);
        string controllerName = explicitName ?? typeSymbol.Name;

        // A controller without an explicit name is known by its type, so nested controllers that share a simple
        // name inside different containing types are distinct, not duplicates. So are Foo and Foo<T>, which is why
        // the key uses the metadata name (Foo`1).
        string scope = explicitName is null ? typeSymbol.ContainingType?.ToDisplayString() ?? ns : ns;
        string controllerKey = $"{scope}.{explicitName ?? typeSymbol.MetadataName}";

        INamedTypeSymbol existing = _controllerNames.GetOrAdd(controllerKey, typeSymbol);
        if (!SymbolMatching.IsSymbol(existing, typeSymbol))
        {
            DiagnosticReporter.Report(
                context,
                DiagnosticDescriptors.DuplicatePacketHandlerName,
                typeSymbol,
                controllerName,
                existing.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                typeSymbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
        }

        ImmutableArray<IMethodSymbol> methods = [.. typeSymbol.GetMembers()
            .OfType<IMethodSymbol>()
            .Where(static method => method.MethodKind == MethodKind.Ordinary
                && method.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal
                && !method.IsImplicitlyDeclared)];

        foreach (IGrouping<ushort, IMethodSymbol> duplicateGroup in methods
                     .Select(method => (Method: method, Opcode: HandlerShape.GetOpcode(method, symbols.PacketOpcodeAttribute)))
                     .Where(entry => entry.Opcode.HasValue)
                     .GroupBy(entry => entry.Opcode!.Value, entry => entry.Method)
                     .Where(group => group.Count() > 1))
        {
            foreach (IMethodSymbol duplicateMethod in duplicateGroup)
            {
                Location? location = duplicateMethod.Locations.FirstOrDefault(static l => l.IsInSource);
                if (location is null)
                {
                    continue;
                }

                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.DuplicateControllerOpcode,
                    location,
                    duplicateMethod.Name,
                    duplicateGroup.Key));
            }
        }

        foreach (IMethodSymbol methodSymbol in methods)
        {
            if (methodSymbol.IsOverride)
            {
                continue;
            }

            ushort? opcode = HandlerShape.GetOpcode(methodSymbol, symbols.PacketOpcodeAttribute);
            bool isCandidate = HandlerShape.IsNalixHandlerCandidate(methodSymbol, symbols);

            if (opcode.HasValue)
            {
                if (methodSymbol.IsGenericMethod)
                {
                    DiagnosticReporter.Report(context, DiagnosticDescriptors.GenericPacketHandlerMethod, methodSymbol, methodSymbol.Name);
                }

                if (opcode.Value < 0x0100 && !HasInternalByPass(methodSymbol, typeSymbol, symbols))
                {
                    DiagnosticReporter.Report(context, DiagnosticDescriptors.ReservedOpCodeRange, methodSymbol, methodSymbol.Name, opcode.Value);
                }

                string opcodeKey = $"{ns}.{opcode.Value}";
                (IMethodSymbol Method, INamedTypeSymbol Controller) = _globalOpcodes.GetOrAdd(opcodeKey, (methodSymbol, typeSymbol));
                if (!SymbolMatching.IsSymbol(Controller, typeSymbol))
                {
                    DiagnosticReporter.Report(context, DiagnosticDescriptors.GlobalDuplicateOpcode, methodSymbol, methodSymbol.Name, opcode.Value, Method.Name, Controller.Name);
                }

                if (!HandlerShape.HasSupportedParameterSignature(methodSymbol, symbols))
                {
                    DiagnosticReporter.Report(context, DiagnosticDescriptors.InvalidControllerHandlerSignature, methodSymbol, methodSymbol.Name);
                }
                else
                {
                    ReportPacketContextMismatchIfAny(context, methodSymbol, symbols);
                }

                if (!HandlerShape.HasSupportedReturnType(methodSymbol.ReturnType, symbols))
                {
                    DiagnosticReporter.Report(
                        context,
                        DiagnosticDescriptors.UnsupportedControllerHandlerReturnType,
                        methodSymbol,
                        methodSymbol.Name,
                        methodSymbol.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
                }
            }
            else if (isCandidate)
            {
                DiagnosticReporter.Report(context, DiagnosticDescriptors.ControllerMethodRequiresOpcode, methodSymbol, methodSymbol.Name);
            }
        }
    }

    private static bool HasInternalByPass(IMethodSymbol methodSymbol, INamedTypeSymbol typeSymbol, SymbolSet symbols)
    {
        return SymbolMatching.HasAttribute(methodSymbol, symbols.ReservedOpcodePermittedAttribute)
               || SymbolMatching.HasAttribute(typeSymbol, symbols.ReservedOpcodePermittedAttribute);
    }

    private static void ReportPacketContextMismatchIfAny(SymbolAnalysisContext context, IMethodSymbol methodSymbol, SymbolSet symbols)
    {
        if (!HandlerShape.TryGetPacketContextType(methodSymbol, symbols.PacketContextType, out ITypeSymbol? packetContextType)
            || packetContextType is null)
        {
            return;
        }

        if (methodSymbol.ContainingType is not INamedTypeSymbol controllerType)
        {
            return;
        }

        IEnumerable<ITypeSymbol> legacyPacketTypes = controllerType.GetMembers()
            .OfType<IMethodSymbol>()
            .Where(method => !SymbolMatching.IsSymbol(method, methodSymbol))
            .Where(method => SymbolMatching.HasAttribute(method, symbols.PacketOpcodeAttribute))
            .Select(method => HandlerShape.GetLegacyPacketType(method, symbols))
            .Where(static type => type is not null)!;

        foreach (ITypeSymbol legacyPacketType in legacyPacketTypes)
        {
            if (!SymbolMatching.IsSymbol(legacyPacketType, packetContextType))
            {
                DiagnosticReporter.Report(
                    context,
                    DiagnosticDescriptors.PacketContextTypeMismatch,
                    methodSymbol,
                    methodSymbol.Name,
                    packetContextType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                    legacyPacketType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
                break;
            }
        }
    }

    internal static void AnalyzeMethod(SymbolAnalysisContext context, SymbolSet symbols)
    {
        IMethodSymbol method = (IMethodSymbol)context.Symbol;
        AnalyzePacketOpcodeOnNonController(context, method, symbols);
        AnalyzeOpCodeDocumentation(context, method, symbols);
    }

    private static void AnalyzePacketOpcodeOnNonController(SymbolAnalysisContext context, IMethodSymbol method, SymbolSet symbols)
    {
        if (!SymbolMatching.HasAttribute(method, symbols.PacketOpcodeAttribute))
        {
            return;
        }

        if (method.ContainingType is null || SymbolMatching.HasAttribute(method.ContainingType, symbols.ControllerAttribute))
        {
            return;
        }

        DiagnosticReporter.Report(
            context,
            DiagnosticDescriptors.PacketOpcodeOnNonControllerType,
            method,
            method.Name,
            method.ContainingType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
    }

    private static void AnalyzeOpCodeDocumentation(SymbolAnalysisContext context, IMethodSymbol method, SymbolSet symbols)
    {
        ushort? opcode = HandlerShape.GetOpcode(method, symbols.PacketOpcodeAttribute);
        if (!opcode.HasValue)
        {
            return;
        }

        string? xml = method.GetDocumentationCommentXml();
        if (string.IsNullOrEmpty(xml))
        {
            return;
        }

        // Look for standalone 0xXXXX values: a longer literal such as a 32-bit magic number is not an opcode, and the
        // documentation is in sync as long as one of the values it mentions is the attribute's opcode.
        ushort? firstDocOpcode = null;
        foreach (Match match in Regex.Matches(xml, @"\b0x([0-9A-Fa-f]{1,4})\b"))
        {
            if (!ushort.TryParse(match.Groups[1].Value, NumberStyles.HexNumber, null, out ushort docOpcode))
            {
                continue;
            }

            if (docOpcode == opcode.Value)
            {
                return;
            }

            firstDocOpcode ??= docOpcode;
        }

        if (firstDocOpcode.HasValue)
        {
            DiagnosticReporter.Report(context, DiagnosticDescriptors.OpCodeDocMismatch, method, method.Name, firstDocOpcode.Value, opcode.Value);
        }
    }

    internal static void AnalyzeRedundantPacketContextPacketCast(
        SyntaxNodeAnalysisContext context,
        MethodDeclarationSyntax methodDeclaration,
        IMethodSymbol methodSymbol,
        SymbolSet symbols)
    {
        if (methodSymbol.Parameters.Length == 0)
        {
            return;
        }

        // The canonical handler takes IPacketContext<T>, whose Packet is typed T just like PacketContext<T>.Packet.
        if (methodSymbol.Parameters[0].Type is not INamedTypeSymbol firstParamType
            || !HandlerShape.IsPacketContext(firstParamType, symbols)
            || firstParamType.TypeArguments.Length != 1)
        {
            return;
        }

        ITypeSymbol packetType = firstParamType.TypeArguments[0];
        string contextParamName = methodSymbol.Parameters[0].Name;

        foreach (CastExpressionSyntax cast in methodDeclaration.DescendantNodes().OfType<CastExpressionSyntax>())
        {
            ITypeSymbol? castType = context.SemanticModel.GetTypeInfo(cast.Type, context.CancellationToken).Type;
            if (castType is null || !SymbolMatching.IsSymbol(castType, packetType))
            {
                continue;
            }

            if (cast.Expression is MemberAccessExpressionSyntax
                {
                    Expression: IdentifierNameSyntax { Identifier.ValueText: var identifierName },
                    Name.Identifier.ValueText: "Packet"
                }
                && identifierName == contextParamName)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.RedundantPacketContextPacketCast,
                    cast.GetLocation(),
                    methodSymbol.Name,
                    packetType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                    contextParamName));
            }
        }
    }
}
