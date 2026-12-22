// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Nalix.Analyzers.Analyzers.Internal;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers.Rules;

/// <summary>Rules for the handlers and the loop count configured on <c>PacketDispatchOptions&lt;T&gt;</c>.</summary>
internal static class DispatchOptionsRules
{
    internal static void AnalyzeWithHandlerInvocation(OperationAnalysisContext context, IInvocationOperation invocation, SymbolSet symbols)
    {
        if (invocation.Instance?.Type is not INamedTypeSymbol dispatchOptionsType || dispatchOptionsType.TypeArguments.Length != 1)
        {
            return;
        }

        ITypeSymbol dispatcherPacketType = dispatchOptionsType.TypeArguments[0];
        if (invocation.TargetMethod.TypeArguments.Length != 1)
        {
            return;
        }

        if (invocation.TargetMethod.TypeArguments[0] is not INamedTypeSymbol controllerType)
        {
            return;
        }

        if (!SymbolMatching.HasAttribute(controllerType, symbols.ControllerAttribute))
        {
            DiagnosticReporter.Report(context, DiagnosticDescriptors.ControllerMissingPacketHandlerAttribute, invocation.Syntax.GetLocation(), controllerType.Name);
            return;
        }

        foreach (IMethodSymbol handlerMethod in controllerType.GetMembers().OfType<IMethodSymbol>())
        {
            if (handlerMethod.MethodKind != MethodKind.Ordinary
                || handlerMethod.DeclaredAccessibility != Accessibility.Public
                || !SymbolMatching.HasAttribute(handlerMethod, symbols.PacketOpcodeAttribute))
            {
                continue;
            }

            ITypeSymbol? packetType = HandlerShape.GetLegacyPacketType(handlerMethod, symbols);
            if (packetType is null)
            {
                if (HandlerShape.TryGetPacketContextType(handlerMethod, symbols.PacketContextType, out ITypeSymbol? contextPacketType)
                    && contextPacketType is not null
                    && !SymbolMatching.IsSymbol(contextPacketType, dispatcherPacketType))
                {
                    DiagnosticReporter.Report(
                        context,
                        DiagnosticDescriptors.PacketContextTypeMismatch,
                        invocation.Syntax.GetLocation(),
                        handlerMethod.Name,
                        contextPacketType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                        dispatcherPacketType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
                }

                continue;
            }

            if (!SymbolMatching.IsAssignable(packetType, dispatcherPacketType))
            {
                DiagnosticReporter.Report(
                    context,
                    DiagnosticDescriptors.HandlerPacketTypeMismatch,
                    invocation.Syntax.GetLocation(),
                    controllerType.Name,
                    handlerMethod.Name,
                    packetType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                    dispatcherPacketType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
            }
        }
    }

    internal static void AnalyzeDispatchLoopCountInvocation(OperationAnalysisContext context, IInvocationOperation invocation)
    {
        if (invocation.Arguments.Length != 1)
        {
            return;
        }

        // The shipped overload takes int?, so a literal argument arrives wrapped in a nullable conversion that
        // carries no constant value of its own.
        IOperation argument = invocation.Arguments[0].Value;
        if (argument is IConversionOperation { Type.OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullableConversion)
        {
            argument = nullableConversion.Operand;
        }

        if (!OperationValues.TryGetConstantInt(argument, out int loopCount))
        {
            return;
        }

        if (loopCount < 1 || loopCount > 64)
        {
            DiagnosticReporter.Report(context, DiagnosticDescriptors.DispatchLoopCountOutOfRange, invocation.Syntax.GetLocation(), loopCount);
        }
    }
}
