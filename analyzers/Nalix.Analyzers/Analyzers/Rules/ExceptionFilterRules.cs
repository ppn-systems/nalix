// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Nalix.Analyzers.Analyzers.Internal;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers.Rules;

/// <summary>NALIX073: unguarded <c>catch (Exception)</c> in Nalix core code.</summary>
internal static class ExceptionFilterRules
{
    internal static void AnalyzeCatchClause(OperationAnalysisContext context, SymbolSet symbols)
    {
        ICatchClauseOperation catchClause = (ICatchClauseOperation)context.Operation;

        if (catchClause.ExceptionType is null
            || !SymbolMatching.IsSymbol(catchClause.ExceptionType, symbols.CaughtExceptionType))
        {
            return;
        }

        if (!CoreAssemblies.IsNalixCoreAssembly(context.Operation.SemanticModel?.Compilation?.Assembly.Name))
        {
            return;
        }

        if (catchClause.Filter is not null
            && (ContainsExceptionClassifierInvocation(catchClause.Filter, symbols)
                || (catchClause.ExceptionDeclarationOrExpression is IVariableDeclaratorOperation declarator
                    && AdmitsOnlyNonFatalTypes(catchClause.Filter, declarator.Symbol))))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.UnguardedCatchException,
            catchClause.Syntax.GetLocation()));
    }

    // ex is A, ex is A or B, such tests joined by ||, and any of these followed by && anything.
    private static bool AdmitsOnlyNonFatalTypes(IOperation filter, ILocalSymbol exception)
        => filter switch
        {
            IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalOr } binary
                => AdmitsOnlyNonFatalTypes(binary.LeftOperand, exception) && AdmitsOnlyNonFatalTypes(binary.RightOperand, exception),
            IBinaryOperation { OperatorKind: BinaryOperatorKind.ConditionalAnd } binary
                => AdmitsOnlyNonFatalTypes(binary.LeftOperand, exception),
            IIsTypeOperation { IsNegated: false } isType
                => IsCaughtException(isType.ValueOperand, exception) && IsNonFatalClass(isType.TypeOperand),
            IIsPatternOperation isPattern
                => IsCaughtException(isPattern.Value, exception) && IsNonFatalPattern(isPattern.Pattern),
            _ => false
        };

    private static bool IsCaughtException(IOperation operation, ILocalSymbol exception)
        => OperationValues.UnwrapConversions(operation) is ILocalReferenceOperation reference
           && SymbolEqualityComparer.Default.Equals(reference.Local, exception);

    private static bool IsNonFatalPattern(IPatternOperation pattern)
        => pattern switch
        {
            ITypePatternOperation type => IsNonFatalClass(type.MatchedType),
            // 'var x' matches anything, including null.
            IDeclarationPatternOperation { MatchesNull: false } declaration => IsNonFatalClass(declaration.MatchedType),
            IBinaryPatternOperation { OperatorKind: BinaryOperatorKind.Or } binary
                => IsNonFatalPattern(binary.LeftPattern) && IsNonFatalPattern(binary.RightPattern),
            _ => false
        };

    // False for an interface or type parameter (either can match a fatal exception), for a base type of the types
    // ExceptionClassifier.IsNonFatal rejects, and for those types and their subclasses.
    private static bool IsNonFatalClass(ITypeSymbol? type)
    {
        if (type is not INamedTypeSymbol { TypeKind: TypeKind.Class, SpecialType: not SpecialType.System_Object }
            || IsSystemType(type, "Exception")
            || IsSystemType(type, "SystemException"))
        {
            return false;
        }

        for (ITypeSymbol? current = type; current is not null; current = current.BaseType)
        {
            if (current.Name is "OutOfMemoryException" or "StackOverflowException" or "AccessViolationException"
                    or "AppDomainUnloadedException" or "BadImageFormatException" or "CannotUnloadAppDomainException"
                    or "InvalidProgramException"
                && IsSystemType(current, current.Name))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsSystemType(ITypeSymbol type, string name)
        => type.Name == name
           && type.ContainingNamespace is { Name: "System", ContainingNamespace.IsGlobalNamespace: true };

    private static bool ContainsExceptionClassifierInvocation(IOperation filter, SymbolSet symbols)
    {
        // The filter itself may be the invocation (e.g. when (ExceptionClassifier.IsNonFatal(ex)))
        if (filter is IInvocationOperation directInvocation
            && SymbolMatching.IsSymbol(directInvocation.TargetMethod.ContainingType, symbols.ExceptionClassifierType)
            && directInvocation.TargetMethod.Name == "IsNonFatal")
        {
            return true;
        }

        foreach (IOperation child in filter.ChildOperations)
        {
            if (ContainsExceptionClassifierInvocationRecursive(child, symbols))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ContainsExceptionClassifierInvocationRecursive(IOperation operation, SymbolSet symbols)
    {
        if (operation is IInvocationOperation invocation
            && SymbolMatching.IsSymbol(invocation.TargetMethod.ContainingType, symbols.ExceptionClassifierType)
            && invocation.TargetMethod.Name == "IsNonFatal")
        {
            return true;
        }

        foreach (IOperation child in operation.ChildOperations)
        {
            if (ContainsExceptionClassifierInvocationRecursive(child, symbols))
            {
                return true;
            }
        }

        return false;
    }
}
