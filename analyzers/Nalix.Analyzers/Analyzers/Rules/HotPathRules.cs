// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Nalix.Analyzers.Analyzers.Internal;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers.Rules;

/// <summary>Rules for allocations in packet handlers and middleware.</summary>
internal static class HotPathRules
{
    private const string NewAdvice = "consider using ObjectPoolManager or recycling instances";
    private const string ArrayAdvice = "rent a buffer, cache the array or use stackalloc";
    private const string CollectionAdvice = "reuse or pool the collection";
    private const string BoxingAdvice = "use a generic or strongly typed API instead of object or an interface";
    private const string ClosureAdvice = "use a static lambda and pass the state as an argument";
    private const string MethodGroupAdvice = "cache the delegate or use a static method";
    private const string LinqAdvice = "use a loop instead";

    internal static void Register(CompilationStartAnalysisContext context, SymbolSet symbols, INamedTypeSymbol? enumerable)
    {
        context.RegisterOperationBlockStartAction(blockContext =>
        {
            // Decided once per method, so ordinary methods get no operation actions. Nothing is captured here: a closure
            // over the method would be allocated on entry, for every method in the compilation.
            if (blockContext.OwningSymbol is IMethodSymbol method && IsNalixHotPath(method, symbols))
            {
                RegisterHotPathMethod(blockContext, method, enumerable);
            }
        });
    }

    private static void RegisterHotPathMethod(OperationBlockStartAnalysisContext context, IMethodSymbol method, INamedTypeSymbol? enumerable)
    {
        context.RegisterOperationAction(c => AnalyzeObjectCreation(c, method), OperationKind.ObjectCreation);
        context.RegisterOperationAction(c => AnalyzeArrayCreation(c, method), OperationKind.ArrayCreation);
        context.RegisterOperationAction(c => AnalyzeCollectionExpression(c, method), OperationKind.CollectionExpression);
        context.RegisterOperationAction(c => AnalyzeConversion(c, method), OperationKind.Conversion);
        context.RegisterOperationAction(c => AnalyzeDelegateCreation(c, method, enumerable), OperationKind.DelegateCreation);
        context.RegisterOperationAction(c => AnalyzeInvocation(c, method, enumerable), OperationKind.Invocation);
    }

    private static void AnalyzeObjectCreation(OperationAnalysisContext context, IMethodSymbol method)
    {
        IObjectCreationOperation creation = (IObjectCreationOperation)context.Operation;

        // Warn for reference types that are not explicitly allowed in hot paths
        if (creation.IsImplicit || creation.Type is not { IsReferenceType: true } type || IsAllowedInHotPath(type))
        {
            return;
        }

        Report(context, method, "an instance of '" + type.Name + "' via 'new'", NewAdvice);
    }

    private static void AnalyzeArrayCreation(OperationAnalysisContext context, IMethodSymbol method)
    {
        IArrayCreationOperation creation = (IArrayCreationOperation)context.Operation;
        if (creation.Type is null || IsZeroLength(creation) || IsStaticData(creation))
        {
            return;
        }

        Report(context, method, "a '" + Display(creation.Type) + "' array", ArrayAdvice);
    }

    private static void AnalyzeCollectionExpression(OperationAnalysisContext context, IMethodSymbol method)
    {
        ICollectionExpressionOperation collection = (ICollectionExpressionOperation)context.Operation;
        if (!IsAllocatingCollection(collection) || collection.Type is not { } type)
        {
            return;
        }

        if (type.TypeKind == TypeKind.Array)
        {
            Report(context, method, "a '" + Display(type) + "' array", ArrayAdvice);
        }
        else
        {
            Report(context, method, "a '" + Display(type) + "' collection", CollectionAdvice);
        }
    }

    private static void AnalyzeConversion(OperationAnalysisContext context, IMethodSymbol method)
    {
        IConversionOperation conversion = (IConversionOperation)context.Operation;

        // IsValueType is false for a type parameter that is not known to be a struct.
        if (conversion.Operand.Type is not { IsValueType: true } source
            || conversion.Type is not { IsReferenceType: true }
            || !conversion.GetConversion().IsBoxing
            || IsStringConcatenationOperand(conversion)
            || IsHasFlagOperand(conversion)
            || IsElementOfParams(conversion))
        {
            return;
        }

        Report(context, method, "a box for '" + Display(source) + "'", BoxingAdvice);
    }

