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

    private static bool HasPartialDeclaration<TDeclaration>(INamedTypeSymbol namedType, CancellationToken cancellationToken)
        where TDeclaration : TypeDeclarationSyntax
    {
        ImmutableArray<SyntaxReference> references = namedType.DeclaringSyntaxReferences;
        for (int i = 0; i < references.Length; i++)
        {
            if (references[i].GetSyntax(cancellationToken) is TDeclaration typeSyntax &&
                typeSyntax.Modifiers.Any(SyntaxKind.PartialKeyword))
            {
                return true;
            }
        }

        return false;
    }
}
