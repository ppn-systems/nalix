// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed partial class NalixUsageAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        [
            DiagnosticDescriptors.DuplicateControllerOpcode,
            DiagnosticDescriptors.ControllerMethodRequiresOpcode,
            DiagnosticDescriptors.InvalidControllerHandlerSignature,
            DiagnosticDescriptors.PacketContextTypeMismatch,
            DiagnosticDescriptors.HandlerPacketTypeMismatch,
            DiagnosticDescriptors.MiddlewareTypeMismatch,
            DiagnosticDescriptors.ControllerMissingPacketHandlerAttribute,
            DiagnosticDescriptors.PacketRegistryPacketMissingDeserializer,
            DiagnosticDescriptors.PacketBaseSelfTypeMismatch,
            DiagnosticDescriptors.PacketDeserializerSelfTypeMismatch,
            DiagnosticDescriptors.PacketBaseMissingDeserializeMethod,
            DiagnosticDescriptors.ExplicitSerializationMemberMissingOrder,
            DiagnosticDescriptors.DuplicateSerializeOrder,
            DiagnosticDescriptors.SerializeIgnoreConflictsWithOrder,
            DiagnosticDescriptors.SerializeDynamicSizeOnFixedMember,
            DiagnosticDescriptors.PacketDeserializeSignatureInvalid,
            DiagnosticDescriptors.PacketRegistryPacketMustBeConcrete,
            DiagnosticDescriptors.ResetForPoolShouldCallBase,
            DiagnosticDescriptors.NegativeSerializeOrder,
            DiagnosticDescriptors.ReservedPacketHeaderSlot,
            DiagnosticDescriptors.UnsupportedConfigurationPropertyType,
            DiagnosticDescriptors.ConfigurationPropertyNotBindable,
            DiagnosticDescriptors.RequestOptionsRetryCountNegative,
            DiagnosticDescriptors.RequestOptionsTimeoutNegative,
            DiagnosticDescriptors.PacketMiddlewareMissingOrder,
            DiagnosticDescriptors.InboundMiddlewareAlwaysExecuteIgnored,
            DiagnosticDescriptors.MiddlewareRegistrationDuplicateOrder,
            DiagnosticDescriptors.SerializeHeaderConflictsWithOrder,
            DiagnosticDescriptors.ReservedOpCodeRange,
            DiagnosticDescriptors.GlobalDuplicateOpcode,
            DiagnosticDescriptors.AllocationInHotPath,
            DiagnosticDescriptors.OpCodeDocMismatch,
            DiagnosticDescriptors.PotentialBufferLeaseLeak,
            DiagnosticDescriptors.NetworkHostingMissingBufferPoolManager,
            DiagnosticDescriptors.NetworkHostingMissingConnectionHub,
            DiagnosticDescriptors.NetworkHostingHandlerTypeInvalid,
            DiagnosticDescriptors.NetworkHostingMissingTcpBinding,
            DiagnosticDescriptors.NetworkHostingUdpWithoutTcpBinding,
            DiagnosticDescriptors.UnusuallyLargeSerializeOrderGap,
            DiagnosticDescriptors.DispatchLoopCountOutOfRange,
            DiagnosticDescriptors.UnsupportedControllerHandlerReturnType,
            DiagnosticDescriptors.PacketOpcodeOnNonControllerType,
            DiagnosticDescriptors.FixedSizeSerializableHasDynamicMember,
            DiagnosticDescriptors.PacketDeserializeSpanOverloadMissing,
            DiagnosticDescriptors.DuplicatePacketHandlerName,
            DiagnosticDescriptors.RedundantPacketContextPacketCast,
            DiagnosticDescriptors.MiddlewareRegistrationNullLiteral,
            DiagnosticDescriptors.RequestOptionsInfiniteTimeoutWithRetry,
            DiagnosticDescriptors.GenericPacketHandlerMethod,
            DiagnosticDescriptors.UnguardedCatchException,
            DiagnosticDescriptors.DisallowedCryptographyUsage,
            DiagnosticDescriptors.AllocatingEndpointFormatting,
            DiagnosticDescriptors.UnboundedReflectionInAotCode,
            DiagnosticDescriptors.EagerStringFormattingInDiagnosticLog,
            DiagnosticDescriptors.PacketScopeNotDisposed,
            DiagnosticDescriptors.PacketContextEscapesHandlerScope,
            DiagnosticDescriptors.RpcServiceInvalidReturnType,
            DiagnosticDescriptors.RpcServiceInvalidParameters,
            DiagnosticDescriptors.RpcServiceContainsInvalidMembers,
            DiagnosticDescriptors.RpcServiceMissingAttribute,
            DiagnosticDescriptors.InjectFieldCannotBeReadOnly,
            DiagnosticDescriptors.RequiredSymbolUnresolved,
            DiagnosticDescriptors.DuplicatePacketStaticOpCode,
            DiagnosticDescriptors.PacketResetForPoolMissingMemberReset,
            DiagnosticDescriptors.BufferLeaseReleasedTwice,
            DiagnosticDescriptors.BufferLeaseUsedAfterRelease,
            DiagnosticDescriptors.BorrowedBufferLeaseReleased,
            DiagnosticDescriptors.BorrowedContractMismatch,
            DiagnosticDescriptors.PoolableResetForPoolMissingMemberReset,
            DiagnosticDescriptors.PooledObjectUsedAfterReturn,
            DiagnosticDescriptors.HandlerMissingPermission,
            DiagnosticDescriptors.PacketRateLimitInvalidValue,
            DiagnosticDescriptors.PacketTimeoutNonPositive,
            DiagnosticDescriptors.PolicyAttributeWithoutMiddleware,
            DiagnosticDescriptors.RetryOnNonIdempotentPacket,
            DiagnosticDescriptors.DiscardedSubscription,
            DiagnosticDescriptors.NonConstantTimeSecretComparison,
            DiagnosticDescriptors.ConfigurationValidationAttributeInvalid
        ];

    public override void Initialize(AnalysisContext context)
    {
        if (context is null)
        {
            return;
        }

        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(static startContext =>
        {
            SymbolSet? symbols = SymbolSet.Create(startContext.Compilation, out string? missingSymbol);
            if (symbols is null)
            {
                startContext.RegisterCompilationEndAction(endContext =>
                    endContext.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.RequiredSymbolUnresolved,
                        Location.None,
                        missingSymbol)));
                return;
            }

            ConcurrentDictionary<string, (IMethodSymbol Method, INamedTypeSymbol Controller)> globalOpcodes = new();
            ConcurrentDictionary<string, INamedTypeSymbol> controllerNames = new(StringComparer.OrdinalIgnoreCase);
            ConcurrentDictionary<ushort, INamedTypeSymbol> globalPacketOpcodes = new();

            startContext.RegisterSymbolAction(
                symbolContext => AnalyzeNamedType(symbolContext, symbols, globalOpcodes, controllerNames, globalPacketOpcodes),
                SymbolKind.NamedType);

            startContext.RegisterSymbolAction(
                symbolContext => AnalyzeMethod(symbolContext, symbols),
                SymbolKind.Method);

            startContext.RegisterOperationAction(
                operationContext => AnalyzeObjectCreation(operationContext, symbols),
                OperationKind.ObjectCreation);

            startContext.RegisterOperationAction(
                operationContext => AnalyzeInvocation(operationContext, symbols),
                OperationKind.Invocation);

            startContext.RegisterSyntaxNodeAction(
                syntaxContext => AnalyzeMethodDeclaration(syntaxContext, symbols),
                Microsoft.CodeAnalysis.CSharp.SyntaxKind.MethodDeclaration);

            startContext.RegisterOperationAction(
                operationContext => AnalyzeCatchClause(operationContext, symbols),
                OperationKind.CatchClause);

            startContext.RegisterOperationAction(
                operationContext => AnalyzeCryptographyUsage(operationContext),
                OperationKind.Invocation,
                OperationKind.ObjectCreation);

            startContext.RegisterOperationAction(
                operationContext => AnalyzeEndpointFormatting(operationContext),
                OperationKind.Invocation,
                OperationKind.PropertyReference);

            startContext.RegisterOperationAction(
                operationContext => AnalyzeReflectionUsage(operationContext),
                OperationKind.Invocation);

            startContext.RegisterOperationAction(
                operationContext => AnalyzeDiagnosticLogCreation(operationContext),
                OperationKind.ObjectCreation);

            startContext.RegisterSyntaxNodeAction(
                syntaxContext => AnalyzeLocalDeclaration(syntaxContext, symbols),
                Microsoft.CodeAnalysis.CSharp.SyntaxKind.LocalDeclarationStatement);

            startContext.RegisterSyntaxNodeAction(
                AnalyzeFieldDeclaration,
                Microsoft.CodeAnalysis.CSharp.SyntaxKind.FieldDeclaration);

            startContext.RegisterOperationBlockAction(
                blockContext => AnalyzeLeaseOwnership(blockContext, symbols));

            startContext.RegisterOperationAction(
                operationContext => AnalyzeContextEscape(operationContext, symbols),
                OperationKind.SimpleAssignment,
                OperationKind.Invocation,
                OperationKind.EventAssignment);

            RegisterPolicyAnalysis(startContext, symbols);
        });
    }

    private static void AnalyzeFieldDeclaration(SyntaxNodeAnalysisContext context)
    {
        FieldDeclarationSyntax fieldDeclaration = (FieldDeclarationSyntax)context.Node;

        bool hasInjectAttribute = false;
        foreach (AttributeListSyntax attributeList in fieldDeclaration.AttributeLists)
        {
            foreach (AttributeSyntax attribute in attributeList.Attributes)
            {
                String name = attribute.Name.ToString();
                if (name == "Inject"
                    || name == "InjectAttribute"
                    || name.EndsWith(".Inject", StringComparison.Ordinal)
                    || name.EndsWith(".InjectAttribute", StringComparison.Ordinal))
                {
                    hasInjectAttribute = true;
                    break;
                }
            }

            if (hasInjectAttribute)
            {
                break;
            }
        }

        if (!hasInjectAttribute)
        {
            return;
        }

        bool isReadOnly = false;
        foreach (SyntaxToken modifier in fieldDeclaration.Modifiers)
        {
            if (modifier.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.ReadOnlyKeyword))
            {
                isReadOnly = true;
                break;
            }
        }

        if (isReadOnly)
        {
            foreach (VariableDeclaratorSyntax variable in fieldDeclaration.Declaration.Variables)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    DiagnosticDescriptors.InjectFieldCannotBeReadOnly,
                    variable.GetLocation(),
                    variable.Identifier.Text));
            }
        }
    }

    private static void AnalyzeNamedType(
        SymbolAnalysisContext context,
        SymbolSet symbols,
        ConcurrentDictionary<string, (IMethodSymbol Method, INamedTypeSymbol Controller)> globalOpcodes,
        ConcurrentDictionary<string, INamedTypeSymbol> controllerNames,
        ConcurrentDictionary<ushort, INamedTypeSymbol> globalPacketOpcodes)
    {
        INamedTypeSymbol typeSymbol = (INamedTypeSymbol)context.Symbol;

        if (typeSymbol.IsImplicitlyDeclared)
        {
            return;
        }

        if (typeSymbol.TypeKind == TypeKind.Interface)
        {
            AnalyzeRpcServiceType(context, typeSymbol, symbols);
            return;
        }

        if (typeSymbol.TypeKind is not (TypeKind.Class or TypeKind.Struct) || typeSymbol.IsAbstract)
        {
            return;
        }

        AnalyzePacketType(context, typeSymbol, symbols, globalPacketOpcodes);
        AnalyzeSerializationType(context, typeSymbol, symbols);
        AnalyzeConfigurationType(context, typeSymbol, symbols);
        AnalyzeMiddlewareType(context, typeSymbol, symbols);

        if (HasAttribute(typeSymbol, symbols.ControllerAttribute))
        {
            AnalyzeControllerType(context, typeSymbol, symbols, globalOpcodes, controllerNames);
        }
    }
}
