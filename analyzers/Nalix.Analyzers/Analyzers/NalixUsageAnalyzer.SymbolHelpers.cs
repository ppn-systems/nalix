// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Nalix.Analyzers.Analyzers;

public sealed partial class NalixUsageAnalyzer
{
    private static string? GetPacketHandlerName(INamedTypeSymbol typeSymbol, INamedTypeSymbol? controllerAttributeSymbol)
    {
        AttributeData? attribute = typeSymbol.GetAttributes()
            .FirstOrDefault(a => IsSymbol(a.AttributeClass, controllerAttributeSymbol));
        if (attribute is null)
        {
            return null;
        }

        if (attribute.ConstructorArguments.Length > 0 && attribute.ConstructorArguments[0].Value is string ctorName && !string.IsNullOrWhiteSpace(ctorName))
        {
            return ctorName;
        }

        return attribute.NamedArguments
            .Where(namedArg => namedArg.Key == "Name" && namedArg.Value.Value is string namedName && !string.IsNullOrWhiteSpace(namedName))
            .Select(namedArg => (string)namedArg.Value.Value!)
            .FirstOrDefault();
    }

    private static bool IsNalixHandlerCandidate(IMethodSymbol methodSymbol, SymbolSet symbols)
    {
        if (methodSymbol.Parameters.Length is < 1 or > 3)
        {
            return false;
        }

        ITypeSymbol firstParameterType = methodSymbol.Parameters[0].Type;
        return Implements(firstParameterType, symbols.PacketInterface) || IsPacketContext(firstParameterType, symbols);
    }

    private static bool TryGetPacketContextType(IMethodSymbol methodSymbol, INamedTypeSymbol? packetContextSymbol, out ITypeSymbol? packetType)
    {
        packetType = null;

        if (methodSymbol.Parameters.Length == 0)
        {
            return false;
        }

        ITypeSymbol firstParameterType = methodSymbol.Parameters[0].Type;
        if (firstParameterType is not INamedTypeSymbol namedType
            || !namedType.IsGenericType
            || !IsSymbol(namedType.ConstructedFrom, packetContextSymbol))
        {
            return false;
        }

        packetType = namedType.TypeArguments[0];
        return true;
    }

    private static ITypeSymbol? GetLegacyPacketType(IMethodSymbol methodSymbol, SymbolSet symbols)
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

