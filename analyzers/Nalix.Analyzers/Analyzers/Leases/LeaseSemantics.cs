// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Nalix.Analyzers.Analyzers.Leases;

/// <summary>The <c>IBufferLease</c> ownership contract, shared by the signature-based and the flow-sensitive checks.</summary>
/// <remarks>
/// The contract (shared with NALIX039):
/// <list type="bullet">
/// <item>A parameter, field or property marked <c>[Borrowed]</c> does NOT own the lease.</item>
/// <item>A parameter inherits <c>[Borrowed]</c> from the interface member or base method it implements.</item>
/// <item>Any other parameter of a lease type takes ownership of the argument.</item>
/// <item><c>Dispose()</c> releases ownership. <c>Retain()</c> on a borrowed parameter grants one release;
/// on an owned lease it adds an owner (analysis is skipped).</item>
/// <item>A borrowed lease must not outlive the call: it cannot be returned, stored (nor its <c>Memory</c>), or captured by a
/// lambda queued to Task/ThreadPool without <c>Retain()</c>.</item>
/// </list>
/// </remarks>
internal static class LeaseSemantics
{
    internal static bool IsLeaseType(ITypeSymbol type, INamedTypeSymbol leaseType)
    {
        if (SymbolEqualityComparer.Default.Equals(type, leaseType))
        {
            return true;
        }

        foreach (INamedTypeSymbol @interface in type.AllInterfaces)
        {
            if (SymbolEqualityComparer.Default.Equals(@interface, leaseType))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsBorrowed(ISymbol symbol)
    {
        foreach (AttributeData attribute in symbol.GetAttributes())
        {
            if (attribute.AttributeClass?.Name is "BorrowedAttribute" or "NoDisposeAttribute")
            {
                return true;
            }
        }

        return false;
    }

    // A parameter is borrowed when it, or the parameter it implements or overrides, is marked [Borrowed].
    internal static bool IsBorrowedParameter(IParameterSymbol parameter)
        => IsBorrowed(parameter) || TryFindBaseParameter(parameter, borrowed: true, out _);

    // Finds the matching parameter of an overridden method or implemented interface member whose
    // borrowed state equals 'borrowed'.
    internal static bool TryFindBaseParameter(IParameterSymbol parameter, bool borrowed, out IParameterSymbol? baseParameter)
    {
        baseParameter = null;
        if (parameter.ContainingSymbol is not IMethodSymbol method)
        {
            return false;
        }

        int ordinal = parameter.Ordinal;
        if (method.OverriddenMethod is { } overridden
            && overridden.Parameters.Length > ordinal
            && IsBorrowedParameter(overridden.Parameters[ordinal]) == borrowed)
        {
            baseParameter = overridden.Parameters[ordinal];
            return true;
        }

        if (method.ContainingType is not { } type || method.IsStatic)
        {
            return false;
        }

        foreach (INamedTypeSymbol @interface in type.AllInterfaces)
        {
            foreach (ISymbol member in @interface.GetMembers())
            {
                if (member is IMethodSymbol interfaceMethod
                    && interfaceMethod.Parameters.Length > ordinal
                    && SymbolEqualityComparer.Default.Equals(type.FindImplementationForInterfaceMember(interfaceMethod), method)
                    && IsBorrowedParameter(interfaceMethod.Parameters[ordinal]) == borrowed)
                {
                    baseParameter = interfaceMethod.Parameters[ordinal];
                    return true;
                }
            }
        }

        return false;
    }

    internal static bool IsParameterlessDispose(IInvocationOperation invocation)
        => invocation.TargetMethod.Name == "Dispose" && invocation.Arguments.Length == 0;

    // A parameter takes ownership when it is a lease-typed, non-[Borrowed] parameter of a
    // regular method or constructor. Delegate/event invocations and generic parameters
    // (e.g. Tuple.Create<T>) cannot carry [Borrowed], so they are treated as borrowing.
    internal static bool TakesOwnership(IParameterSymbol target, IOperation? call, INamedTypeSymbol leaseType)
    {
        if (IsBorrowedParameter(target)
            || target.OriginalDefinition.Type is ITypeParameterSymbol
            || !IsLeaseType(target.Type, leaseType)
            || IsConditionalTransfer(call))
        {
            return false;
        }

        return call is not IInvocationOperation { TargetMethod.MethodKind: MethodKind.DelegateInvoke };
    }

    // A method that returns bool ('TryEnqueue(lease)', 'Push(lease)') transfers ownership only on
    // success; the caller disposes on failure, so it is not treated as an unconditional release.
    private static bool IsConditionalTransfer(IOperation? call)
        => call is IInvocationOperation invocation
           && invocation.TargetMethod.ReturnType.SpecialType == SpecialType.System_Boolean;

    internal static string GetCalleeName(IOperation? call) => call switch
    {
        IInvocationOperation invocation => invocation.TargetMethod.Name,
        IObjectCreationOperation creation => creation.Type?.Name ?? "constructor",
        _ => "method"
    };

    internal static ISymbol GetEnclosingFunction(IOperation operation, ISymbol owningSymbol)
    {
        for (IOperation? current = operation.Parent; current is not null; current = current.Parent)
        {
            switch (current)
            {
                case IAnonymousFunctionOperation lambda:
                    return lambda.Symbol;
                case ILocalFunctionOperation localFunction:
                    return localFunction.Symbol;

                default:
                    break;
            }
        }

        return owningSymbol;
    }
}
