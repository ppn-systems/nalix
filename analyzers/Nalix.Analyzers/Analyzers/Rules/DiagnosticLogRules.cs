// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Nalix.Analyzers.Analyzers.Internal;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers.Rules;

/// <summary>NALIX074: eager string formatting in a <c>DiagnosticLog</c>.</summary>
internal static class DiagnosticLogRules
{
    internal static void AnalyzeDiagnosticLogCreation(OperationAnalysisContext context)
    {
        if (context.Operation is not IObjectCreationOperation creation)
        {
            return;
        }

        string? assemblyName = context.Operation.SemanticModel?.Compilation?.Assembly.Name;
        if (!CoreAssemblies.IsNalixCoreAssembly(assemblyName))
        {
            return;
        }

        if (creation.Type is null
            || creation.Type.MetadataName != "DiagnosticLog"
            || creation.Type.ContainingNamespace?.ToDisplayString() != "Nalix.Abstractions.Diagnostics")
        {
            return;
        }

        // Check the Message argument (index 1) for eager string formatting.
        // DiagnosticLog(string Tag, string Message, Exception? Exception = null)
        if (creation.Arguments.Length < 2)
        {
            return;
        }

        IArgumentOperation messageArg = creation.Arguments[1];

        if (ContainsEagerStringFormatting(messageArg.Value)
            && !DiagnosticGuards.IsInsideIsEnabledGuard(creation))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.EagerStringFormattingInDiagnosticLog,
                creation.Syntax.GetLocation()));
        }
    }

    private static bool ContainsEagerStringFormatting(IOperation operation)
    {
        return operation switch
        {
            IInterpolatedStringOperation => true,
            IBinaryOperation binary => binary.OperatorKind == BinaryOperatorKind.Add && IsStringType(binary.Type),
            IInvocationOperation invocation => IsStringFormattingMethod(invocation.TargetMethod),
            IConversionOperation conversion => ContainsEagerStringFormatting(conversion.Operand),
            _ => false
        };
    }

    private static bool IsStringFormattingMethod(IMethodSymbol method)
    {
        if (method.ContainingType?.SpecialType != SpecialType.System_String)
        {
            return false;
        }

        return method.Name is "Format" or "Concat" or "Join";
    }

    private static bool IsStringType(ITypeSymbol? type)
        => type?.SpecialType == SpecialType.System_String;
}