        return Implements(firstParameterType, symbols.PacketInterface) ? firstParameterType : null;
    }

    private static ushort? GetOpcode(IMethodSymbol methodSymbol, INamedTypeSymbol? packetAttributeSymbol)
    {
        AttributeData? attribute = methodSymbol.GetAttributes()
            .FirstOrDefault(a => IsSymbol(a.AttributeClass, packetAttributeSymbol));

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

    private static bool IsSymbol(ISymbol? symbol, ISymbol? target)
    {
        if (symbol is null || target is null)
        {
            return false;
        }

        if (SymbolEqualityComparer.Default.Equals(symbol, target))
        {
            return true;
        }

        string s1 = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        string s2 = target.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if (s1 == s2)
        {
            return true;
        }

        return symbol.ToDisplayString() == target.ToDisplayString();
    }

    /// <summary>
    /// Returns whether <paramref name="type"/> is <c>NetworkApplicationBuilder</c> or an interface it implements.
    /// Every fluent method of the builder returns <c>INetworkApplicationBuilder</c>, so a chained <c>Build()</c> or
    /// <c>MapHandlers&lt;T&gt;()</c> binds to the interface member, not to the class.
    /// </summary>
    private static bool IsNetworkApplicationBuilder(INamedTypeSymbol type, INamedTypeSymbol? builderType)
        => builderType is not null
           && (IsSymbol(type, builderType)
               || (type.TypeKind == TypeKind.Interface && builderType.AllInterfaces.Any(i => IsSymbol(i, type))));

    private static bool HasAttribute(ISymbol symbol, INamedTypeSymbol? attributeSymbol)
        => attributeSymbol is not null && symbol.GetAttributes().Any(a => IsSymbol(a.AttributeClass, attributeSymbol));

    private static bool IsPacketContext(ITypeSymbol? type, SymbolSet symbols)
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
        return IsSymbol(genericDef, symbols.PacketContextType)
               || IsSymbol(genericDef, symbols.PacketContextInterface);
    }

    private static bool HasInternalByPass(IMethodSymbol methodSymbol, INamedTypeSymbol typeSymbol, SymbolSet symbols)
    {
        return HasAttribute(methodSymbol, symbols.ReservedOpcodePermittedAttribute)
               || HasAttribute(typeSymbol, symbols.ReservedOpcodePermittedAttribute);
    }

    private static bool Implements(ITypeSymbol typeSymbol, INamedTypeSymbol? interfaceSymbol)
        => interfaceSymbol is not null && (IsSymbol(typeSymbol, interfaceSymbol)
           || typeSymbol.AllInterfaces.Any(i => IsSymbol(i, interfaceSymbol)));

    private static bool ImplementsOpenGeneric(ITypeSymbol typeSymbol, INamedTypeSymbol? openGenericInterfaceSymbol)
        => openGenericInterfaceSymbol is not null && typeSymbol.AllInterfaces
            .OfType<INamedTypeSymbol>()
            .Any(i => i.IsGenericType && IsSymbol(i.ConstructedFrom, openGenericInterfaceSymbol));

    private static bool IsAssignable(ITypeSymbol from, ITypeSymbol? to)
        => to is not null && (IsSymbol(from, to)
           || from.AllInterfaces.Any(i => IsSymbol(i, to))
           || HasBaseType(from, to));

    private static bool HasBaseType(ITypeSymbol typeSymbol, ITypeSymbol? expectedBase)
    {
        if (expectedBase is null)
        {
            return false;
        }

        ITypeSymbol? current = typeSymbol.BaseType;
        while (current is not null)
        {
            if (IsSymbol(current, expectedBase))
            {
                return true;
            }

            current = current.BaseType;
        }

        return false;
    }

    private static bool InheritsPacketBase(INamedTypeSymbol typeSymbol, SymbolSet symbols)
    {
        INamedTypeSymbol? current = typeSymbol.BaseType;
        while (current is not null)
        {
            if (current.IsGenericType && IsSymbol(current.ConstructedFrom, symbols.PacketBaseType))
            {
                return true;
            }

            current = current.BaseType;
        }

        return false;
    }

    private static bool IsExplicitSerializeLayout(AttributeData serializePackable, INamedTypeSymbol? serializeLayoutType)
    {
        if (serializePackable.ConstructorArguments.Length != 1)
        {
            return false;
        }

        TypedConstant arg = serializePackable.ConstructorArguments[0];
        if (arg.Type is null
            || serializeLayoutType is null
            || !IsSymbol(arg.Type, serializeLayoutType)
            || arg.Value is null)
        {
            return false;
        }

        // Resolve by enum member value instead of hardcoded numeric constants.
        object? explicitValue = serializeLayoutType.GetMembers()
            .OfType<IFieldSymbol>()
            .FirstOrDefault(static field => field.Name == "Explicit")
            ?.ConstantValue;

        return explicitValue is not null
               && Equals(Convert.ToInt32(arg.Value, CultureInfo.InvariantCulture), Convert.ToInt32(explicitValue, CultureInfo.InvariantCulture));
    }

    private static int? GetSerializeOrder(ISymbol symbol, INamedTypeSymbol? serializeOrderAttribute)
    {
        AttributeData? attribute = symbol.GetAttributes()
            .FirstOrDefault(a => IsSymbol(a.AttributeClass, serializeOrderAttribute));

        if (attribute?.ConstructorArguments.Length != 1)
        {
            return null;
        }

        object? value = attribute.ConstructorArguments[0].Value;
        return value switch
        {
            int intValue => intValue,
            byte byteValue => byteValue,
            short shortValue => shortValue,
            _ => null
        };
    }

    private static int? GetMiddlewareOrder(ITypeSymbol typeSymbol, INamedTypeSymbol? middlewareOrderAttribute)
    {
        AttributeData? attribute = FindInheritedAttribute(typeSymbol, middlewareOrderAttribute);

        if (attribute?.ConstructorArguments.Length != 1)
        {
            return null;
        }

        object? value = attribute.ConstructorArguments[0].Value;
        return value switch
        {
            int intValue => intValue,
            short shortValue => shortValue,
            byte byteValue => byteValue,
            sbyte sbyteValue => sbyteValue,
            _ => null
        };
    }

    /// <summary>
    /// Returns the attribute declared on <paramref name="typeSymbol"/> or, failing that, on its nearest base type.
    /// <c>MiddlewareOrderAttribute</c> is inherited and the pipeline reads it with
    /// <c>Attribute.GetCustomAttribute(type, ...)</c>, so a middleware takes its order from its base class.
    /// </summary>
    private static AttributeData? FindInheritedAttribute(ITypeSymbol typeSymbol, INamedTypeSymbol? attributeSymbol)
    {
        for (ITypeSymbol? current = typeSymbol; current is not null; current = current.BaseType)
        {
            AttributeData? attribute = current.GetAttributes()
                .FirstOrDefault(a => IsSymbol(a.AttributeClass, attributeSymbol));
            if (attribute is not null)
            {
                return attribute;
            }
        }

        return null;
    }

    private static bool IsFixedSizeSerializationType(ITypeSymbol typeSymbol)
    {
        if (typeSymbol.SpecialType == SpecialType.System_String)
        {
            return false;
        }

        if (typeSymbol is IArrayTypeSymbol)
        {
            return false;
        }

        return typeSymbol.IsValueType || typeSymbol.SpecialType is not SpecialType.None;
    }

    private static bool IsSupportedConfigurationType(ITypeSymbol typeSymbol)
    {
        if (typeSymbol.TypeKind == TypeKind.Enum)
        {
            return true;
        }

        // The generator binds an enum? through GetEnum<TEnum> as well; other nullable value types are still unsupported.
        if (typeSymbol is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments.Length: 1 } nullable
            && nullable.TypeArguments[0].TypeKind == TypeKind.Enum)
        {
            return true;
        }

        if (typeSymbol.SpecialType is SpecialType.System_Char
            or SpecialType.System_String
            or SpecialType.System_Boolean
            or SpecialType.System_SByte
            or SpecialType.System_Byte
            or SpecialType.System_Int16
            or SpecialType.System_UInt16
            or SpecialType.System_Int32
            or SpecialType.System_UInt32
            or SpecialType.System_Int64
            or SpecialType.System_UInt64
            or SpecialType.System_Single
            or SpecialType.System_Double
            or SpecialType.System_Decimal
            or SpecialType.System_DateTime)
        {
            return true;
        }

        return typeSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) is "global::System.Guid" or "global::System.TimeSpan";
    }

    private static bool TryGetConstantInt(IOperation operation, out int value)
    {
        object? constantValue = operation.ConstantValue.HasValue ? operation.ConstantValue.Value : null;
        switch (constantValue)
        {
            case int intValue:
                value = intValue;
                return true;
            case short shortValue:
                value = shortValue;
                return true;
            case sbyte sbyteValue:
                value = sbyteValue;
                return true;
            case byte byteValue:
                value = byteValue;
                return true;
            default:
                value = default;
                return false;
        }
    }

    private static bool IsNullLiteral(IOperation operation)
        => operation.ConstantValue.HasValue && operation.ConstantValue.Value is null;

    private static ITypeSymbol? GetUnderlyingType(IOperation operation)
    {
        IOperation current = operation;
        while (current is IConversionOperation conversion)
        {
            current = conversion.Operand;
        }

        return current.Type ?? operation.Type;
    }

    private static bool IsInboundAlwaysExecute(AttributeData stageAttribute, INamedTypeSymbol? middlewareStageType)
    {
        if (stageAttribute.ConstructorArguments.Length != 1
            || stageAttribute.ConstructorArguments[0].Type is null
            || !IsSymbol(stageAttribute.ConstructorArguments[0].Type, middlewareStageType)
            || stageAttribute.ConstructorArguments[0].Value is not byte stageValue
            || stageValue != 0)
        {
            return false;
        }

        foreach (KeyValuePair<string, TypedConstant> namedArgument in stageAttribute.NamedArguments)
        {
            if (namedArgument.Key == "AlwaysExecute"
                && namedArgument.Value.Value is bool alwaysExecute
                && alwaysExecute)
            {
                return true;
            }
        }

        return false;
    }

    private static void Report(SymbolAnalysisContext context, DiagnosticDescriptor descriptor, IMethodSymbol methodSymbol, params object[] messageArgs)
    {
        Location? location = methodSymbol.Locations.FirstOrDefault(static l => l.IsInSource);
        if (location is not null)
        {
            context.ReportDiagnostic(Diagnostic.Create(descriptor, location, messageArgs));
        }
    }

    private static void Report(SymbolAnalysisContext context, DiagnosticDescriptor descriptor, ISymbol symbol, params object[] messageArgs)
    {
        Location? location = symbol.Locations.FirstOrDefault(static l => l.IsInSource);
        if (location is not null)
        {
            context.ReportDiagnostic(Diagnostic.Create(descriptor, location, messageArgs));
        }
    }

    private static void Report(OperationAnalysisContext context, DiagnosticDescriptor descriptor, Location location, params object[] messageArgs)
        => context.ReportDiagnostic(Diagnostic.Create(descriptor, location, messageArgs));

    private static void Report(OperationAnalysisContext context, DiagnosticDescriptor descriptor, SyntaxNode syntax, params object[] messageArgs)
    {
        Location location = syntax.GetLocation();
        context.ReportDiagnostic(Diagnostic.Create(descriptor, location, messageArgs));
    }
}
