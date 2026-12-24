// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Nalix.Analyzers.Analyzers.Internal;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers.Rules;

/// <summary>Rules for the members of <c>[RpcService]</c> interfaces.</summary>
internal static class RpcServiceRules
{
    internal static void AnalyzeRpcServiceType(SymbolAnalysisContext context, INamedTypeSymbol typeSymbol, SymbolSet symbols)
    {
        if (typeSymbol.TypeKind != TypeKind.Interface)
        {
            return;
        }

        if (!SymbolMatching.HasAttribute(typeSymbol, symbols.RpcServiceAttribute))
        {
            if (IsMissingRpcServiceAttribute(typeSymbol, symbols, context.Compilation))
            {
                DiagnosticReporter.Report(context, DiagnosticDescriptors.RpcServiceMissingAttribute, typeSymbol, typeSymbol.Name);
            }

            return;
        }

        foreach (ISymbol member in typeSymbol.GetMembers())
        {
            if (member.Kind != SymbolKind.Method)
            {
                DiagnosticReporter.Report(context, DiagnosticDescriptors.RpcServiceContainsInvalidMembers, member, typeSymbol.Name, member.Name);
                continue;
            }

            IMethodSymbol method = (IMethodSymbol)member;
            if (method.MethodKind != MethodKind.Ordinary)
            {
                continue;
            }

            AnalyzeRpcMethod(context, method, symbols);
        }
    }

