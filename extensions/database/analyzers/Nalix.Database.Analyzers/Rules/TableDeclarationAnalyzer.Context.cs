// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Nalix.Database.Analyzers.Diagnostics;
using Nalix.Database.Analyzers.Internal;

namespace Nalix.Database.Analyzers.Rules;

public sealed partial class TableDeclarationAnalyzer
{
    private static void ReportReservedMemberNames(SymbolAnalysisContext context, INamedTypeSymbol namedType, Location typeLocation)
    {
        if (IsReservedTableMemberName(namedType.Name))
        {
            context.ReportDiagnostic(Diagnostic.Create(
                DatabaseDiagnosticDescriptors.ReservedTableMemberName,
                typeLocation,
                namedType.Name,
                namedType.Name));
        }

        ImmutableArray<ISymbol> members = namedType.GetMembers();
        for (int i = 0; i < members.Length; i++)
        {
            ISymbol member = members[i];
            if (member.IsImplicitlyDeclared ||
                member is not (IFieldSymbol or IPropertySymbol or IEventSymbol or INamedTypeSymbol) ||
                !IsReservedTableMemberName(member.Name) ||
                !IsDeclaredOutsideGeneratedCode(member))
            {
                continue;
            }

            context.ReportDiagnostic(Diagnostic.Create(
                DatabaseDiagnosticDescriptors.ReservedTableMemberName,
                member.Locations.Length > 0 ? member.Locations[0] : typeLocation,
                member.Name,
                namedType.Name));
        }
    }

    private static bool IsReservedTableMemberName(string name)
    {
        if (DatabaseKnownNames.GeneratedTableMemberNames.Contains(name))
        {
            return true;
        }

        foreach (string prefix in DatabaseKnownNames.GeneratedTableNestedTypePrefixes)
        {
            if (name.Length > prefix.Length && name.StartsWith(prefix, StringComparison.Ordinal))
            {
                bool allDigits = true;
                for (int i = prefix.Length; i < name.Length; i++)
                {
                    allDigits &= name[i] is >= '0' and <= '9';
                }

                if (allDigits)
                {
                    return true;
                }
            }
        }

        return false;
    }

    // The analyzer also sees the members the schema generator added (its *.g.cs output); only user-written ones count.
    private static bool IsDeclaredOutsideGeneratedCode(ISymbol member)
    {
        ImmutableArray<Location> locations = member.Locations;
        for (int i = 0; i < locations.Length; i++)
        {
            if (locations[i].IsInSource &&
                !(locations[i].SourceTree?.FilePath.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase) ?? false))
            {
                return true;
            }
        }

