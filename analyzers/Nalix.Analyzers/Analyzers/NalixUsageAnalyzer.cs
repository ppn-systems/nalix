// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using Nalix.Analyzers.Analyzers.Internal;
using Nalix.Analyzers.Analyzers.Leases;
using Nalix.Analyzers.Analyzers.Rules;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers;

/// <summary>
/// Reports the incorrect Nalix usage described by the NALIX diagnostics.
/// </summary>
/// <remarks>
/// The one registered analyzer: it resolves the symbols once per compilation, registers the callbacks and routes each of them
/// to the rule groups. The rules themselves live in the <c>Rules</c> and <c>Leases</c> namespaces.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class NalixUsageAnalyzer : DiagnosticAnalyzer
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
            DiagnosticDescriptors.BlockingRequestInSubscription,
            DiagnosticDescriptors.MiddlewareCallsNextAgain,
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

            // These two find duplicates across the compilation, so they carry state and live as long as it does.
            PacketHandlerRules handlerRules = new();
            PacketTypeRules packetRules = new();

            startContext.RegisterSymbolAction(
                symbolContext => AnalyzeNamedType(symbolContext, symbols, handlerRules, packetRules),
                SymbolKind.NamedType);

            startContext.RegisterSymbolAction(
                symbolContext => PacketHandlerRules.AnalyzeMethod(symbolContext, symbols),
                SymbolKind.Method);

            startContext.RegisterOperationAction(
                operationContext => AnalyzeInvocation(operationContext, symbols),
                OperationKind.Invocation);

            startContext.RegisterSyntaxNodeAction(
                syntaxContext => AnalyzeMethodDeclaration(syntaxContext, symbols),
                Microsoft.CodeAnalysis.CSharp.SyntaxKind.MethodDeclaration);

            startContext.RegisterOperationAction(
                operationContext => ExceptionFilterRules.AnalyzeCatchClause(operationContext, symbols),
                OperationKind.CatchClause);

            startContext.RegisterOperationAction(
                operationContext => CryptographyRules.AnalyzeCryptographyUsage(operationContext),
                OperationKind.Invocation,
                OperationKind.ObjectCreation);

            startContext.RegisterOperationAction(
                operationContext => EndpointFormattingRules.AnalyzeEndpointFormatting(operationContext),
                OperationKind.Invocation,
                OperationKind.PropertyReference);

            startContext.RegisterOperationAction(
                operationContext => ReflectionRules.AnalyzeReflectionUsage(operationContext),
                OperationKind.Invocation);

            startContext.RegisterOperationAction(
                operationContext => DiagnosticLogRules.AnalyzeDiagnosticLogCreation(operationContext),
                OperationKind.ObjectCreation);

            startContext.RegisterSyntaxNodeAction(
                syntaxContext => PacketScopeRules.AnalyzeLocalDeclaration(syntaxContext, symbols),
                Microsoft.CodeAnalysis.CSharp.SyntaxKind.LocalDeclarationStatement);

            startContext.RegisterSyntaxNodeAction(
                syntaxContext => InjectionRules.AnalyzeFieldDeclaration(syntaxContext, symbols),
                Microsoft.CodeAnalysis.CSharp.SyntaxKind.FieldDeclaration);

            startContext.RegisterOperationBlockAction(
                blockContext => AnalyzeOperationBlock(blockContext, symbols));

            startContext.RegisterOperationAction(
                operationContext => PacketContextEscapeRules.AnalyzeContextEscape(operationContext, symbols),
                OperationKind.SimpleAssignment,
                OperationKind.CoalesceAssignment,
                OperationKind.Invocation,
                OperationKind.EventAssignment);

            RegisterPolicyAnalysis(startContext, symbols);
        });
    }

    private static void RegisterPolicyAnalysis(CompilationStartAnalysisContext startContext, SymbolSet symbols)
    {
        PolicySymbols policy = PolicySymbols.Create(startContext.Compilation);

        HandlerPolicyRules.RegisterHandlerPolicyAnalysis(startContext, symbols, policy);
        HotPathRules.Register(startContext, symbols, policy.Enumerable);

        // One handler can be passed to several subscriptions, so NALIX122 remembers what it has reported.
        ConcurrentDictionary<(SyntaxTree, TextSpan), bool> blockingWaits = new();

        startContext.RegisterOperationAction(
            operationContext => AnalyzePolicyInvocation(operationContext, symbols, policy, blockingWaits),
            OperationKind.Invocation);
    }

    private static void AnalyzeNamedType(
        SymbolAnalysisContext context,
        SymbolSet symbols,
        PacketHandlerRules handlerRules,
        PacketTypeRules packetRules)
    {
        INamedTypeSymbol typeSymbol = (INamedTypeSymbol)context.Symbol;

        if (typeSymbol.IsImplicitlyDeclared)
        {
            return;
        }

        if (typeSymbol.TypeKind == TypeKind.Interface)
        {
            RpcServiceRules.AnalyzeRpcServiceType(context, typeSymbol, symbols);
            return;
        }

        if (typeSymbol.TypeKind is not (TypeKind.Class or TypeKind.Struct) || typeSymbol.IsAbstract)
        {
            return;
        }

        packetRules.AnalyzePacketType(context, typeSymbol, symbols);
        SerializationRules.AnalyzeFixedSizeSerializableDynamics(context, typeSymbol, symbols);
        PacketTypeRules.AnalyzeDeserializeOverloads(context, typeSymbol, symbols);
        SerializationRules.AnalyzeSerializationType(context, typeSymbol, symbols);
        ConfigurationRules.AnalyzeConfigurationType(context, typeSymbol, symbols);
        MiddlewareRules.AnalyzeMiddlewareType(context, typeSymbol, symbols);

        if (SymbolMatching.HasAttribute(typeSymbol, symbols.ControllerAttribute))
        {
            handlerRules.AnalyzeControllerType(context, typeSymbol, symbols);
        }
    }

    private static void AnalyzeMethodDeclaration(SyntaxNodeAnalysisContext context, SymbolSet symbols)
    {
        MethodDeclarationSyntax methodDeclaration = (MethodDeclarationSyntax)context.Node;
        if (context.SemanticModel.GetDeclaredSymbol(methodDeclaration, context.CancellationToken) is not IMethodSymbol methodSymbol)
        {
            return;
        }

        PacketHandlerRules.AnalyzeRedundantPacketContextPacketCast(context, methodDeclaration, methodSymbol, symbols);
        PooledResetRules.AnalyzeResetForPool(context, methodDeclaration, methodSymbol, symbols);
    }

    private static void AnalyzeOperationBlock(OperationBlockAnalysisContext context, SymbolSet symbols)
    {
        MiddlewareNextRules.AnalyzeNextCalls(context, symbols);

        if (symbols.BufferLeaseType is not { } leaseType)
        {
            return;
        }

        BorrowedLeaseRules.AnalyzeLeaseOwnership(context, leaseType);
        LeaseFlow.AnalyzeLeaseFlow(context, leaseType, symbols.PoolableInterface);
    }

    private static void AnalyzeInvocation(OperationAnalysisContext context, SymbolSet symbols)
    {
        IInvocationOperation invocation = (IInvocationOperation)context.Operation;
        IMethodSymbol targetMethod = invocation.TargetMethod;

        RequestOptionsRules.AnalyzeRequestOptionsInvocation(context, invocation, symbols);

        if (SymbolMatching.IsSymbol(targetMethod.ContainingType, symbols.PacketRegistryFactoryType))
        {
            if (targetMethod.Name == "RegisterPacket")
            {
                PacketRegistrationRules.AnalyzeRegisterPacketInvocation(context, invocation, symbols);
            }

            return;
        }

        if (SymbolMatching.IsNetworkApplicationBuilder(targetMethod.ContainingType, symbols.NetworkApplicationBuilderType))
        {
            if (targetMethod.Name == "Build")
            {
                NetworkApplicationRules.AnalyzeNetworkApplicationBuildInvocation(context, invocation, symbols);
            }
            else if (targetMethod.Name == "MapHandlers" && targetMethod.TypeArguments.Length == 1)
            {
                NetworkApplicationRules.AnalyzeNetworkApplicationTypeRegistration(context, invocation, targetMethod.TypeArguments[0], DiagnosticDescriptors.NetworkHostingHandlerTypeInvalid);
            }

            return;
        }

        if (!SymbolMatching.IsSymbol(targetMethod.ContainingType.OriginalDefinition, symbols.PacketDispatchOptionsType))
        {
            return;
        }

        string methodName = targetMethod.Name;
        if (methodName == "WithHandler")
        {
            DispatchOptionsRules.AnalyzeWithHandlerInvocation(context, invocation, symbols);
        }
        else if (methodName == "WithMiddleware")
        {
            MiddlewareRules.AnalyzeWithMiddlewareInvocation(context, invocation, symbols);
            MiddlewareRules.AnalyzeMiddlewareRegistrationDuplicateOrder(context, invocation, symbols);
        }
        else if (methodName == "RegisterPacket")
        {
            PacketRegistrationRules.AnalyzeRegisterPacketInvocation(context, invocation, symbols);
        }
        else if (methodName == "WithDispatchLoopCount")
        {
            DispatchOptionsRules.AnalyzeDispatchLoopCountInvocation(context, invocation);
        }
    }

    private static void AnalyzePolicyInvocation(
        OperationAnalysisContext context,
        SymbolSet symbols,
        PolicySymbols policy,
        ConcurrentDictionary<(SyntaxTree, TextSpan), bool> blockingWaits)
    {
        IInvocationOperation invocation = (IInvocationOperation)context.Operation;

        // Cheapest filter first: this runs for every invocation in the compilation.
        switch (invocation.TargetMethod.Name)
        {
            case "On":
            case "OnExact":
            case "SubscribeTemp":
                SubscriptionRules.AnalyzeDiscardedSubscription(context, invocation, policy);
                SubscriptionRules.AnalyzeBlockingCallback(context, invocation, symbols, policy, blockingWaits);
                break;
            case "OnOnce":
                SubscriptionRules.AnalyzeBlockingCallback(context, invocation, symbols, policy, blockingWaits);
                break;
            case "RequestAsync":
            case "TryRequestAsync":
                RequestOptionsRules.AnalyzeRetryOnNonIdempotentPacket(context, invocation, symbols, policy);
                break;
            case "SequenceEqual":
                SecretComparisonRules.AnalyzeSecretComparison(context, invocation, policy);
                break;
            default:
                break;
        }
    }
}
