// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Nalix.Analyzers.Analyzers.Internal;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers.Rules;

/// <summary>Rules for the packets registered with <c>RegisterPacket&lt;T&gt;()</c>.</summary>
internal static class PacketRegistrationRules
{
    internal static void AnalyzeRegisterPacketInvocation(OperationAnalysisContext context, IInvocationOperation invocation, SymbolSet symbols)
    {
        if (invocation.TargetMethod.TypeArguments.Length != 1 || invocation.TargetMethod.TypeArguments[0] is not INamedTypeSymbol packetType)
        {
            return;
        }

        AnalyzeRegisterPacketDuplicateStaticOpCode(context, invocation, packetType);

        if (!SymbolMatching.IsSymbol(invocation.TargetMethod.ContainingType, symbols.PacketRegistryFactoryType))
        {
            return;
        }

        if (packetType.IsAbstract || packetType.IsGenericType || packetType.TypeKind is not (TypeKind.Class or TypeKind.Struct))
        {
            DiagnosticReporter.Report(
                context,
                DiagnosticDescriptors.PacketRegistryPacketMustBeConcrete,
                invocation.Syntax.GetLocation(),
                packetType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
            return;
        }

        INamedTypeSymbol? expectedDeserializer = symbols.PacketDeserializerType?.Construct(packetType);
        bool hasDeserializer = packetType.AllInterfaces.Any(i => SymbolMatching.IsSymbol(i, expectedDeserializer));
        if (!hasDeserializer)
        {
            DiagnosticReporter.Report(
                context,
                DiagnosticDescriptors.PacketRegistryPacketMissingDeserializer,
                invocation.Syntax.GetLocation(),
                packetType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
        }
    }

    private static void AnalyzeRegisterPacketDuplicateStaticOpCode(
        OperationAnalysisContext context,
        IInvocationOperation invocation,
        INamedTypeSymbol currentPacketType)
    {
        if (!PacketShape.TryGetPacketStaticOpCode(currentPacketType, context.CancellationToken, out ushort currentOpCode, out _))
        {
            return;
        }

        IOperation? current = invocation.Instance;
        while (current is not null)
        {
            if (current is IInvocationOperation prevInvocation)
            {
                if (prevInvocation.TargetMethod.Name == "RegisterPacket"
                    && prevInvocation.TargetMethod.TypeArguments.Length == 1
                    && prevInvocation.TargetMethod.TypeArguments[0] is INamedTypeSymbol prevPacketType
                    && !SymbolMatching.IsSymbol(prevPacketType, currentPacketType)
                    && PacketShape.TryGetPacketStaticOpCode(prevPacketType, context.CancellationToken, out ushort prevOpCode, out _)
                    && prevOpCode == currentOpCode)
                {
                    DiagnosticReporter.Report(
                        context,
                        DiagnosticDescriptors.DuplicatePacketStaticOpCode,
                        invocation.Syntax.GetLocation(),
                        currentPacketType.Name,
                        currentOpCode,
                        prevPacketType.Name);
                    return;
                }

                current = prevInvocation.Instance;
            }
            else if (current is IConversionOperation conv)
            {
                current = conv.Operand;
            }
            else
            {
                break;
            }
        }
    }
}