        return false;
    }

    private static bool CheckInvalidColumnDeclaration(
        SymbolAnalysisContext context,
        INamedTypeSymbol namedType,
        ISymbol member,
        Location typeLocation,
        INamedTypeSymbol? keyAttribute,
        INamedTypeSymbol? autoIncAttribute,
        INamedTypeSymbol? indexAttribute,
        INamedTypeSymbol? foreignKeyAttribute,
        INamedTypeSymbol? colDefaultAttribute)
    {
        if (member is not IFieldSymbol and not IPropertySymbol)
        {
            return false;
        }

        if (member is IFieldSymbol f && (f.IsConst || f.IsImplicitlyDeclared))
        {
            return false;
        }

        if (member is IPropertySymbol p && p.IsIndexer)
        {
            return false;
        }

        bool hasColumnAttr =
            (keyAttribute is not null && HasAttribute(member, keyAttribute)) ||
            (autoIncAttribute is not null && HasAttribute(member, autoIncAttribute)) ||
            (indexAttribute is not null && HasAttribute(member, indexAttribute)) ||
            (foreignKeyAttribute is not null && HasAttribute(member, foreignKeyAttribute)) ||
            (colDefaultAttribute is not null && HasAttribute(member, colDefaultAttribute));

        bool isInvalid = false;
        if (member.DeclaredAccessibility != Accessibility.Public || member.IsStatic)
        {
            isInvalid = hasColumnAttr;
        }
        else if (member is IFieldSymbol field)
        {
            isInvalid = field.IsReadOnly;
        }
        else if (member is IPropertySymbol prop)
        {
            if (prop.GetMethod is null || prop.GetMethod.DeclaredAccessibility != Accessibility.Public)
            {
                isInvalid = true;
            }
            else if (prop.SetMethod is null)
            {
                isInvalid = hasColumnAttr;
            }
            else if (prop.SetMethod.IsInitOnly || prop.SetMethod.DeclaredAccessibility != Accessibility.Public)
            {
                isInvalid = true;
            }
        }

        if (isInvalid)
        {
            Location loc = member.Locations.Length > 0 ? member.Locations[0] : typeLocation;
            context.ReportDiagnostic(Diagnostic.Create(
                DatabaseDiagnosticDescriptors.InvalidColumnDeclarationOrDefault,
                loc,
                member.Name,
                namedType.Name));
            return true;
        }

        return false;
    }

    private static void ValidateMemberColumnDefault(
        SymbolAnalysisContext context,
        INamedTypeSymbol namedType,
        ISymbol member,
        ITypeSymbol memberType,
        bool isNullable,
        INamedTypeSymbol colDefaultAttribute,
        Location typeLocation)
    {
        ITypeSymbol baseType = isNullable && memberType is INamedTypeSymbol nullableMember
            ? nullableMember.TypeArguments[0]
            : memberType;

        ImmutableArray<AttributeData> attrs = member.GetAttributes();
        for (int i = 0; i < attrs.Length; i++)
        {
            AttributeData attr = attrs[i];
            if (!SymbolEqualityComparer.Default.Equals(attr.AttributeClass, colDefaultAttribute))
            {
                continue;
            }

            object? val = attr.ConstructorArguments.Length > 0 ? attr.ConstructorArguments[0].Value : null;
            if (!IsCompatibleColumnDefault(val, baseType.SpecialType))
            {
                Location loc = attr.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken).GetLocation() ?? typeLocation;
                context.ReportDiagnostic(Diagnostic.Create(
                    DatabaseDiagnosticDescriptors.InvalidColumnDeclarationOrDefault,
                    loc,
                    member.Name,
                    namedType.Name));
            }
        }
    }

    private static bool IsCompatibleColumnDefault(object? val, SpecialType targetType)
    {
        if (val is null)
        {
            return false;
        }

        return targetType switch
        {
            SpecialType.System_Boolean => val is bool,
            SpecialType.System_Byte => TryToInt64(val, out long u8) && u8 >= byte.MinValue && u8 <= byte.MaxValue,
            SpecialType.System_SByte => TryToInt64(val, out long i8) && i8 >= sbyte.MinValue && i8 <= sbyte.MaxValue,
            SpecialType.System_Int16 => TryToInt64(val, out long i16) && i16 >= short.MinValue && i16 <= short.MaxValue,
            SpecialType.System_UInt16 => TryToInt64(val, out long u16) && u16 >= ushort.MinValue && u16 <= ushort.MaxValue,
            SpecialType.System_Int32 => TryToInt64(val, out long i32) && i32 >= int.MinValue && i32 <= int.MaxValue,
            SpecialType.System_UInt32 => TryToInt64(val, out long u32) && u32 >= uint.MinValue && u32 <= uint.MaxValue,
            SpecialType.System_Int64 => TryToInt64(val, out _),
            SpecialType.System_UInt64 => val is ulong || (TryToInt64(val, out long nonNeg) && nonNeg >= 0),
            SpecialType.System_Single => val is float or ulong || TryToInt64(val, out _) || (val is double d && !OverflowsSingle(d)),
            SpecialType.System_Double => val is float or double or ulong || TryToInt64(val, out _),
            SpecialType.System_Decimal => val is decimal or ulong || TryToInt64(val, out _),
            SpecialType.System_String => val is string,
            _ => false
        };
    }

    // A finite double outside float's range would be emitted as float.PositiveInfinity/NegativeInfinity;
    // explicit infinities and NaN stay valid.
    private static bool OverflowsSingle(double value)
        => !double.IsInfinity(value) && !double.IsNaN(value) && float.IsInfinity((float)value);

    private static bool TryToInt64(object val, out long result)
    {
        switch (val)
        {
            case byte u8:
                result = u8;
                return true;
            case sbyte i8:
                result = i8;
                return true;
            case short i16:
                result = i16;
                return true;
            case ushort u16:
                result = u16;
                return true;
            case int i32:
                result = i32;
                return true;
            case uint u32:
                result = u32;
                return true;
            case long i64:
                result = i64;
                return true;
            case ulong u64 when u64 <= long.MaxValue:
                result = (long)u64;
                return true;
            default:
                result = 0;
                return false;
        }
    }

    private static void AnalyzeMemberIndexes(
        SymbolAnalysisContext context,
        INamedTypeSymbol namedType,
        string tableName,
        ISymbol member,
        ITypeSymbol memberType,
        bool isComparableNonNull,
        INamedTypeSymbol indexAttribute,
        HashSet<string> indexNames,
        Location typeLocation)
    {
        ImmutableArray<AttributeData> memberAttrs = member.GetAttributes();
        for (int j = 0; j < memberAttrs.Length; j++)
        {
            AttributeData attr = memberAttrs[j];
            if (!SymbolEqualityComparer.Default.Equals(attr.AttributeClass, indexAttribute))
            {
                continue;
            }

            Location attrLocation = attr.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken).GetLocation() ?? typeLocation;
            if (attr.ConstructorArguments.Length > 0)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    DatabaseDiagnosticDescriptors.InvalidIndexDeclaration,
                    attrLocation,
                    namedType.Name,
                    "member-level [Index] attributes cannot specify column name arguments"));
                continue;
            }

            string idxName = ExtractIndexName(attr, tableName, member.Name);
            if (!indexNames.Add(idxName))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    DatabaseDiagnosticDescriptors.InvalidIndexDeclaration,
                    attrLocation,
                    namedType.Name,
                    $"duplicate index name '{idxName}'"));
            }

            if (!isComparableNonNull && HasOrderedNamedArgument(attr))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    DatabaseDiagnosticDescriptors.OrderedIndexRequiresComparableColumn,
                    attrLocation,
                    namedType.Name,
                    member.Name,
                    memberType.ToDisplayString()));
            }
        }
    }

    private static void AnalyzeTypeIndexes(
        SymbolAnalysisContext context,
        INamedTypeSymbol namedType,
        string tableName,
        INamedTypeSymbol indexAttribute,
        Dictionary<string, (ITypeSymbol Type, bool IsComparable)> columnByName,
        HashSet<string> indexNames,
        Location typeLocation)
    {
        ImmutableArray<AttributeData> typeAttrs = namedType.GetAttributes();
        for (int i = 0; i < typeAttrs.Length; i++)
        {
            AttributeData attr = typeAttrs[i];
            if (!SymbolEqualityComparer.Default.Equals(attr.AttributeClass, indexAttribute))
            {
                continue;
            }

            Location attrLocation = attr.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken).GetLocation() ?? typeLocation;
            if (attr.ConstructorArguments.Length == 0)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    DatabaseDiagnosticDescriptors.InvalidIndexDeclaration,
                    attrLocation,
                    namedType.Name,
                    "struct-level [Index] must specify at least one column name"));
                continue;
            }

            bool isOrdered = HasOrderedNamedArgument(attr);
            HashSet<string> seenCols = new(StringComparer.Ordinal);
            List<string> colNames = new(attr.ConstructorArguments.Length);
            bool hasDuplicate = false;

            for (int c = 0; c < attr.ConstructorArguments.Length; c++)
            {
                if (attr.ConstructorArguments[c].Value is not string targetMember)
                {
                    continue;
                }

                colNames.Add(targetMember);
                if (!seenCols.Add(targetMember))
                {
                    hasDuplicate = true;
                }

                if (!columnByName.TryGetValue(targetMember, out (ITypeSymbol Type, bool IsComparable) colInfo))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        DatabaseDiagnosticDescriptors.IndexTargetMemberNotFound,
                        attrLocation,
                        targetMember,
                        namedType.Name));
                }
                else if (isOrdered && !colInfo.IsComparable)
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        DatabaseDiagnosticDescriptors.OrderedIndexRequiresComparableColumn,
                        attrLocation,
                        namedType.Name,
                        targetMember,
                        colInfo.Type.ToDisplayString()));
                }
            }

            if (hasDuplicate)
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    DatabaseDiagnosticDescriptors.InvalidIndexDeclaration,
                    attrLocation,
                    namedType.Name,
                    "composite [Index] contains duplicate column names"));
            }

            if (colNames.Count > 0)
            {
                string idxName = ExtractIndexName(attr, tableName, string.Join("_", colNames));
                if (!indexNames.Add(idxName))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        DatabaseDiagnosticDescriptors.InvalidIndexDeclaration,
                        attrLocation,
                        namedType.Name,
                        $"duplicate index name '{idxName}'"));
                }
            }
        }
    }

    private static void AnalyzeMemberForeignKeys(
        SymbolAnalysisContext context,
        INamedTypeSymbol namedType,
        ISymbol member,
        ITypeSymbol memberType,
        bool isNullable,
        INamedTypeSymbol tableAttribute,
        INamedTypeSymbol keyAttribute,
        INamedTypeSymbol foreignKeyAttribute,
        Location typeLocation)
    {
        ITypeSymbol fkTargetCompareType = isNullable && memberType is INamedTypeSymbol nullableMember
            ? nullableMember.TypeArguments[0]
            : memberType;

        ImmutableArray<AttributeData> memberAttrs = member.GetAttributes();
        for (int j = 0; j < memberAttrs.Length; j++)
        {
            AttributeData fkAttr = memberAttrs[j];
            if (!SymbolEqualityComparer.Default.Equals(fkAttr.AttributeClass, foreignKeyAttribute))
            {
                continue;
            }

            bool validTarget = false;
            if (fkAttr.ConstructorArguments.Length > 0 &&
                fkAttr.ConstructorArguments[0].Value is INamedTypeSymbol principalType &&
                principalType.TypeKind == TypeKind.Struct &&
                HasAttribute(principalType, tableAttribute) &&
                TryGetSingleKeyType(principalType, keyAttribute, out ITypeSymbol? principalKeyType) &&
                SymbolEqualityComparer.Default.Equals(principalKeyType, fkTargetCompareType))
            {
                validTarget = true;
            }

            if (!validTarget)
            {
                Location fkLoc = fkAttr.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken).GetLocation() ?? typeLocation;
                context.ReportDiagnostic(Diagnostic.Create(
                    DatabaseDiagnosticDescriptors.InvalidForeignKeyTarget,
                    fkLoc,
                    namedType.Name,
                    member.Name,
                    memberType.ToDisplayString()));
            }
        }
    }

    private static string ExtractTableName(INamedTypeSymbol namedType, INamedTypeSymbol tableAttribute)
    {
        string tableName = namedType.Name;
        ImmutableArray<AttributeData> attrs = namedType.GetAttributes();
        for (int i = 0; i < attrs.Length; i++)
        {
            if (!SymbolEqualityComparer.Default.Equals(attrs[i].AttributeClass, tableAttribute))
            {
                continue;
            }

            if (attrs[i].ConstructorArguments.Length > 0 &&
                attrs[i].ConstructorArguments[0].Value is string ctorName &&
                !string.IsNullOrWhiteSpace(ctorName))
            {
                tableName = ctorName;
            }

            for (int n = 0; n < attrs[i].NamedArguments.Length; n++)
            {
                if (attrs[i].NamedArguments[n].Key == DatabaseKnownNames.ArgName &&
                    attrs[i].NamedArguments[n].Value.Value is string explicitName &&
                    !string.IsNullOrWhiteSpace(explicitName))
                {
                    tableName = explicitName;
                }
            }

            break;
        }

        return tableName;
    }

    private static string ExtractIndexName(AttributeData attr, string tableName, string joinedColNames)
    {
        for (int i = 0; i < attr.NamedArguments.Length; i++)
        {
            if (attr.NamedArguments[i].Key == DatabaseKnownNames.ArgName &&
                attr.NamedArguments[i].Value.Value is string explicitName &&
                !string.IsNullOrWhiteSpace(explicitName))
            {
                return explicitName;
            }
        }

        return $"{tableName}_{joinedColNames}_idx";
    }

    private static bool IsColumnMember(ISymbol member, out ITypeSymbol? memberType)
    {
        if (member.DeclaredAccessibility != Accessibility.Public || member.IsStatic)
        {
            memberType = null;
            return false;
        }

        if (member is IFieldSymbol field)
        {
            if (field.IsConst || field.IsImplicitlyDeclared)
            {
                memberType = null;
                return false;
            }

            memberType = field.Type;
            return true;
        }

        if (member is IPropertySymbol property)
        {
            if (property.IsIndexer || property.GetMethod is null || property.SetMethod is null)
            {
                memberType = null;
                return false;
            }

            memberType = property.Type;
            return true;
        }

        memberType = null;
        return false;
    }

    private static bool IsSupportedColumnType(
        ITypeSymbol type,
        INamedTypeSymbol? guidSymbol,
        INamedTypeSymbol? readOnlyMemoryOpen,
        INamedTypeSymbol? bytes32Symbol,
        INamedTypeSymbol? blobIdSymbol,
        out bool isComparable,
        out bool isAutoIncType,
        out bool isNullable)
    {
        isNullable = false;
        if (type is INamedTypeSymbol nullableType &&
            nullableType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T &&
            nullableType.TypeArguments.Length == 1)
        {
            isNullable = true;
            type = nullableType.TypeArguments[0];
        }

        switch (type.SpecialType)
        {
            case SpecialType.System_Boolean:
            case SpecialType.System_Byte:
            case SpecialType.System_SByte:
            case SpecialType.System_Int16:
            case SpecialType.System_UInt16:
            case SpecialType.System_Single:
            case SpecialType.System_Double:
            case SpecialType.System_Decimal:
                isComparable = true;
                isAutoIncType = false;
                return true;

            case SpecialType.System_String:
                isComparable = !isNullable;
                isAutoIncType = false;
                return !isNullable;

            case SpecialType.System_Int32:
            case SpecialType.System_UInt32:
            case SpecialType.System_Int64:
            case SpecialType.System_UInt64:
                isComparable = true;
                isAutoIncType = !isNullable;
                return true;

            default:
                break;
        }

        if (!isNullable &&
            type is IArrayTypeSymbol arrayType &&
            arrayType.Rank == 1 &&
            arrayType.ElementType.SpecialType == SpecialType.System_Byte)
        {
            isComparable = false;
            isAutoIncType = false;
            return true;
        }

        if (!isNullable &&
            readOnlyMemoryOpen is not null &&
            type is INamedTypeSymbol romType &&
            romType.IsGenericType &&
            romType.TypeArguments.Length == 1 &&
            romType.TypeArguments[0].SpecialType == SpecialType.System_Byte &&
            SymbolEqualityComparer.Default.Equals(romType.OriginalDefinition, readOnlyMemoryOpen))
        {
            isComparable = false;
            isAutoIncType = false;
            return true;
        }

        if (guidSymbol is not null && SymbolEqualityComparer.Default.Equals(type, guidSymbol))
        {
            isComparable = true;
            isAutoIncType = false;
            return true;
        }

        if (blobIdSymbol is not null && SymbolEqualityComparer.Default.Equals(type, blobIdSymbol))
        {
            isComparable = true;
            isAutoIncType = false;
            return true;
        }

        if (bytes32Symbol is not null && SymbolEqualityComparer.Default.Equals(type, bytes32Symbol))
        {
            isComparable = false;
            isAutoIncType = false;
            return true;
        }

        isComparable = false;
        isAutoIncType = false;
        return false;
    }

    private static void AnalyzeContextTableProperties(
        SymbolAnalysisContext context,
        INamedTypeSymbol namedType,
        INamedTypeSymbol dbTableOpen)
    {
        List<IMethodSymbol> customCtors = new();
        ImmutableArray<IMethodSymbol> ctors = namedType.InstanceConstructors;
        for (int i = 0; i < ctors.Length; i++)
        {
            IMethodSymbol ctor = ctors[i];
            if (!ctor.IsImplicitlyDeclared)
            {
                customCtors.Add(ctor);
            }
        }

        if (customCtors.Count == 0)
        {
            return;
        }

        List<(IPropertySymbol Property, Location Location)> getterOnlyAutoProps = new();
        ImmutableArray<ISymbol> members = namedType.GetMembers();
        for (int i = 0; i < members.Length; i++)
        {
            if (members[i] is not IPropertySymbol prop ||
                prop.DeclaredAccessibility != Accessibility.Public ||
                prop.IsStatic ||
                prop.IsIndexer ||
                prop.SetMethod is not null)
            {
                continue;
            }

            if (prop.Type is not INamedTypeSymbol propType ||
                !propType.IsGenericType ||
                propType.TypeArguments.Length != 2 ||
                !SymbolEqualityComparer.Default.Equals(propType.OriginalDefinition, dbTableOpen))
            {
                continue;
            }

            if (IsGetterOnlyAutoProperty(prop, context.CancellationToken))
            {
                Location propLocation = prop.Locations.Length > 0 ? prop.Locations[0] : Location.None;
                getterOnlyAutoProps.Add((prop, propLocation));
            }
        }

        if (getterOnlyAutoProps.Count == 0)
        {
            return;
        }

        HashSet<string> reportedProps = new(StringComparer.Ordinal);
        for (int i = 0; i < customCtors.Count; i++)
        {
            ImmutableArray<SyntaxReference> ctorRefs = customCtors[i].DeclaringSyntaxReferences;
            for (int r = 0; r < ctorRefs.Length; r++)
            {
                if (ctorRefs[r].GetSyntax(context.CancellationToken) is not ConstructorDeclarationSyntax ctorSyntax)
                {
                    continue;
                }

                if (ctorSyntax.Initializer?.Kind() == SyntaxKind.ThisConstructorInitializer)
                {
                    continue;
                }

                HashSet<string> assignedMembers = new(StringComparer.Ordinal);
                SyntaxNode? bodyRoot = (SyntaxNode?)ctorSyntax.Body ?? ctorSyntax.ExpressionBody;
                if (bodyRoot is not null)
                {
                    foreach (SyntaxNode node in bodyRoot.DescendantNodes())
                    {
                        if (node is AssignmentExpressionSyntax assignment)
                        {
                            if (assignment.Left is IdentifierNameSyntax id)
                            {
                                _ = assignedMembers.Add(id.Identifier.ValueText);
                            }
                            else if (assignment.Left is MemberAccessExpressionSyntax ma &&
                                     ma.Expression is ThisExpressionSyntax)
                            {
                                _ = assignedMembers.Add(ma.Name.Identifier.ValueText);
                            }
                        }
                    }
                }

                for (int p = 0; p < getterOnlyAutoProps.Count; p++)
                {
                    (IPropertySymbol prop, Location propLocation) = getterOnlyAutoProps[p];
                    if (!assignedMembers.Contains(prop.Name) && reportedProps.Add(prop.Name))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(
                            DatabaseDiagnosticDescriptors.UninitializedDatabaseTableProperty,
                            propLocation,
                            prop.Name,
                            namedType.Name));
                    }
                }
            }
        }
    }

    private static bool IsGetterOnlyAutoProperty(IPropertySymbol prop, CancellationToken cancellationToken)
    {
        ImmutableArray<SyntaxReference> propRefs = prop.DeclaringSyntaxReferences;
        for (int r = 0; r < propRefs.Length; r++)
        {
            if (propRefs[r].GetSyntax(cancellationToken) is PropertyDeclarationSyntax propSyntax &&
                propSyntax.ExpressionBody is null &&
                propSyntax.Initializer is null &&
                propSyntax.AccessorList is { } accessors)
            {
                for (int a = 0; a < accessors.Accessors.Count; a++)
                {
                    AccessorDeclarationSyntax acc = accessors.Accessors[a];
                    if (acc.IsKind(SyntaxKind.GetAccessorDeclaration) &&
                        acc.Body is null &&
                        acc.ExpressionBody is null)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool HasOrderedNamedArgument(AttributeData attr)
    {
        for (int i = 0; i < attr.NamedArguments.Length; i++)
        {
            if (attr.NamedArguments[i].Key == DatabaseKnownNames.ArgIsOrdered &&
                attr.NamedArguments[i].Value.Value is bool ordered)
            {
                return ordered;
            }
        }

        return false;
    }

    private static bool HasAttribute(ISymbol symbol, INamedTypeSymbol attributeSymbol)
    {
        ImmutableArray<AttributeData> attributes = symbol.GetAttributes();
        for (int i = 0; i < attributes.Length; i++)
        {
            if (SymbolEqualityComparer.Default.Equals(attributes[i].AttributeClass, attributeSymbol))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryGetSingleKeyType(
        INamedTypeSymbol principalType,
        INamedTypeSymbol keyAttribute,
        out ITypeSymbol? keyType)
    {
        keyType = null;
        int count = 0;
        ImmutableArray<ISymbol> members = principalType.GetMembers();
        for (int i = 0; i < members.Length; i++)
        {
            ISymbol member = members[i];
            if (!IsColumnMember(member, out ITypeSymbol? memberType) || memberType is null)
            {
                continue;
            }

            if (HasAttribute(member, keyAttribute))
            {
                keyType = memberType;
                count++;
            }
        }

        return count == 1 && keyType is not null;
    }

    private static bool InheritsFrom(INamedTypeSymbol type, INamedTypeSymbol? baseType)
    {
        if (baseType is null)
        {
            return false;
        }

        INamedTypeSymbol? current = type.BaseType;
        while (current is not null)
        {
            if (SymbolEqualityComparer.Default.Equals(current, baseType))
            {
                return true;
            }

            current = current.BaseType;
        }

        return false;
    }

    private static bool HasPartialClassDeclaration(INamedTypeSymbol namedType, CancellationToken cancellationToken)
    {
        ImmutableArray<SyntaxReference> references = namedType.DeclaringSyntaxReferences;
        for (int i = 0; i < references.Length; i++)
        {
            if (references[i].GetSyntax(cancellationToken) is ClassDeclarationSyntax classSyntax &&
                classSyntax.Modifiers.Any(SyntaxKind.PartialKeyword))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasPartialDeclaration(INamedTypeSymbol namedType, CancellationToken cancellationToken)
    {
        ImmutableArray<SyntaxReference> references = namedType.DeclaringSyntaxReferences;
        for (int i = 0; i < references.Length; i++)
        {
            if (references[i].GetSyntax(cancellationToken) is StructDeclarationSyntax structSyntax &&
                structSyntax.Modifiers.Any(SyntaxKind.PartialKeyword))
            {
                return true;
            }
        }

        return false;
    }
}
