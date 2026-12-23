// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Nalix.Analyzers.Analyzers.Internal;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers.Rules;

/// <summary>Rules for the member layout of <c>[SerializePackable]</c> and <c>IFixedSizeSerializable</c> types.</summary>
internal static class SerializationRules
{
    private const int UnusuallyLargeSerializeOrderGapThreshold = 128;

    internal static void AnalyzeSerializationType(SymbolAnalysisContext context, INamedTypeSymbol typeSymbol, SymbolSet symbols)
    {
        AttributeData? serializePackable = typeSymbol.GetAttributes()
            .FirstOrDefault(a => SymbolMatching.IsSymbol(a.AttributeClass, symbols.SerializePackableAttribute));

        if (serializePackable is null)
        {
            return;
        }

        bool isExplicitLayout = IsExplicitSerializeLayout(serializePackable, symbols.SerializeLayoutType);
        bool isPacketBaseType = PacketShape.InheritsPacketBase(typeSymbol, symbols);
        List<(ISymbol Member, int Order)> serializeOrderedMembers = [];

        List<ISymbol> allMembers = [];
        for (INamedTypeSymbol? current = typeSymbol; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            allMembers.AddRange(current.GetMembers());
        }

        foreach (ISymbol member in allMembers)
        {
            if (member.Kind is not (SymbolKind.Property or SymbolKind.Field) || member.IsImplicitlyDeclared || member.IsStatic
                || member is IPropertySymbol { IsIndexer: true })
            {
                continue;
            }

            bool hasIgnore = SymbolMatching.HasAttribute(member, symbols.SerializeIgnoreAttribute);
            int? headerOrder = GetSerializeOrder(member, symbols.SerializeHeaderAttribute);
            int? order = GetSerializeOrder(member, symbols.SerializeOrderAttribute);
            bool hasDynamic = SymbolMatching.HasAttribute(member, symbols.SerializeDynamicSizeAttribute);
            ITypeSymbol memberType = member is IPropertySymbol property ? property.Type : ((IFieldSymbol)member).Type;

            if (hasIgnore && order.HasValue)
            {
                DiagnosticReporter.Report(context, DiagnosticDescriptors.SerializeIgnoreConflictsWithOrder, member, member.Name);
            }

            if (headerOrder.HasValue && order.HasValue)
            {
                DiagnosticReporter.Report(
                    context,
                    DiagnosticDescriptors.SerializeHeaderConflictsWithOrder,
                    member,
                    member.Name);
            }

            int? finalOrder = headerOrder ?? order;

            if (finalOrder.HasValue)
            {
                if (order.HasValue)
                {
                    serializeOrderedMembers.Add((member, order.Value));
                }

                if (finalOrder.Value < 0)
                {
                    DiagnosticReporter.Report(context, DiagnosticDescriptors.NegativeSerializeOrder, member, member.Name, finalOrder.Value);
                }

                if (isPacketBaseType
                    && headerOrder.HasValue && headerOrder.Value == 0
                    && SymbolEqualityComparer.Default.Equals(member.ContainingType, typeSymbol))
                {
                    DiagnosticReporter.Report(
                        context,
                        DiagnosticDescriptors.ReservedPacketHeaderSlot,
                        member,
                        member.Name);
                }


            }
            else if (isExplicitLayout && !hasIgnore && !IsComputedProperty(member))
            {
                DiagnosticReporter.Report(context, DiagnosticDescriptors.ExplicitSerializationMemberMissingOrder, member, member.Name);
            }

            if (hasDynamic && IsFixedSizeSerializationType(memberType))
            {
                DiagnosticReporter.Report(
                    context,
                    DiagnosticDescriptors.SerializeDynamicSizeOnFixedMember,
                    member,
                    member.Name,
                    memberType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
            }
        }

        foreach (IGrouping<int, (ISymbol Member, int Order)> duplicateGroup in serializeOrderedMembers.GroupBy(static x => x.Order).Where(static g => g.Count() > 1))
        {
            foreach ((ISymbol member, _) in duplicateGroup)
            {
                DiagnosticReporter.Report(
                    context,
                    DiagnosticDescriptors.DuplicateSerializeOrder,
                    member,
                    member.Name,
                    duplicateGroup.Key,
                    typeSymbol.Name);
            }
        }

        bool hasDuplicateSerializeOrder = serializeOrderedMembers
            .GroupBy(static x => x.Order)
            .Any(static g => g.Count() > 1);

        if (hasDuplicateSerializeOrder)
        {
            return;
        }

        List<(ISymbol Member, int Order)> sortedSerializeOrders = [.. serializeOrderedMembers.OrderBy(static x => x.Order)];
        for (int i = 1; i < sortedSerializeOrders.Count; i++)
        {
            (ISymbol currentMember, int currentOrder) = sortedSerializeOrders[i];
            int previousOrder = sortedSerializeOrders[i - 1].Order;
            int gap = currentOrder - previousOrder;
            if (gap >= UnusuallyLargeSerializeOrderGapThreshold)
            {
                DiagnosticReporter.Report(
                    context,
                    DiagnosticDescriptors.UnusuallyLargeSerializeOrderGap,
                    currentMember,
                    currentMember.Name,
                    currentOrder,
                    previousOrder);
            }
        }
    }

    // No setter and no backing field: the getter has a body and the property stores nothing. A property read
    // from metadata is left alone, because its private backing field may not be visible.
    private static bool IsComputedProperty(ISymbol member)
    {
        if (member is not IPropertySymbol { SetMethod: null, IsAbstract: false } property
            || property.DeclaringSyntaxReferences.Length == 0)
        {
            return false;
        }

        foreach (ISymbol candidate in property.ContainingType.GetMembers())
        {
            // For a partial property, a 'field' backing field belongs to the implementation part.
            if (candidate is IFieldSymbol { AssociatedSymbol: IPropertySymbol owner }
                && (SymbolEqualityComparer.Default.Equals(owner, property)
                    || SymbolEqualityComparer.Default.Equals(owner, property.PartialImplementationPart)))
            {
                return false;
            }
        }

        return true;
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
            || !SymbolMatching.IsSymbol(arg.Type, serializeLayoutType)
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
            .FirstOrDefault(a => SymbolMatching.IsSymbol(a.AttributeClass, serializeOrderAttribute));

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

    internal static void AnalyzeFixedSizeSerializableDynamics(SymbolAnalysisContext context, INamedTypeSymbol typeSymbol, SymbolSet symbols)
    {
        if (!SymbolMatching.Implements(typeSymbol, symbols.FixedSizeSerializableType))
        {
            return;
        }

        foreach (ISymbol member in typeSymbol.GetMembers())
        {
            if (member is not IPropertySymbol and not IFieldSymbol
                || member.IsStatic
                || member.IsImplicitlyDeclared
                || member is IPropertySymbol { IsIndexer: true }
                || SymbolMatching.HasAttribute(member, symbols.SerializeIgnoreAttribute))
            {
                continue;
            }

            // Like the formatter generator, a private member is serialized only when it opts in with an attribute;
            // an unattributed private field (a cache, a lock) never reaches the wire.
            if (member.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal)
                && !SymbolMatching.HasAttribute(member, symbols.SerializeOrderAttribute)
                && !SymbolMatching.HasAttribute(member, symbols.SerializeHeaderAttribute)
                && !SymbolMatching.HasAttribute(member, symbols.SerializeDynamicSizeAttribute))
            {
                continue;
            }

            ITypeSymbol memberType = member is IPropertySymbol p ? p.Type : ((IFieldSymbol)member).Type;
            if (IsDynamicSizeType(memberType, symbols))
            {
                DiagnosticReporter.Report(
                    context,
                    DiagnosticDescriptors.FixedSizeSerializableHasDynamicMember,
                    member,
                    typeSymbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                    member.Name,
                    memberType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
            }
        }
    }

    private static bool IsDynamicSizeType(ITypeSymbol typeSymbol, SymbolSet symbols)
    {
        if (typeSymbol.SpecialType == SpecialType.System_String
            || typeSymbol is IArrayTypeSymbol
            || SymbolMatching.Implements(typeSymbol, symbols.PacketInterface))
        {
            return true;
        }

        // T? writes a presence byte and then the value only when there is one, so its size depends on the value.
        if (typeSymbol.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
        {
            return true;
        }

        // An unresolved type or an open type parameter cannot be judged; a nested type that declares its own fixed
        // size is fixed. Anything else that is not unmanaged (List<T>, Dictionary<K,V>, Memory<T>, BufferLease, ...)
        // is written with a length or presence prefix.
        if (typeSymbol.TypeKind is TypeKind.Error or TypeKind.TypeParameter
            || SymbolMatching.Implements(typeSymbol, symbols.FixedSizeSerializableType))
        {
            return false;
        }

        return !typeSymbol.IsUnmanagedType;
    }
}
