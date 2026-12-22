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

        bool hasRpcAttribute = SymbolMatching.HasAttribute(typeSymbol, symbols.RpcServiceAttribute);
        if (!hasRpcAttribute)
        {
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

    private static void AnalyzeRpcMethod(SymbolAnalysisContext context, IMethodSymbol method, SymbolSet symbols)
    {
        // 1. Verify return type
        ITypeSymbol returnType = method.ReturnType;
        bool isSupportedReturnType = false;

        if (returnType is INamedTypeSymbol namedReturn)
        {
            if (SymbolMatching.IsSymbol(namedReturn.OriginalDefinition, symbols.RpcCallType) ||
                SymbolMatching.IsSymbol(namedReturn.OriginalDefinition, symbols.RpcStreamType) ||
                SymbolMatching.IsSymbol(namedReturn.OriginalDefinition, symbols.ValueTaskType) ||
                SymbolMatching.IsSymbol(namedReturn.OriginalDefinition, symbols.GenericValueTaskType) ||
                SymbolMatching.IsSymbol(namedReturn.OriginalDefinition, symbols.TaskType) ||
                SymbolMatching.IsSymbol(namedReturn.OriginalDefinition, symbols.GenericTaskType))
            {
                isSupportedReturnType = true;
            }
        }

        if (!isSupportedReturnType)
        {
            DiagnosticReporter.Report(context, DiagnosticDescriptors.RpcServiceInvalidReturnType, method, method.Name);
        }

        // 2. Verify parameters
        if (method.Parameters.Length == 0)
        {
            DiagnosticReporter.Report(context, DiagnosticDescriptors.RpcServiceInvalidParameters, method, method.Name);
            return;
        }

        ITypeSymbol firstParameterType = method.Parameters[0].Type;
        if (!SymbolMatching.Implements(firstParameterType, symbols.PacketInterface))
        {
            DiagnosticReporter.Report(context, DiagnosticDescriptors.RpcServiceInvalidParameters, method, method.Name);
            return;
        }

        for (int i = 1; i < method.Parameters.Length; i++)
        {
            ITypeSymbol paramType = method.Parameters[i].Type;
            bool isSupportedParam = false;

            if (SymbolMatching.IsSymbol(paramType, symbols.RequestOptionsType) ||
                SymbolMatching.IsSymbol(paramType, symbols.CancellationTokenType))
            {
                isSupportedParam = true;
            }
            else if (paramType is INamedTypeSymbol namedParam)
            {
                if (namedParam.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T &&
                    namedParam.TypeArguments[0].SpecialType == SpecialType.System_Boolean)
                {
                    isSupportedParam = true; // bool? encrypt
                }
                else if (namedParam.OriginalDefinition.ToDisplayString() == "System.Func<T, TResult>" &&
                         namedParam.TypeArguments[1].SpecialType == SpecialType.System_Boolean)
                {
                    isSupportedParam = true; // Func<TResponse, bool> / Func<TResponse, bool>?
                }
            }

            if (!isSupportedParam)
            {
                DiagnosticReporter.Report(context, DiagnosticDescriptors.RpcServiceInvalidParameters, method, method.Name);
                break;
            }
        }
    }
}
