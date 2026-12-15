// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers;

public sealed partial class NalixUsageAnalyzer
{
    private static void AnalyzeObjectCreation(OperationAnalysisContext context, SymbolSet symbols)
    {
        IObjectCreationOperation creation = (IObjectCreationOperation)context.Operation;
        if (creation.IsImplicit)
        {
            return;
        }

        if (context.ContainingSymbol is not IMethodSymbol method)
        {
            return;
        }

        if (IsNalixHotPath(method, symbols))
        {
            ITypeSymbol? type = creation.Type;
            if (type is null)
            {
                return;
            }

            // Warn for reference types that are not explicitly allowed in hot paths
            if (type.IsReferenceType && !IsAllowedInHotPath(type))
            {
                Report(context, DiagnosticDescriptors.AllocationInHotPath, creation.Syntax, method.Name, type.Name);
            }
        }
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

    private static bool IsNalixHotPath(IMethodSymbol method, SymbolSet symbols)
    {
        if (HasAttribute(method, symbols.PacketOpcodeAttribute))
        {
            return true;
        }

        if (method.Name == "InvokeAsync" && ImplementsOpenGeneric(method.ContainingType, symbols.PacketMiddlewareType))
        {
            return true;
        }

        return false;
    }

    private static bool ContainsInvocation(IOperation? operation, string methodName)
    {
        IOperation? current = operation;
        while (current is not null)
        {
            if (current is IInvocationOperation invocation)
            {
                if (invocation.TargetMethod.Name == methodName)
                {
                    return true;
                }

                current = invocation.Instance;
                continue;
            }

            if (current is IConversionOperation conversion)
            {
                current = conversion.Operand;
                continue;
            }

            if (current is ILocalReferenceOperation localRef)
            {
                return CheckSymbolUsage(localRef, localRef.Local, methodName);
            }

            if (current is IParameterReferenceOperation paramRef)
            {
                return CheckSymbolUsage(paramRef, paramRef.Parameter, methodName);
            }

            break;
        }

        return false;
    }

    private static bool CheckSymbolUsage(IOperation reference, ISymbol symbol, string methodName)
    {
        IOperation? root = reference.Parent;
        while (root is not null && root.Kind != OperationKind.MethodBody && root.Kind != OperationKind.AnonymousFunction)
        {
            root = root.Parent;
        }

        if (root is null)
        {
            return false;
        }

        foreach (IOperation desc in root.Descendants())
        {
            if (desc is IInvocationOperation invocation && invocation.TargetMethod.Name == methodName)
            {
                if (IsMatchingSymbol(invocation.Instance, symbol))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsMatchingSymbol(IOperation? operation, ISymbol symbol)
    {
        while (operation is IInvocationOperation invocation)
        {
            operation = invocation.Instance;
        }

        while (operation is IConversionOperation conversion)
        {
            operation = conversion.Operand;
        }

        if (operation is ILocalReferenceOperation localRef)
        {
            return SymbolEqualityComparer.Default.Equals(localRef.Local, symbol);
        }

        if (operation is IParameterReferenceOperation paramRef)
        {
            return SymbolEqualityComparer.Default.Equals(paramRef.Parameter, symbol);
        }

        return false;
    }

    // ─── NALIX073: Unguarded catch(Exception) in Nalix Core ──────────────────

    private static void AnalyzeCatchClause(OperationAnalysisContext context, SymbolSet symbols)
    {
        ICatchClauseOperation catchClause = (ICatchClauseOperation)context.Operation;

        if (catchClause.ExceptionType is null
            || !IsSymbol(catchClause.ExceptionType, symbols.CaughtExceptionType))
        {
            return;
        }

        if (!IsNalixCoreAssembly(context.Operation.SemanticModel?.Compilation?.Assembly.Name))
        {
            return;
        }

        if (catchClause.Filter is not null && ContainsExceptionClassifierInvocation(catchClause.Filter, symbols))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.UnguardedCatchException,
            catchClause.Syntax.GetLocation()));
    }

    private static bool ContainsExceptionClassifierInvocation(IOperation filter, SymbolSet symbols)
    {
        // The filter itself may be the invocation (e.g. when (ExceptionClassifier.IsNonFatal(ex)))
        if (filter is IInvocationOperation directInvocation
            && IsSymbol(directInvocation.TargetMethod.ContainingType, symbols.ExceptionClassifierType)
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
            && IsSymbol(invocation.TargetMethod.ContainingType, symbols.ExceptionClassifierType)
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

    private static bool IsNalixCoreAssembly(string? assemblyName)
    {
        if (string.IsNullOrEmpty(assemblyName))
        {
            return false;
        }

        // Exact match against known Nalix Core assembly names.
        // Excludes test, benchmark, sample, and consumer assemblies.
        return assemblyName is
            "Nalix.Abstractions" or
            "Nalix.Codec" or
            "Nalix.Environment" or
            "Nalix.Framework" or
            "Nalix.Network" or
            "Nalix.Runtime" or
            "Nalix.SDK" or
            "Nalix.Observability" or
            "Nalix.Observability.Extensions" or
            "Nalix.Hosting";
    }

    // ─── NALIX071: Disallowed System.Security.Cryptography usage in Core ────

    private static void AnalyzeCryptographyUsage(OperationAnalysisContext context)
    {
        string? assemblyName = context.Operation.SemanticModel?.Compilation?.Assembly.Name;
        if (!IsNalixCoreAssembly(assemblyName))
        {
            return;
        }

        ITypeSymbol? targetType = context.Operation switch
        {
            IInvocationOperation invocation => invocation.TargetMethod.ContainingType,
            IObjectCreationOperation creation => creation.Type,
            _ => null
        };

        if (targetType is null || !IsInCryptoNamespace(targetType))
        {
            return;
        }

        string usedMember = context.Operation switch
        {
            IInvocationOperation inv => $"{inv.TargetMethod.ContainingType.Name}.{inv.TargetMethod.Name}",
            IObjectCreationOperation cr => cr.Type?.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat) ?? "unknown",
            _ => "unknown"
        };

        if (IsAllowedCryptographyUsage(context.Operation, targetType))
        {
            return;
        }

        context.ReportDiagnostic(Diagnostic.Create(
            DiagnosticDescriptors.DisallowedCryptographyUsage,
            context.Operation.Syntax.GetLocation(),
            usedMember));
    }

    private static bool IsInCryptoNamespace(ITypeSymbol typeSymbol)
    {
        INamespaceSymbol? ns = typeSymbol.ContainingNamespace;
        while (ns is not null)
        {
            if (ns.Name == "Cryptography"
                && ns.ContainingNamespace?.Name == "Security"
                && ns.ContainingNamespace?.ContainingNamespace?.Name == "System"
                && ns.ContainingNamespace?.ContainingNamespace?.ContainingNamespace?.IsGlobalNamespace == true)
            {
                return true;
            }

            ns = ns.ContainingNamespace;
        }

        return false;
    }

    private static bool IsAllowedCryptographyUsage(IOperation operation, ITypeSymbol targetType)
    {
        // Allowlist 1: CryptographicOperations.FixedTimeEquals
        // Nalix has BitwiseOperations.FixedTimeEquals but this BCL call is a
        // known-compat shim until all call sites are migrated.
        if (operation is IInvocationOperation invocation
            && invocation.TargetMethod.Name == "FixedTimeEquals"
            && targetType.Name == "CryptographicOperations")
        {
            return true;
        }

        // Allowlist 2: Platform fallback shims in OsCsprng-like files.
        // Check if the containing method or type is in a known CSPRNG shim.
        ISymbol? containingSymbol = operation.SemanticModel?.GetEnclosingSymbol(
            operation.Syntax.Span.Start, System.Threading.CancellationToken.None);

        if (containingSymbol is not null)
        {
            INamedTypeSymbol? containingType = containingSymbol switch
            {
                IMethodSymbol method => method.ContainingType,
                IFieldSymbol field => field.ContainingType,
                IPropertySymbol prop => prop.ContainingType,
                _ => null
            };

            if (containingType is not null && IsApprovedCryptoShimType(containingType))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsApprovedCryptoShimType(INamedTypeSymbol typeSymbol)
    {
        // Allow types named OsCsprng, OsRandom, or similar platform CSPRNG shims.
        string name = typeSymbol.Name;
        return name is "OsCsprng" or "OsRandom" or "PlatformCsprng";
    }

    // ─── NALIX072: Allocating endpoint formatting in hot paths ──────────────

    private static void AnalyzeEndpointFormatting(OperationAnalysisContext context)
    {
        string? assemblyName = context.Operation.SemanticModel?.Compilation?.Assembly.Name;
        if (!IsNalixCoreAssembly(assemblyName))
        {
            return;
        }

        switch (context.Operation)
        {
            case IInvocationOperation invocation:
                AnalyzeEndpointInvocation(context, invocation);
                break;

            case IPropertyReferenceOperation propertyRef:
                AnalyzeEndpointPropertyReference(context, propertyRef);
                break;

            default:
                break;
        }
    }

    private static void AnalyzeEndpointInvocation(OperationAnalysisContext context, IInvocationOperation invocation)
    {
        IMethodSymbol targetMethod = invocation.TargetMethod;

        // Report IPAddress.ToString()
        if (targetMethod.Name == "ToString"
            && targetMethod.Parameters.Length == 0
            && invocation.Instance is not null
            && IsIPAddressType(invocation.Instance.Type))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.AllocatingEndpointFormatting,
                invocation.Syntax.GetLocation(),
                "IPAddress.ToString()"));
        }
    }

    private static void AnalyzeEndpointPropertyReference(OperationAnalysisContext context, IPropertyReferenceOperation propertyRef)
    {
        // Skip if inside TryFormatAddress (the zero-allocation alternative)
        if (IsInsideTryFormatAddress(context.Operation))
        {
            return;
        }

        string? propertyName = propertyRef.Property.Name;
        ITypeSymbol? containingType = propertyRef.Property.ContainingType;

        if (containingType is null)
        {
            return;
        }

        // Report INetworkEndpoint.Address (allocates in SocketEndpoint implementation)
        if (propertyName == "Address" && IsNetworkEndpointType(containingType))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.AllocatingEndpointFormatting,
                propertyRef.Syntax.GetLocation(),
                $"{containingType.Name}.Address"));
        }
    }

    private static bool IsIPAddressType(ITypeSymbol? type)
    {
        return type is not null
            && type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == "global::System.Net.IPAddress";
    }

    private static bool IsNetworkEndpointType(ITypeSymbol type)
    {
        string fullName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        return fullName is
            "global::Nalix.Abstractions.Networking.INetworkEndpoint"
            or "global::Nalix.Network.Internal.Transport.SocketEndpoint";
    }

    private static bool IsInsideTryFormatAddress(IOperation operation)
    {
        IOperation? current = operation.Parent;
        while (current is not null)
        {
            if (current is IInvocationOperation invocation
                && invocation.TargetMethod.Name == "TryFormatAddress")
            {
                return true;
            }

            current = current.Parent;
        }

        return false;
    }

    // ─── NALIX078: Unbounded reflection in AOT-sensitive Core code ──────────

    private static void AnalyzeReflectionUsage(OperationAnalysisContext context)
    {
        if (context.Operation is not IInvocationOperation invocation)
        {
            return;
        }

        string? assemblyName = context.Operation.SemanticModel?.Compilation?.Assembly.Name;
        if (!IsNalixCoreAssembly(assemblyName))
        {
            return;
        }

        IMethodSymbol targetMethod = invocation.TargetMethod;
        ITypeSymbol containingType = targetMethod.ContainingType;
        string containingTypeFullName = containingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

        // Check for dangerous assembly scanning
        if (targetMethod.Name is "GetTypes" or "GetExportedTypes"
            && containingTypeFullName is "global::System.Reflection.Assembly")
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.UnboundedReflectionInAotCode,
                invocation.Syntax.GetLocation(),
                $"{containingType.Name}.{targetMethod.Name}"));
            return;
        }

        if (targetMethod.Name == "GetAssemblies"
            && containingTypeFullName is "global::System.AppDomain")
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.UnboundedReflectionInAotCode,
                invocation.Syntax.GetLocation(),
                $"{containingType.Name}.{targetMethod.Name}"));
            return;
        }

        // Check for dynamic code generation
        if (targetMethod.Name == "Compile"
            && (containingTypeFullName is "global::System.Linq.Expressions.LambdaExpression"
                || TypeInheritsFrom(containingType, "global::System.Linq.Expressions.LambdaExpression")))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.UnboundedReflectionInAotCode,
                invocation.Syntax.GetLocation(),
                $"{containingType.Name}.Compile"));
            return;
        }

        // Check for dynamic generic construction
        if (targetMethod.Name is "MakeGenericType" or "MakeGenericMethod"
            && containingTypeFullName is "global::System.Type" or "global::System.Reflection.MethodInfo")
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.UnboundedReflectionInAotCode,
                invocation.Syntax.GetLocation(),
                $"{containingType.Name}.{targetMethod.Name}"));
            return;
        }

        // Check for string-based type lookup
        if (targetMethod.Name == "GetType"
            && targetMethod.Parameters.Length >= 1
            && targetMethod.Parameters[0].Type?.SpecialType == SpecialType.System_String
            && containingTypeFullName is "global::System.Type" or "global::System.Reflection.Assembly")
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.UnboundedReflectionInAotCode,
                invocation.Syntax.GetLocation(),
                $"{containingType.Name}.{targetMethod.Name}"));
            return;
        }

        // NOTE: Activator.CreateInstance(Type) detection is deferred.
        // It requires reliable differentiation between:
        //   - Activator.CreateInstance<T>() (allowed)
        //   - Activator.CreateInstance(typeof(KnownType)) (allowed)
        //   - Activator.CreateInstance(type) with unannotated runtime Type (report)
        //   - Activator.CreateInstance(type) with [DynamicallyAccessedMembers] (allowed)
        // This will be addressed in a future phase with more robust annotation detection.

        // Check for reflection invocations on MemberInfo subtypes
        if (IsReflectionInvokeOrAccessor(targetMethod, containingTypeFullName))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.UnboundedReflectionInAotCode,
                invocation.Syntax.GetLocation(),
                $"{containingType.Name}.{targetMethod.Name}"));
        }
    }

    private static bool IsReflectionInvokeOrAccessor(IMethodSymbol method, string containingTypeFullName)
    {
        // MethodInfo.Invoke, ConstructorInfo.Invoke
        if (method.Name == "Invoke"
            && containingTypeFullName is
                "global::System.Reflection.MethodInfo"
                or "global::System.Reflection.ConstructorInfo"
                or "global::System.Reflection.MethodBase")
        {
            return true;
        }

        // PropertyInfo.GetValue, PropertyInfo.SetValue
        if (method.Name is "GetValue" or "SetValue"
            && containingTypeFullName is "global::System.Reflection.PropertyInfo")
        {
            return true;
        }

        // FieldInfo.GetValue, FieldInfo.SetValue
        if (method.Name is "GetValue" or "SetValue"
            && containingTypeFullName is "global::System.Reflection.FieldInfo")
        {
            return true;
        }

        return false;
    }

    private static bool TypeInheritsFrom(ITypeSymbol type, string baseTypeFullName)
    {
        ITypeSymbol? current = type.BaseType;
        while (current is not null)
        {
            if (current.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == baseTypeFullName)
            {
                return true;
            }

            current = current.BaseType;
        }

        return false;
    }

    // NOTE: HasDynamicallyAccessedConstructorsAnnotation is deferred until
    // Activator.CreateInstance detection is implemented (see NALIX078 report).

    // ─── NALIX074: Eager string formatting in DiagnosticLog ─────────────────

    private static void AnalyzeDiagnosticLogCreation(OperationAnalysisContext context)
    {
        if (context.Operation is not IObjectCreationOperation creation)
        {
            return;
        }

        string? assemblyName = context.Operation.SemanticModel?.Compilation?.Assembly.Name;
        if (!IsNalixCoreAssembly(assemblyName))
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
            && !IsInsideIsEnabledGuard(creation))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DiagnosticDescriptors.EagerStringFormattingInDiagnosticLog,
                creation.Syntax.GetLocation()));
        }
    }

    private static bool IsInsideIsEnabledGuard(IOperation operation)
    {
        IOperation? current = operation.Parent;
        while (current is not null)
        {
            // Check if we're inside an if statement whose condition calls IsEnabled
            if (current is IConditionalOperation conditional
                && ContainsIsEnabledInvocation(conditional.Condition))
            {
                return true;
            }

            current = current.Parent;
        }

        return false;
    }

    private static bool ContainsIsEnabledInvocation(IOperation operation)
    {
        if (operation is IInvocationOperation invocation
            && invocation.TargetMethod.Name == "IsEnabled")
        {
            return true;
        }

        foreach (IOperation child in operation.ChildOperations)
        {
            if (ContainsIsEnabledInvocation(child))
            {
                return true;
            }
        }

        return false;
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