    private static void AnalyzeDelegateCreation(OperationAnalysisContext context, IMethodSymbol method, INamedTypeSymbol? enumerable)
    {
        IDelegateCreationOperation creation = (IDelegateCreationOperation)context.Operation;

        // The LINQ report covers the delegates passed to the call.
        if (creation.Parent is IArgumentOperation { Parent: IInvocationOperation call } && IsReportedLinq(call, enumerable))
        {
            return;
        }

        switch (creation.Target)
        {
            case IAnonymousFunctionOperation function when !function.Symbol.IsStatic:
                if (FindCapture(function) is { } captured)
                {
                    Report(context, method, "a closure that captures '" + captured + "'", ClosureAdvice);
                }

                break;

            case IMethodReferenceOperation reference
                when reference.Method.MethodKind != MethodKind.LocalFunction
                    && (reference.Instance is not null || !reference.Method.IsStatic):
                Report(context, method, "a delegate for instance method '" + reference.Method.Name + "'", MethodGroupAdvice);
                break;

            default:
                break;
        }
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context, IMethodSymbol method, INamedTypeSymbol? enumerable)
    {
        IInvocationOperation invocation = (IInvocationOperation)context.Operation;
        if (!IsReportedLinq(invocation, enumerable) || IsInsideLinqChain(invocation, enumerable))
        {
            return;
        }

        Report(context, method, "through LINQ '" + invocation.TargetMethod.Name + "'", LinqAdvice);
    }

    private static void Report(OperationAnalysisContext context, IMethodSymbol method, string allocation, string advice)
    {
        if (IsOffHotPath(context.Operation))
        {
            return;
        }

        DiagnosticReporter.Report(context, DiagnosticDescriptors.AllocationInHotPath, context.Operation.Syntax, method.Name, allocation, advice);
    }

    // Error and logging code does not run per packet, and attribute arguments do not run at all.
    private static bool IsOffHotPath(IOperation operation)
    {
        for (IOperation? current = operation; current is not null; current = current.Parent)
        {
            if (current.Kind is OperationKind.Throw or OperationKind.CatchClause or OperationKind.Attribute)
            {
                return true;
            }
        }

        return DiagnosticGuards.IsInsideEnabledBranch(operation);
    }

    private static string Display(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);

    private static bool IsZeroLength(IArrayCreationOperation creation)
    {
        foreach (IOperation size in creation.DimensionSizes)
        {
            if (size.ConstantValue.HasValue && size.ConstantValue.Value is 0 or 0U or 0L or 0UL)
            {
                return true;
            }
        }

        return false;
    }

    // The compiler emits constant primitive data converted straight to ReadOnlySpan<T> into the assembly.
    private static bool IsStaticData(IArrayCreationOperation creation)
    {
        if (creation.Parent is not IConversionOperation
            {
                Type: INamedTypeSymbol { Name: "ReadOnlySpan", TypeArguments.Length: 1, ContainingNamespace.Name: "System" } span
            }
            || creation.Type is not IArrayTypeSymbol { Rank: 1 } array
            || array.ElementType.SpecialType is not ((>= SpecialType.System_Boolean and <= SpecialType.System_UInt64)
                or SpecialType.System_Single or SpecialType.System_Double)
            || !SymbolEqualityComparer.Default.Equals(array.ElementType, span.TypeArguments[0])
            || creation.Initializer is not { } initializer)
        {
            return false;
        }

        foreach (IOperation element in initializer.ElementValues)
        {
            if (!element.ConstantValue.HasValue)
            {
                return false;
            }
        }

        return true;
    }

    // Spans and struct collections are not reported, and neither is an empty collection expression.
    private static bool IsAllocatingCollection(ICollectionExpressionOperation collection)
        => !collection.Elements.IsEmpty
            && collection.Type is { TypeKind: TypeKind.Array or TypeKind.Class or TypeKind.Interface } type
            && (type.TypeKind == TypeKind.Array || !IsAllowedInHotPath(type));

    // "a" + number calls ToString on the value; no box is emitted.
    private static bool IsStringConcatenationOperand(IConversionOperation conversion)
        => conversion.IsImplicit && conversion.Parent is
            IBinaryOperation { OperatorKind: BinaryOperatorKind.Add, Type.SpecialType: SpecialType.System_String }
            or ICompoundAssignmentOperation { OperatorKind: BinaryOperatorKind.Add, Type.SpecialType: SpecialType.System_String };

    // The JIT removes the boxes of Enum.HasFlag.
    private static bool IsHasFlagOperand(IConversionOperation conversion)
    {
        IOperation? parent = conversion.Parent is IArgumentOperation argument ? argument.Parent : conversion.Parent;
        return parent is IInvocationOperation
        {
            TargetMethod: { Name: "HasFlag", ContainingType.SpecialType: SpecialType.System_Enum }
        };
    }

    // The report on the implicit params array or collection covers the boxes stored into it.
    private static bool IsElementOfParams(IConversionOperation conversion) => conversion.Parent switch
    {
        IArrayInitializerOperation { Parent: IArrayCreationOperation { IsImplicit: true } array }
            => array.Parent is IArgumentOperation { ArgumentKind: ArgumentKind.ParamArray },
        ICollectionExpressionOperation { Parent: IArgumentOperation { ArgumentKind: ArgumentKind.ParamCollection } } collection
            => IsAllocatingCollection(collection),
        _ => false
    };

