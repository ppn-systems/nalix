// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Nalix.Analyzers.Analyzers.Internal;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers.Rules;

/// <summary>NALIX078: unbounded reflection in AOT-sensitive Nalix core code.</summary>
internal static class ReflectionRules
{
    internal static void AnalyzeReflectionUsage(OperationAnalysisContext context)
    {
        if (context.Operation is not IInvocationOperation invocation)
        {
            return;
        }

        string? assemblyName = context.Operation.SemanticModel?.Compilation?.Assembly.Name;
        if (!CoreAssemblies.IsNalixCoreAssembly(assemblyName))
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
}