    // An interface without [RpcService] for which adding it gives a client that compiles; when in doubt, silent. One
    // method must return an SDK RPC type, so that ordinary interfaces with Task-returning methods stay silent. The
    // conditions here are stricter than NALIX100-102 and must not change what those report.
    private static bool IsMissingRpcServiceAttribute(INamedTypeSymbol typeSymbol, SymbolSet symbols, Compilation compilation)
    {
        if (symbols.RpcServiceAttribute is null || symbols.RpcCallType is null || symbols.RpcStreamType is null)
        {
            return false;
        }

        // No client is generated for a generic interface or one nested in a generic type (NALIX069);
        // IsGenericType covers both.
        if (typeSymbol.IsGenericType || !ReturnsRpcType(typeSymbol, symbols) || !IsNameableFromAnotherFile(typeSymbol))
        {
            return false;
        }

        // The generated client implements inherited members too.
        HashSet<string> signatures = new(StringComparer.Ordinal);
        if (!AreImplementableMembers(typeSymbol, symbols, compilation, signatures))
        {
            return false;
        }

        foreach (INamedTypeSymbol baseInterface in typeSymbol.AllInterfaces)
        {
            if (!AreImplementableMembers(baseInterface, symbols, compilation, signatures))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ReturnsRpcType(INamedTypeSymbol typeSymbol, SymbolSet symbols)
    {
        foreach (ISymbol member in typeSymbol.GetMembers())
        {
            if (member is IMethodSymbol method
                && (SymbolMatching.IsSymbol(method.ReturnType.OriginalDefinition, symbols.RpcCallType)
                    || SymbolMatching.IsSymbol(method.ReturnType.OriginalDefinition, symbols.RpcStreamType)))
            {
                return true;
            }
        }

        return false;
    }

    // The client is a top-level class in a generated file.
    private static bool IsNameableFromAnotherFile(INamedTypeSymbol typeSymbol)
    {
        for (INamedTypeSymbol? type = typeSymbol; type is not null; type = type.ContainingType)
        {
            if (type.IsFileLocal
                || type.DeclaredAccessibility is Accessibility.Private or Accessibility.Protected or Accessibility.ProtectedAndInternal)
            {
                return false;
            }
        }

        return true;
    }

    private static bool AreImplementableMembers(
        INamedTypeSymbol interfaceSymbol,
        SymbolSet symbols,
        Compilation compilation,
        HashSet<string> signatures)
    {
        // The last condition: RpcClientGenerator implements only one member per signature key.
        foreach (ISymbol member in interfaceSymbol.GetMembers())
        {
            if (member is not IMethodSymbol { MethodKind: MethodKind.Ordinary, IsStatic: false } method
                || method.ReturnsByRef
                || method.ReturnsByRefReadonly
                || !HasSupportedReturnType(method, symbols)
                || !HasSupportedParameters(method, symbols)
                || !IsImplementedByGeneratedCall(method, symbols, compilation)
                || !signatures.Add(GetGeneratorSignatureKey(method)))
            {
                return false;
            }
        }

        return true;
    }

    // What the body emitted by RpcClientGenerator needs beyond the NALIX100 and NALIX101 checks.
    private static bool IsImplementedByGeneratedCall(IMethodSymbol method, SymbolSet symbols, Compilation compilation)
    {
        // Task and ValueTask have no response type: the client only sends, and drops a predicate.
        ITypeSymbol? responseType = method.ReturnType is INamedTypeSymbol { TypeArguments.Length: 1 } namedReturn
            ? namedReturn.TypeArguments[0]
            : null;

        // Task<T> and ValueTask<T> call RequestAsync<T>, which constrains T. RpcCall<T> and RpcStream<T> constrain it
        // themselves.
        if (responseType is not null && !IsRequestResponseType(responseType, symbols, compilation))
        {
            return false;
        }

        for (int i = 0; i < method.Parameters.Length; i++)
        {
            IParameterSymbol parameter = method.Parameters[i];
            if (parameter.RefKind == RefKind.Out)
            {
                return false;
            }

            // The client passes a predicate on as Func<TResponse, bool>.
            if (i > 0
                && responseType is not null
                && parameter.Type is INamedTypeSymbol { TypeArguments.Length: 2 } predicate
                && !compilation.ClassifyCommonConversion(
                    predicate,
                    predicate.OriginalDefinition.Construct(responseType, predicate.TypeArguments[1])).IsImplicit)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsRequestResponseType(ITypeSymbol type, SymbolSet symbols, Compilation compilation)
    {
        return type.TypeKind is TypeKind.Class or TypeKind.TypeParameter
               && type.IsReferenceType
               && symbols.PacketInterface is not null
               && symbols.PacketStaticOpcodeInterface is not null
               && compilation.ClassifyCommonConversion(type, symbols.PacketInterface).IsImplicit
               && compilation.ClassifyCommonConversion(type, symbols.PacketStaticOpcodeInterface).IsImplicit;
    }

    // The key of RpcClientGenerator.GetRpcServiceModel: name and parameter types, so return type, ref kind and generic
    // arity do not tell two members apart.
    private static string GetGeneratorSignatureKey(IMethodSymbol method)
    {
        StringBuilder key = new StringBuilder(method.Name).Append('(');
        foreach (IParameterSymbol parameter in method.Parameters)
        {
            _ = key.Append(parameter.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)).Append(',');
        }

        return key.ToString();
    }

    private static void AnalyzeRpcMethod(SymbolAnalysisContext context, IMethodSymbol method, SymbolSet symbols)
    {
        if (!HasSupportedReturnType(method, symbols))
        {
            DiagnosticReporter.Report(context, DiagnosticDescriptors.RpcServiceInvalidReturnType, method, method.Name);
        }

        if (!HasSupportedParameters(method, symbols))
        {
            DiagnosticReporter.Report(context, DiagnosticDescriptors.RpcServiceInvalidParameters, method, method.Name);
        }
    }

    private static bool HasSupportedReturnType(IMethodSymbol method, SymbolSet symbols)
    {
        return method.ReturnType is INamedTypeSymbol namedReturn
               && (SymbolMatching.IsSymbol(namedReturn.OriginalDefinition, symbols.RpcCallType)
                   || SymbolMatching.IsSymbol(namedReturn.OriginalDefinition, symbols.RpcStreamType)
                   || SymbolMatching.IsSymbol(namedReturn.OriginalDefinition, symbols.ValueTaskType)
                   || SymbolMatching.IsSymbol(namedReturn.OriginalDefinition, symbols.GenericValueTaskType)
                   || SymbolMatching.IsSymbol(namedReturn.OriginalDefinition, symbols.TaskType)
                   || SymbolMatching.IsSymbol(namedReturn.OriginalDefinition, symbols.GenericTaskType));
    }

    // The first parameter is the request packet; the others are the options of the session methods.
    private static bool HasSupportedParameters(IMethodSymbol method, SymbolSet symbols)
    {
        if (method.Parameters.Length == 0 || !SymbolMatching.Implements(method.Parameters[0].Type, symbols.PacketInterface))
        {
            return false;
        }

        for (int i = 1; i < method.Parameters.Length; i++)
        {
            ITypeSymbol paramType = method.Parameters[i].Type;

            if (SymbolMatching.IsSymbol(paramType, symbols.RequestOptionsType)
                || SymbolMatching.IsSymbol(paramType, symbols.CancellationTokenType))
            {
                continue;
            }

            if (paramType is INamedTypeSymbol namedParam)
            {
                // bool? encrypt
                if (namedParam.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T
                    && namedParam.TypeArguments[0].SpecialType == SpecialType.System_Boolean)
                {
                    continue;
                }

                // Func<TResponse, bool> / Func<TResponse, bool>?
                if (namedParam.OriginalDefinition.ToDisplayString() == "System.Func<T, TResult>"
                    && namedParam.TypeArguments[1].SpecialType == SpecialType.System_Boolean)
                {
                    continue;
                }
            }

            return false;
        }

        return true;
    }
}
