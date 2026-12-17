// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Nalix.Analyzers.Diagnostics;

namespace Nalix.Analyzers.Analyzers;

public sealed partial class NalixUsageAnalyzer
{
    private const int UnusuallyLargeSerializeOrderGapThreshold = 128;

    private static void AnalyzeConfigurationType(SymbolAnalysisContext context, INamedTypeSymbol typeSymbol, SymbolSet symbols)
    {
        if (!HasBaseType(typeSymbol, symbols.ConfigurationLoaderType))
        {
            return;
        }

        foreach (IPropertySymbol property in typeSymbol.GetMembers().OfType<IPropertySymbol>())
        {
            if (property.IsImplicitlyDeclared
                || property.DeclaredAccessibility != Accessibility.Public
                || property.IsStatic
                || HasAttribute(property, symbols.ConfigurationIgnoreAttribute))
            {
                continue;
            }

            if (property.SetMethod is null)
            {
                Report(
                    context,
                    DiagnosticDescriptors.ConfigurationPropertyNotBindable,
                    property,
                    property.Name,
                    typeSymbol.Name,
                    "does not declare a setter");
                continue;
            }

            // ConfigurationGenerator skips an init-only setter, which cannot be assigned after construction (CS8852),
            // so the property keeps its initial value whatever the file says.
            if (property.SetMethod.IsInitOnly)
            {
                Report(
                    context,
                    DiagnosticDescriptors.ConfigurationPropertyNotBindable,
                    property,
                    property.Name,
                    typeSymbol.Name,
                    "has an init-only setter");
                continue;
            }

            if (property.SetMethod.DeclaredAccessibility != Accessibility.Public)
            {
                Report(
                    context,
                    DiagnosticDescriptors.ConfigurationPropertyNotBindable,
                    property,
                    property.Name,
                    typeSymbol.Name,
                    "does not have a public setter");
                continue;
            }

            if (!IsSupportedConfigurationType(property.Type))
            {
                Report(
                    context,
                    DiagnosticDescriptors.UnsupportedConfigurationPropertyType,
                    property,
                    property.Name,
                    typeSymbol.Name,
                    property.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
            }
            else
            {
                AnalyzeValidationAttributes(context, typeSymbol, property);
            }
        }
    }

    private static void AnalyzeMiddlewareType(SymbolAnalysisContext context, INamedTypeSymbol typeSymbol, SymbolSet symbols)
    {
        if (!ImplementsOpenGeneric(typeSymbol, symbols.PacketMiddlewareType))
        {
            return;
        }

        AttributeData? orderAttribute = FindInheritedAttribute(typeSymbol, symbols.MiddlewareOrderAttribute);
        // MiddlewareStageAttribute is inherited too, and the pipeline reads it the same way as MiddlewareOrderAttribute.
        AttributeData? stageAttribute = FindInheritedAttribute(typeSymbol, symbols.MiddlewareStageAttribute);

        if (orderAttribute is null)
        {
            Report(context, DiagnosticDescriptors.PacketMiddlewareMissingOrder, typeSymbol, typeSymbol.Name);
        }

        if (stageAttribute is not null && IsInboundAlwaysExecute(stageAttribute, symbols.MiddlewareStageType))
        {
            Report(context, DiagnosticDescriptors.InboundMiddlewareAlwaysExecuteIgnored, typeSymbol, typeSymbol.Name);
        }
    }

    private static void AnalyzeSerializationType(SymbolAnalysisContext context, INamedTypeSymbol typeSymbol, SymbolSet symbols)
    {
        AttributeData? serializePackable = typeSymbol.GetAttributes()
            .FirstOrDefault(a => IsSymbol(a.AttributeClass, symbols.SerializePackableAttribute));

        if (serializePackable is null)
        {
            return;
        }

        bool isExplicitLayout = IsExplicitSerializeLayout(serializePackable, symbols.SerializeLayoutType);
        bool isPacketBaseType = InheritsPacketBase(typeSymbol, symbols);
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

            bool hasIgnore = HasAttribute(member, symbols.SerializeIgnoreAttribute);
            int? headerOrder = GetSerializeOrder(member, symbols.SerializeHeaderAttribute);
            int? order = GetSerializeOrder(member, symbols.SerializeOrderAttribute);
            bool hasDynamic = HasAttribute(member, symbols.SerializeDynamicSizeAttribute);
            ITypeSymbol memberType = member is IPropertySymbol property ? property.Type : ((IFieldSymbol)member).Type;

            if (hasIgnore && order.HasValue)
            {
                Report(context, DiagnosticDescriptors.SerializeIgnoreConflictsWithOrder, member, member.Name);
            }

            if (headerOrder.HasValue && order.HasValue)
            {
                Report(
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
                    Report(context, DiagnosticDescriptors.NegativeSerializeOrder, member, member.Name, finalOrder.Value);
                }

                if (isPacketBaseType
                    && headerOrder.HasValue && headerOrder.Value == 0
                    && SymbolEqualityComparer.Default.Equals(member.ContainingType, typeSymbol))
                {
                    Report(
                        context,
                        DiagnosticDescriptors.ReservedPacketHeaderSlot,
                        member,
                        member.Name);
                }


            }
            else if (isExplicitLayout && !hasIgnore)
            {
                Report(context, DiagnosticDescriptors.ExplicitSerializationMemberMissingOrder, member, member.Name);
            }

            if (hasDynamic && IsFixedSizeSerializationType(memberType))
            {
                Report(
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
                Report(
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
                Report(
                    context,
                    DiagnosticDescriptors.UnusuallyLargeSerializeOrderGap,
                    currentMember,
                    currentMember.Name,
                    currentOrder,
                    previousOrder);
            }
        }
    }

    private static void AnalyzePacketType(
        SymbolAnalysisContext context,
        INamedTypeSymbol typeSymbol,
        SymbolSet symbols,
        ConcurrentDictionary<ushort, INamedTypeSymbol> globalPacketOpcodes)
    {
        INamedTypeSymbol? baseType = typeSymbol.BaseType;
        bool isPacketBaseSelfType = false;
        if (baseType is not null
            && baseType.IsGenericType
            && IsSymbol(baseType.ConstructedFrom, symbols.PacketBaseType))
        {
            ITypeSymbol selfTypeArgument = baseType.TypeArguments[0];
            if (!IsSymbol(selfTypeArgument, typeSymbol))
            {
                Location? location = typeSymbol.Locations.FirstOrDefault(static l => l.IsInSource);
                if (location is not null)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.PacketBaseSelfTypeMismatch,
                        location,
                        typeSymbol.Name,
                        selfTypeArgument.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
                }
            }
            else
            {
                isPacketBaseSelfType = true;
            }
        }

        foreach (INamedTypeSymbol implementedInterface in typeSymbol.AllInterfaces.OfType<INamedTypeSymbol>())
        {
            if (!implementedInterface.IsGenericType
                || !IsSymbol(implementedInterface.ConstructedFrom, symbols.PacketDeserializerType))
            {
                continue;
            }

            ITypeSymbol selfTypeArgument = implementedInterface.TypeArguments[0];
            if (!IsSymbol(selfTypeArgument, typeSymbol))
            {
                Location? location = typeSymbol.Locations.FirstOrDefault(static l => l.IsInSource);
                if (location is not null)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.PacketDeserializerSelfTypeMismatch,
                        location,
                        typeSymbol.Name,
                        selfTypeArgument.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)));
                }
            }
        }

        if (isPacketBaseSelfType)
        {
            AnalyzePacketBaseDeserializeContract(context, typeSymbol);

            if (HasPacketRegistrationAttribute(typeSymbol, symbols)
                && TryGetPacketStaticOpCode(typeSymbol, context.CancellationToken, out ushort staticOpCode, out Location? opCodeLocation))
            {
                INamedTypeSymbol existing = globalPacketOpcodes.GetOrAdd(staticOpCode, typeSymbol);
                if (!IsSymbol(existing, typeSymbol) && opCodeLocation is not null)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        DiagnosticDescriptors.DuplicatePacketStaticOpCode,
                        opCodeLocation,
                        typeSymbol.Name,
                        staticOpCode,
                        existing.Name));
                }
            }
        }

        AnalyzeFixedSizeSerializableDynamics(context, typeSymbol, symbols);
        AnalyzeDeserializeOverloads(context, typeSymbol, symbols);
    }

    private static bool HasPacketRegistrationAttribute(INamedTypeSymbol typeSymbol, SymbolSet symbols)
    {
        if (HasAttribute(typeSymbol, symbols.PacketAttribute))
        {
            return true;
        }

        foreach (AttributeData attr in typeSymbol.GetAttributes())
        {
            if (attr.AttributeClass?.Name is "Packet" or "PacketAttribute")
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryGetPacketStaticOpCode(
        INamedTypeSymbol typeSymbol,
        System.Threading.CancellationToken cancellationToken,
        out ushort staticOpCode,
        out Location? location)
    {
        staticOpCode = default;
        IPropertySymbol? prop = typeSymbol.GetMembers("StaticOpCode")
            .OfType<IPropertySymbol>()
            .FirstOrDefault(static p => p.IsStatic);

        location = prop?.Locations.FirstOrDefault(static l => l.IsInSource)
            ?? typeSymbol.Locations.FirstOrDefault(static l => l.IsInSource);

        if (prop is null)
        {
            return false;
        }

        foreach (SyntaxReference syntaxRef in prop.DeclaringSyntaxReferences)
        {
            if (syntaxRef.GetSyntax(cancellationToken) is not PropertyDeclarationSyntax propSyntax)
            {
                continue;
            }

            ExpressionSyntax? expr = propSyntax.ExpressionBody?.Expression ?? propSyntax.Initializer?.Value;
            if (expr is null && propSyntax.AccessorList is not null)
            {
                AccessorDeclarationSyntax? getter = propSyntax.AccessorList.Accessors
                    .FirstOrDefault(static a => a.Keyword.ValueText == "get");
                expr = getter?.ExpressionBody?.Expression
                    ?? getter?.Body?.Statements.OfType<ReturnStatementSyntax>().FirstOrDefault()?.Expression;
            }

            if (expr is not null && TryEvaluateStaticOpCodeExpression(expr, typeSymbol, out staticOpCode))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryEvaluateStaticOpCodeExpression(
        ExpressionSyntax expr,
        INamedTypeSymbol containingType,
        out ushort staticOpCode)
    {
        switch (expr)
        {
            case LiteralExpressionSyntax literal:
                return TryConvertConstantToUShort(literal.Token.Value, out staticOpCode);

            case ParenthesizedExpressionSyntax parenthesized:
                return TryEvaluateStaticOpCodeExpression(parenthesized.Expression, containingType, out staticOpCode);

            case CastExpressionSyntax cast:
                return TryEvaluateStaticOpCodeExpression(cast.Expression, containingType, out staticOpCode);

            case IdentifierNameSyntax id:
                for (INamedTypeSymbol? current = containingType; current is not null; current = current.BaseType)
                {
                    IFieldSymbol? constField = current.GetMembers(id.Identifier.ValueText)
                        .OfType<IFieldSymbol>()
                        .FirstOrDefault(static f => f.HasConstantValue);
                    if (constField is not null && TryConvertConstantToUShort(constField.ConstantValue, out staticOpCode))
                    {
                        return true;
                    }
                }
                break;

            default:
                break;
        }

        staticOpCode = default;
        return false;
    }

    private static bool TryConvertConstantToUShort(object? value, out ushort staticOpCode)
    {
        switch (value)
        {
            case ushort u:
                staticOpCode = u;
                return true;
            case int i and >= 0 and <= ushort.MaxValue:
                staticOpCode = (ushort)i;
                return true;
            case short s and >= 0:
                staticOpCode = (ushort)s;
                return true;
            case byte b:
                staticOpCode = b;
                return true;
            case uint ui and <= ushort.MaxValue:
                staticOpCode = (ushort)ui;
                return true;
            case long l and >= 0 and <= ushort.MaxValue:
                staticOpCode = (ushort)l;
                return true;
            case ulong ul and <= ushort.MaxValue:
                staticOpCode = (ushort)ul;
                return true;
            default:
                staticOpCode = default;
                return false;
        }
    }

    private static void AnalyzeFixedSizeSerializableDynamics(SymbolAnalysisContext context, INamedTypeSymbol typeSymbol, SymbolSet symbols)
    {
        if (!Implements(typeSymbol, symbols.FixedSizeSerializableType))
        {
            return;
        }

        foreach (ISymbol member in typeSymbol.GetMembers())
        {
            if (member is not IPropertySymbol and not IFieldSymbol
                || member.IsStatic
                || member.IsImplicitlyDeclared
                || member is IPropertySymbol { IsIndexer: true }
                || HasAttribute(member, symbols.SerializeIgnoreAttribute))
            {
                continue;
            }

            // Like the formatter generator, a private member is serialized only when it opts in with an attribute;
            // an unattributed private field (a cache, a lock) never reaches the wire.
            if (member.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal)
                && !HasAttribute(member, symbols.SerializeOrderAttribute)
                && !HasAttribute(member, symbols.SerializeHeaderAttribute)
                && !HasAttribute(member, symbols.SerializeDynamicSizeAttribute))
            {
                continue;
            }

            ITypeSymbol memberType = member is IPropertySymbol p ? p.Type : ((IFieldSymbol)member).Type;
            if (IsDynamicSizeType(memberType, symbols))
            {
                Report(
                    context,
                    DiagnosticDescriptors.FixedSizeSerializableHasDynamicMember,
                    member,
                    typeSymbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                    member.Name,
                    memberType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
            }
        }
    }

    private static void AnalyzeDeserializeOverloads(SymbolAnalysisContext context, INamedTypeSymbol typeSymbol, SymbolSet symbols)
    {
        // NALIX052 is a packet-shape rule. Skip utility/static helper types that
        // happen to expose Deserialize overloads (for example LiteSerializer).
        bool isPacketLikeType =
            InheritsPacketBase(typeSymbol, symbols)
            || Implements(typeSymbol, symbols.PacketInterface)
            || typeSymbol.AllInterfaces
                .OfType<INamedTypeSymbol>()
                .Any(interfaceSymbol =>
                    interfaceSymbol.IsGenericType
                    && IsSymbol(interfaceSymbol.ConstructedFrom, symbols.PacketDeserializerType));

        if (!isPacketLikeType)
        {
            return;
        }

        bool hasAnyDeserialize = false;
        bool hasReadOnlySpanDeserialize = false;

        foreach (IMethodSymbol method in EnumerateDeserializeMethods(typeSymbol))
        {
            if (!method.IsStatic
                || method.DeclaredAccessibility != Accessibility.Public)
            {
                continue;
            }

            hasAnyDeserialize = true;

            if (IsValidPacketDeserializeSignature(method, typeSymbol))
            {
                hasReadOnlySpanDeserialize = true;
                break;
            }
        }

        if (hasAnyDeserialize && !hasReadOnlySpanDeserialize)
        {
            Report(context, DiagnosticDescriptors.PacketDeserializeSpanOverloadMissing, typeSymbol, typeSymbol.Name);
        }
    }

    private static void AnalyzePacketBaseDeserializeContract(SymbolAnalysisContext context, INamedTypeSymbol typeSymbol)
    {
        ImmutableArray<IMethodSymbol> declaredSpanDeserializeMethods = [.. typeSymbol.GetMembers("Deserialize")
            .OfType<IMethodSymbol>()
            .Where(static method =>
                method.MethodKind == MethodKind.Ordinary
                && IsReadOnlySpanByteType(method.Parameters.FirstOrDefault()?.Type))];

        if (declaredSpanDeserializeMethods.Length > 0)
        {
            if (declaredSpanDeserializeMethods.Any(method => IsValidPacketDeserializeSignature(method, typeSymbol)))
            {
                return;
            }

            Report(context, DiagnosticDescriptors.PacketDeserializeSignatureInvalid, typeSymbol, typeSymbol.Name);
            return;
        }

        foreach (IMethodSymbol method in EnumerateDeserializeMethods(typeSymbol))
        {
            if (IsValidPacketDeserializeSignature(method, typeSymbol))
            {
                return;
            }
        }

        Report(context, DiagnosticDescriptors.PacketBaseMissingDeserializeMethod, typeSymbol, typeSymbol.Name);
    }

    private static bool IsValidPacketDeserializeSignature(IMethodSymbol method, INamedTypeSymbol containingType)
        => method.IsStatic
           && method.DeclaredAccessibility == Accessibility.Public
           && method.Parameters.Length == 1
           && IsReadOnlySpanByteType(method.Parameters[0].Type)
           && IsSymbol(method.ReturnType, containingType);

    private static IEnumerable<IMethodSymbol> EnumerateDeserializeMethods(INamedTypeSymbol typeSymbol)
    {
        for (INamedTypeSymbol? current = typeSymbol; current is not null; current = current.BaseType)
        {
            foreach (IMethodSymbol method in current.GetMembers("Deserialize")
                .OfType<IMethodSymbol>()
                .Where(static method => method.MethodKind == MethodKind.Ordinary))
            {
                yield return method;
            }
        }
    }

    private static bool IsReadOnlySpanByteType(ITypeSymbol? type)
        => type is INamedTypeSymbol parameterType
           && parameterType.OriginalDefinition.MetadataName == "ReadOnlySpan`1"
           && parameterType.OriginalDefinition.ContainingNamespace.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == "global::System"
           && parameterType.TypeArguments.Length == 1
           && parameterType.TypeArguments[0].SpecialType == SpecialType.System_Byte;

    private static bool IsDynamicSizeType(ITypeSymbol typeSymbol, SymbolSet symbols)
    {
        if (typeSymbol.SpecialType == SpecialType.System_String
            || typeSymbol is IArrayTypeSymbol
            || Implements(typeSymbol, symbols.PacketInterface))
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
            || Implements(typeSymbol, symbols.FixedSizeSerializableType))
        {
            return false;
        }

        return !typeSymbol.IsUnmanagedType;
    }
}
