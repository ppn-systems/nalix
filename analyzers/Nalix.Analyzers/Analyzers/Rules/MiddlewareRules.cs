// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Nalix.Analyzers.Analyzers.Internal;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers.Rules;

/// <summary>Rules for packet middleware types and their registration with <c>WithMiddleware</c>.</summary>
internal static class MiddlewareRules
{
    internal static void AnalyzeMiddlewareType(SymbolAnalysisContext context, INamedTypeSymbol typeSymbol, SymbolSet symbols)
    {
        if (!SymbolMatching.ImplementsOpenGeneric(typeSymbol, symbols.PacketMiddlewareType))
        {
            return;
        }

        AttributeData? orderAttribute = SymbolMatching.FindInheritedAttribute(typeSymbol, symbols.MiddlewareOrderAttribute);
        // MiddlewareStageAttribute is inherited too, and the pipeline reads it the same way as MiddlewareOrderAttribute.
        AttributeData? stageAttribute = SymbolMatching.FindInheritedAttribute(typeSymbol, symbols.MiddlewareStageAttribute);

        if (orderAttribute is null)
        {
            DiagnosticReporter.Report(context, DiagnosticDescriptors.PacketMiddlewareMissingOrder, typeSymbol, typeSymbol.Name);
        }

        if (stageAttribute is not null && IsInboundAlwaysExecute(stageAttribute, symbols.MiddlewareStageType))
        {
            DiagnosticReporter.Report(context, DiagnosticDescriptors.InboundMiddlewareAlwaysExecuteIgnored, typeSymbol, typeSymbol.Name);
        }
    }

    internal static void AnalyzeWithMiddlewareInvocation(OperationAnalysisContext context, IInvocationOperation invocation, SymbolSet symbols)
    {
        if (invocation.Instance?.Type is not INamedTypeSymbol dispatchOptionsType || dispatchOptionsType.TypeArguments.Length != 1)
        {
            return;
        }

        ITypeSymbol dispatcherPacketType = dispatchOptionsType.TypeArguments[0];
        IArgumentOperation? middlewareArgument = invocation.Arguments.FirstOrDefault();
        if (middlewareArgument is not null && OperationValues.IsNullLiteral(middlewareArgument.Value))
        {
            DiagnosticReporter.Report(context, DiagnosticDescriptors.MiddlewareRegistrationNullLiteral, invocation.Syntax.GetLocation(), invocation.TargetMethod.Name);
            return;
        }

        ITypeSymbol? middlewareType = middlewareArgument is null ? null : OperationValues.GetUnderlyingType(middlewareArgument.Value);
        if (middlewareType is null)
        {
            return;
        }

        IEnumerable<INamedTypeSymbol> middlewareInterfaces = GetSelfAndAllInterfaces(middlewareType)
            .Where(i => i.IsGenericType && SymbolMatching.IsSymbol(i.OriginalDefinition, symbols.PacketMiddlewareType));

        bool isCompatible = middlewareInterfaces.Any(i => SymbolMatching.IsAssignable(dispatcherPacketType, i.TypeArguments[0]));
        if (!isCompatible)
        {
            DiagnosticReporter.Report(
                context,
                DiagnosticDescriptors.MiddlewareTypeMismatch,
                invocation.Syntax.GetLocation(),
                middlewareType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                dispatcherPacketType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
        }
    }

    internal static void AnalyzeMiddlewareRegistrationDuplicateOrder(
        OperationAnalysisContext context,
        IInvocationOperation invocation,
        SymbolSet symbols)
    {
        if (invocation.Arguments.Length != 1)
        {
            return;
        }

        ITypeSymbol? currentType = OperationValues.GetUnderlyingType(invocation.Arguments[0].Value);
        if (currentType is null)
        {
            return;
        }

        int? currentOrder = GetMiddlewareOrder(currentType, symbols.MiddlewareOrderAttribute);
        if (currentOrder is null)
        {
            return;
        }

        IOperation? current = invocation.Instance;
        while (current is not null)
        {
            if (current is IInvocationOperation prevInvocation)
            {
                if (prevInvocation.TargetMethod.Name == "WithMiddleware" && prevInvocation.Arguments.Length == 1)
                {
                    ITypeSymbol? prevType = OperationValues.GetUnderlyingType(prevInvocation.Arguments[0].Value);
                    if (prevType is not null)
                    {
                        int? prevOrder = GetMiddlewareOrder(prevType, symbols.MiddlewareOrderAttribute);
                        if (prevOrder.HasValue)
                        {
                            if (prevOrder.Value == currentOrder.Value)
                            {
                                DiagnosticReporter.Report(
                                    context,
                                    DiagnosticDescriptors.MiddlewareRegistrationDuplicateOrder,
                                    invocation.Syntax.GetLocation(),
                                    currentType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                                    currentOrder.Value,
                                    prevType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
                                return;
                            }
                        }
                    }
                }
                current = prevInvocation.Instance;
            }
            else if (current is IConversionOperation conversion)
            {
                current = conversion.Operand;
            }
            else
            {
                break;
            }
        }
    }

    private static int? GetMiddlewareOrder(ITypeSymbol typeSymbol, INamedTypeSymbol? middlewareOrderAttribute)
    {
        AttributeData? attribute = SymbolMatching.FindInheritedAttribute(typeSymbol, middlewareOrderAttribute);

        if (attribute?.ConstructorArguments.Length != 1)
        {
            return null;
        }

        object? value = attribute.ConstructorArguments[0].Value;
        return value switch
        {
            int intValue => intValue,
            short shortValue => shortValue,
            byte byteValue => byteValue,
            sbyte sbyteValue => sbyteValue,
            _ => null
        };
    }

    private static bool IsInboundAlwaysExecute(AttributeData stageAttribute, INamedTypeSymbol? middlewareStageType)
    {
        if (stageAttribute.ConstructorArguments.Length != 1
            || stageAttribute.ConstructorArguments[0].Type is null
            || !SymbolMatching.IsSymbol(stageAttribute.ConstructorArguments[0].Type, middlewareStageType)
            || stageAttribute.ConstructorArguments[0].Value is not byte stageValue
            || stageValue != 0)
        {
            return false;
        }

        foreach (KeyValuePair<string, TypedConstant> namedArgument in stageAttribute.NamedArguments)
        {
            if (namedArgument.Key == "AlwaysExecute"
                && namedArgument.Value.Value is bool alwaysExecute
                && alwaysExecute)
            {
                return true;
            }
        }

        return false;
    }

    private static IEnumerable<INamedTypeSymbol> GetSelfAndAllInterfaces(ITypeSymbol type)
    {
        // A middleware held as the interface itself, or as a type parameter constrained to it, does not list that
        // interface among its own AllInterfaces.
        IEnumerable<ITypeSymbol> roots = type is ITypeParameterSymbol typeParameter ? typeParameter.ConstraintTypes : [type];
        foreach (ITypeSymbol root in roots)
        {
            if (root is INamedTypeSymbol { TypeKind: TypeKind.Interface } rootInterface)
            {
                yield return rootInterface;
            }

            foreach (INamedTypeSymbol implemented in root.AllInterfaces)
            {
                yield return implemented;
            }
        }
    }
}