    // Returns the name of the first local, parameter or 'this' that the function takes from outside itself.
    private static string? FindCapture(IAnonymousFunctionOperation function)
    {
        foreach (IOperation operation in function.Body.Descendants())
        {
            string? name = operation switch
            {
                ILocalReferenceOperation { Local.IsConst: false } local
                    when !IsDeclaredIn(local.Local, function.Symbol) => local.Local.Name,
                IParameterReferenceOperation parameter
                    when !IsDeclaredIn(parameter.Parameter, function.Symbol) => parameter.Parameter.Name,
                IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance } => "this",
                _ => null
            };

            if (name is not null && !IsInsideNameOf(operation))
            {
                return name;
            }
        }

        return null;
    }

    private static bool IsDeclaredIn(ISymbol symbol, IMethodSymbol function)
    {
        for (ISymbol? current = symbol.ContainingSymbol; current is not null; current = current.ContainingSymbol)
        {
            if (SymbolEqualityComparer.Default.Equals(current, function))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsInsideNameOf(IOperation operation)
    {
        for (IOperation? current = operation.Parent; current is not null; current = current.Parent)
        {
            if (current.Kind == OperationKind.NameOf)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsReportedLinq(IInvocationOperation invocation, INamedTypeSymbol? enumerable)
    {
        IMethodSymbol target = invocation.TargetMethod;
        if (enumerable is null || !SymbolEqualityComparer.Default.Equals(target.ContainingType, enumerable))
        {
            return false;
        }

        return target.Name switch
        {
            "AsEnumerable" or "Empty" or "TryGetNonEnumeratedCount" => false,

            // Without a delegate these read the source and allocate nothing of their own.
            "Any" or "Count" or "LongCount" or "First" or "FirstOrDefault" or "Last" or "LastOrDefault" or "ElementAt" or "ElementAtOrDefault"
                => HasDelegateParameter(target.OriginalDefinition.Parameters),
            _ => true
        };
    }

    private static bool HasDelegateParameter(ImmutableArray<IParameterSymbol> parameters)
    {
        foreach (IParameterSymbol parameter in parameters)
        {
            if (parameter.Type.TypeKind == TypeKind.Delegate)
            {
                return true;
            }
        }

        return false;
    }

    // True when a reported LINQ call consumes the result, directly or through other LINQ calls.
    private static bool IsInsideLinqChain(IInvocationOperation invocation, INamedTypeSymbol? enumerable)
    {
        IOperation current = invocation;
        while (current.Parent is { } parent)
        {
            switch (parent)
            {
                case IConversionOperation:
                case IArgumentOperation:
                    break;

                case IInvocationOperation outer when SymbolEqualityComparer.Default.Equals(outer.TargetMethod.ContainingType, enumerable):
                    if (IsReportedLinq(outer, enumerable))
                    {
                        return true;
                    }

                    break;

                // items.Where(...)?.ToList()
                case IConditionalAccessOperation access when access.Operation == current:
                    return ContinuesLinqChain(access.WhenNotNull, enumerable);

                default:
                    return false;
            }

            current = parent;
        }

        return false;
    }

    private static bool ContinuesLinqChain(IOperation operation, INamedTypeSymbol? enumerable)
    {
        while (OperationValues.UnwrapConversions(operation) is IInvocationOperation invocation
            && SymbolEqualityComparer.Default.Equals(invocation.TargetMethod.ContainingType, enumerable)
            && !invocation.Arguments.IsEmpty)
        {
            if (IsReportedLinq(invocation, enumerable))
            {
                return true;
            }

            operation = invocation.Arguments[0].Value;
        }

        return false;
    }

    private static bool IsAllowedInHotPath(ITypeSymbol type)
    {
        if (type.IsValueType)
        {
            return true;
        }

        if (type.SpecialType == SpecialType.System_String)
        {
            return true;
        }

        string name = type.Name;
        return name.EndsWith("Exception", StringComparison.Ordinal) ||
               string.Equals(name, "StringBuilder", StringComparison.Ordinal) ||
               string.Equals(name, "CancellationTokenSource", StringComparison.Ordinal);
    }

    // Runs for every method in the compilation, so it must not allocate.
    private static bool IsNalixHotPath(IMethodSymbol method, SymbolSet symbols)
    {
        if (SymbolMatching.HasAttributeExact(method, symbols.PacketOpcodeAttribute))
        {
            return true;
        }

        if (method.Name != "InvokeAsync" || symbols.PacketMiddlewareType is null)
        {
            return false;
        }

        foreach (INamedTypeSymbol contract in method.ContainingType.AllInterfaces)
        {
            if (SymbolEqualityComparer.Default.Equals(contract.OriginalDefinition, symbols.PacketMiddlewareType))
            {
                return true;
            }
        }

        return false;
    }
}
