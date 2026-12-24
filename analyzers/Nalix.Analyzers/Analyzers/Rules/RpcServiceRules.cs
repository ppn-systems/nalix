// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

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
            if (IsMissingRpcServiceAttribute(typeSymbol, symbols))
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

    // An interface without [RpcService] that a client could be generated for. One method must return an SDK RPC type,
    // so that ordinary interfaces with Task-returning methods stay silent.
    private static bool IsMissingRpcServiceAttribute(INamedTypeSymbol typeSymbol, SymbolSet symbols)
    {
        if (symbols.RpcServiceAttribute is null || symbols.RpcCallType is null || symbols.RpcStreamType is null)
        {
            return false;
        }

        // No client is generated for a generic interface or one nested in a generic type (NALIX069);
        // IsGenericType covers both.
        if (typeSymbol.IsGenericType)
        {
            return false;
        }

        bool returnsRpcType = false;
        foreach (ISymbol member in typeSymbol.GetMembers())
        {
            if (!IsSupportedRpcMember(member, symbols))
            {
                return false;
            }

            ITypeSymbol returnType = ((IMethodSymbol)member).ReturnType.OriginalDefinition;
            returnsRpcType |= SymbolMatching.IsSymbol(returnType, symbols.RpcCallType)
                || SymbolMatching.IsSymbol(returnType, symbols.RpcStreamType);
        }

        if (!returnsRpcType)
        {
            return false;
        }

        // The generated client implements inherited members too, so they must be supported as well.
        foreach (INamedTypeSymbol baseInterface in typeSymbol.AllInterfaces)
        {
            foreach (ISymbol member in baseInterface.GetMembers())
            {
                if (!IsSupportedRpcMember(member, symbols))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static bool IsSupportedRpcMember(ISymbol member, SymbolSet symbols)
        => member is IMethodSymbol { MethodKind: MethodKind.Ordinary, IsStatic: false } method
           && HasSupportedReturnType(method, symbols)
           && HasSupportedParameters(method, symbols);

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
