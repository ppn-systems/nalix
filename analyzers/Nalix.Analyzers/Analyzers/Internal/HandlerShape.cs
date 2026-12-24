// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace Nalix.Analyzers.Analyzers.Internal;

/// <summary>Reads a packet handler from its symbols: opcode, handler name, context parameter and supported signature.</summary>
internal static class HandlerShape
{
    // Returns the name the source gives the handler, or null for an unnamed one. Roslyn puts default values into
    // ConstructorArguments, so a value equal to the parameter's default is no name (an explicit "None" included).
    internal static string? GetPacketHandlerName(INamedTypeSymbol typeSymbol, INamedTypeSymbol? controllerAttributeSymbol)
    {
        AttributeData? attribute = typeSymbol.GetAttributes()
            .FirstOrDefault(a => SymbolMatching.IsSymbol(a.AttributeClass, controllerAttributeSymbol));
        if (attribute?.AttributeConstructor is not { Parameters.Length: > 0 } constructor
            || attribute.ConstructorArguments.Length == 0
            || attribute.ConstructorArguments[0].Value is not string name
            || string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        IParameterSymbol nameParameter = constructor.Parameters[0];
        return nameParameter.HasExplicitDefaultValue && Equals(nameParameter.ExplicitDefaultValue, name) ? null : name;
    }

    internal static ushort? GetOpcode(IMethodSymbol methodSymbol, INamedTypeSymbol? packetAttributeSymbol)
    {
        AttributeData? attribute = methodSymbol.GetAttributes()
            .FirstOrDefault(a => SymbolMatching.IsSymbol(a.AttributeClass, packetAttributeSymbol));

        if (attribute?.ConstructorArguments.Length != 1)
        {
            return null;
        }

        object? value = attribute.ConstructorArguments[0].Value;
        return value switch
        {
            ushort u => u,
            int i => (ushort)i,
            _ => null
        };
    }

    internal static bool IsNalixHandlerCandidate(IMethodSymbol methodSymbol, SymbolSet symbols)
    {
        if (methodSymbol.Parameters.Length is < 1 or > 3)
        {
            return false;
        }

        ITypeSymbol firstParameterType = methodSymbol.Parameters[0].Type;
        return SymbolMatching.Implements(firstParameterType, symbols.PacketInterface) || IsPacketContext(firstParameterType, symbols);
    }

    internal static bool IsPacketContext(ITypeSymbol? type, SymbolSet symbols)
    {
        if (type is not INamedTypeSymbol namedType)
        {
            return false;
        }

        if (!namedType.IsGenericType)
        {
            return false;
        }

        INamedTypeSymbol genericDef = namedType.ConstructedFrom;
        return SymbolMatching.IsSymbol(genericDef, symbols.PacketContextType)
               || SymbolMatching.IsSymbol(genericDef, symbols.PacketContextInterface);
    }

    internal static bool TryGetPacketContextType(IMethodSymbol methodSymbol, INamedTypeSymbol? packetContextSymbol, out ITypeSymbol? packetType)
    {
        packetType = null;

        if (methodSymbol.Parameters.Length == 0)
        {
            return false;
        }

        ITypeSymbol firstParameterType = methodSymbol.Parameters[0].Type;
        if (firstParameterType is not INamedTypeSymbol namedType
            || !namedType.IsGenericType
            || !SymbolMatching.IsSymbol(namedType.ConstructedFrom, packetContextSymbol))
        {
            return false;
        }

        packetType = namedType.TypeArguments[0];
        return true;
    }

    internal static ITypeSymbol? GetLegacyPacketType(IMethodSymbol methodSymbol, SymbolSet symbols)
    {
        if (methodSymbol.Parameters.Length == 0)
        {
            return null;
        }

        ITypeSymbol firstParameterType = methodSymbol.Parameters[0].Type;
        if (IsPacketContext(firstParameterType, symbols))
        {
            return null;
        }

        return SymbolMatching.Implements(firstParameterType, symbols.PacketInterface) ? firstParameterType : null;
    }

    // Canonical handler shape: first parameter is IPacketContext<T>, optional trailing parameters must be annotated with [FromScope]
    internal static bool HasSupportedParameterSignature(IMethodSymbol methodSymbol, SymbolSet symbols)
    {
        ImmutableArray<IParameterSymbol> parameters = methodSymbol.Parameters;
        if (parameters.Length == 0 || !IsPacketContext(parameters[0].Type, symbols))
        {
            return false;
        }

        for (int i = 1; i < parameters.Length; i++)
        {
            IParameterSymbol param = parameters[i];
            if (!param.Type.IsReferenceType)
            {
                return false;
            }

            if (symbols.FromScopeAttribute is not null && SymbolMatching.HasAttribute(param, symbols.FromScopeAttribute))
            {
                continue;
            }

            if (param.GetAttributes().Any(a =>
                a.AttributeClass?.ToDisplayString() == "Nalix.Abstractions.Injection.FromScopeAttribute"
                || (symbols.FromScopeAttribute is null && a.AttributeClass?.Name is "FromScope" or "FromScopeAttribute")))
            {
                continue;
            }

            return false;
        }

        return true;
    }

    internal static bool HasSupportedReturnType(ITypeSymbol returnType, SymbolSet symbols)
    {
        if (returnType.SpecialType == SpecialType.System_Void)
        {
            return true;
        }

        if (SymbolMatching.IsSymbol(returnType, symbols.TaskType)
            || SymbolMatching.IsSymbol(returnType, symbols.ValueTaskType))
        {
            return true;
        }

        if (SymbolMatching.Implements(returnType, symbols.PacketInterface))
        {
            return true;
        }

        if (returnType is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Byte })
        {
            return true;
        }

        if (SymbolMatching.IsSymbol(returnType, symbols.MemoryByteType)
            || SymbolMatching.IsSymbol(returnType, symbols.ReadOnlyMemoryByteType))
        {
            return true;
        }

        if (returnType is INamedTypeSymbol namedReturnType && namedReturnType.IsGenericType)
        {
            if (SymbolMatching.IsSymbol(namedReturnType.ConstructedFrom, symbols.GenericTaskType)
                || SymbolMatching.IsSymbol(namedReturnType.ConstructedFrom, symbols.GenericValueTaskType))
            {
                return namedReturnType.TypeArguments.Length == 1
                    && HasSupportedReturnType(namedReturnType.TypeArguments[0], symbols);
            }

            // Streaming handlers: the dispatcher sends every packet an IAsyncEnumerable<IPacket> yields.
            return namedReturnType.ConstructedFrom.ToDisplayString() == "System.Collections.Generic.IAsyncEnumerable<T>"
                && SymbolMatching.Implements(namedReturnType.TypeArguments[0], symbols.PacketInterface);
        }

        return false;
    }
}
