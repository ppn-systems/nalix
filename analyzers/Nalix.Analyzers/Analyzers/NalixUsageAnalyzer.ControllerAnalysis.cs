// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers;

public sealed partial class NalixUsageAnalyzer
{
    private static void AnalyzeControllerType(
        SymbolAnalysisContext context,
        INamedTypeSymbol typeSymbol,
        SymbolSet symbols,
        ConcurrentDictionary<string, (IMethodSymbol Method, INamedTypeSymbol Controller)> globalOpcodes,
        ConcurrentDictionary<string, INamedTypeSymbol> controllerNames)
    {
        string ns = typeSymbol.ContainingNamespace.ToDisplayString();
        string? explicitName = GetPacketHandlerName(typeSymbol, symbols.ControllerAttribute);
        string controllerName = explicitName ?? typeSymbol.Name;

        // A controller without an explicit name is known by its type, so nested controllers that share a simple
        // name inside different containing types are distinct, not duplicates.
        string scope = explicitName is null ? typeSymbol.ContainingType?.ToDisplayString() ?? ns : ns;
        string controllerKey = $"{scope}.{controllerName}";

        INamedTypeSymbol existing = controllerNames.GetOrAdd(controllerKey, typeSymbol);
        if (!IsSymbol(existing, typeSymbol))
        {
            Report(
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
                     .Select(method => (Method: method, Opcode: GetOpcode(method, symbols.PacketOpcodeAttribute)))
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

            ushort? opcode = GetOpcode(methodSymbol, symbols.PacketOpcodeAttribute);
            bool isCandidate = IsNalixHandlerCandidate(methodSymbol, symbols);

            if (opcode.HasValue)
            {
                if (methodSymbol.IsGenericMethod)
                {
                    Report(context, DiagnosticDescriptors.GenericPacketHandlerMethod, methodSymbol, methodSymbol.Name);
                }

                if (opcode.Value < 0x0100 && !HasInternalByPass(methodSymbol, typeSymbol, symbols))
                {
                    Report(context, DiagnosticDescriptors.ReservedOpCodeRange, methodSymbol, methodSymbol.Name, opcode.Value);
                }

                string opcodeKey = $"{ns}.{opcode.Value}";
                (IMethodSymbol Method, INamedTypeSymbol Controller) = globalOpcodes.GetOrAdd(opcodeKey, (methodSymbol, typeSymbol));
                if (!IsSymbol(Controller, typeSymbol))
                {
                    Report(context, DiagnosticDescriptors.GlobalDuplicateOpcode, methodSymbol, methodSymbol.Name, opcode.Value, Method.Name, Controller.Name);
                }

                if (!HasSupportedParameterSignature(methodSymbol, symbols))
                {
                    Report(context, DiagnosticDescriptors.InvalidControllerHandlerSignature, methodSymbol, methodSymbol.Name);
                }
                else
                {
                    ReportPacketContextMismatchIfAny(context, methodSymbol, symbols);
                }

                if (!HasSupportedReturnType(methodSymbol.ReturnType, symbols))
                {
                    Report(
                        context,
                        DiagnosticDescriptors.UnsupportedControllerHandlerReturnType,
                        methodSymbol,
                        methodSymbol.Name,
                        methodSymbol.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
                }
            }
            else if (isCandidate)
            {
                Report(context, DiagnosticDescriptors.ControllerMethodRequiresOpcode, methodSymbol, methodSymbol.Name);
            }
        }
    }

    // Canonical handler shape: first parameter is IPacketContext<T>, optional trailing parameters must be annotated with [FromScope]
    private static bool HasSupportedParameterSignature(IMethodSymbol methodSymbol, SymbolSet symbols)
    {
        ImmutableArray<IParameterSymbol> parameters = methodSymbol.Parameters;
        if (parameters.Length == 0 || !IsPacketContext(parameters[0].Type, symbols))
        {
            return false;
        }

        for (int i = 1; i < parameters.Length; i++)
        {
            IParameterSymbol param = parameters[i];
            if (!param.Type.IsReferenceType)
            {
                return false;
            }

            if (symbols.FromScopeAttribute is not null && HasAttribute(param, symbols.FromScopeAttribute))
            {
                continue;
            }

            if (param.GetAttributes().Any(a =>
                a.AttributeClass?.ToDisplayString() == "Nalix.Abstractions.Injection.FromScopeAttribute"
                || (symbols.FromScopeAttribute is null && a.AttributeClass?.Name is "FromScope" or "FromScopeAttribute")))
            {
                continue;
            }

            return false;
        }

        return true;
    }

    private static bool HasSupportedReturnType(ITypeSymbol returnType, SymbolSet symbols)
    {
        if (returnType.SpecialType == SpecialType.System_Void)
        {
            return true;
        }

        if (IsSymbol(returnType, symbols.TaskType)
            || IsSymbol(returnType, symbols.ValueTaskType))
        {
            return true;
        }

        if (Implements(returnType, symbols.PacketInterface))
        {
            return true;
        }

        if (returnType is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Byte })
        {
            return true;
        }

        if (IsSymbol(returnType, symbols.MemoryByteType)
            || IsSymbol(returnType, symbols.ReadOnlyMemoryByteType))
        {
            return true;
        }

        if (returnType is INamedTypeSymbol namedReturnType && namedReturnType.IsGenericType)
        {
            if (IsSymbol(namedReturnType.ConstructedFrom, symbols.GenericTaskType)
                || IsSymbol(namedReturnType.ConstructedFrom, symbols.GenericValueTaskType))
            {
                return namedReturnType.TypeArguments.Length == 1
                    && HasSupportedReturnType(namedReturnType.TypeArguments[0], symbols);
            }

            // Streaming handlers: the dispatcher sends every packet an IAsyncEnumerable<IPacket> yields.
            return namedReturnType.ConstructedFrom.ToDisplayString() == "System.Collections.Generic.IAsyncEnumerable<T>"
                && Implements(namedReturnType.TypeArguments[0], symbols.PacketInterface);
        }

        return false;
    }

    private static void AnalyzeMethod(SymbolAnalysisContext context, SymbolSet symbols)
    {
        IMethodSymbol method = (IMethodSymbol)context.Symbol;
        AnalyzePacketOpcodeOnNonController(context, method, symbols);
        AnalyzeOpCodeDocumentation(context, method, symbols);
    }

    private static void AnalyzePacketOpcodeOnNonController(SymbolAnalysisContext context, IMethodSymbol method, SymbolSet symbols)
    {
        if (!HasAttribute(method, symbols.PacketOpcodeAttribute))
        {
            return;
        }

        if (method.ContainingType is null || HasAttribute(method.ContainingType, symbols.ControllerAttribute))
        {
            return;
        }

        Report(
            context,
            DiagnosticDescriptors.PacketOpcodeOnNonControllerType,
            method,
            method.Name,
            method.ContainingType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
    }

    private static void AnalyzeOpCodeDocumentation(SymbolAnalysisContext context, IMethodSymbol method, SymbolSet symbols)
    {
        ushort? opcode = GetOpcode(method, symbols.PacketOpcodeAttribute);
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
            Report(context, DiagnosticDescriptors.OpCodeDocMismatch, method, method.Name, firstDocOpcode.Value, opcode.Value);
        }
    }
}
