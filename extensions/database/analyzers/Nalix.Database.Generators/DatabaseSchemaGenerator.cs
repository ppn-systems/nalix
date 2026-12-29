// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nalix.Database.Generators.Internal;

namespace Nalix.Database.Generators;

[Generator(LanguageNames.CSharp)]
public sealed class DatabaseSchemaGenerator : IIncrementalGenerator
{
    public readonly struct TableDeclarationModel : IEquatable<TableDeclarationModel>
    {
        public string NamespaceName { get; }
        public string TypeName { get; }
        public string TableName { get; }

        public TableDeclarationModel(string namespaceName, string typeName, string tableName)
        {
            this.NamespaceName = namespaceName;
            this.TypeName = typeName;
            this.TableName = tableName;
        }

        public bool Equals(TableDeclarationModel other)
            => this.NamespaceName == other.NamespaceName &&
               this.TypeName == other.TypeName &&
               this.TableName == other.TableName;

        public override bool Equals(object? obj) => obj is TableDeclarationModel other && this.Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = StringComparer.Ordinal.GetHashCode(this.NamespaceName);
                hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(this.TypeName);
                hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(this.TableName);
                return hash;
            }
        }
    }

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        IncrementalValuesProvider<TableDeclarationModel> tables = context.SyntaxProvider
            .ForAttributeWithMetadataName(
                GeneratorKnownNames.TableAttributeMetadataName,
                predicate: static (node, _) => node is StructDeclarationSyntax structSyntax &&
                                               structSyntax.Modifiers.Any(SyntaxKind.PartialKeyword),
                transform: static (ctx, _) => EXTRACT_MODEL(ctx))
            .Where(static model => !string.IsNullOrEmpty(model.TypeName));

        context.RegisterSourceOutput(tables.Collect(), static (spc, models) => EXECUTE(spc, models));
    }

    private static TableDeclarationModel EXTRACT_MODEL(GeneratorAttributeSyntaxContext context)
    {
        if (context.TargetSymbol is not INamedTypeSymbol symbol || symbol.TypeKind != TypeKind.Struct)
        {
            return default;
        }

        string ns = symbol.ContainingNamespace.IsGlobalNamespace
            ? string.Empty
            : symbol.ContainingNamespace.ToDisplayString();

        string tableName = symbol.Name;
        ImmutableArray<AttributeData> attrs = context.Attributes;
        if (!attrs.IsDefaultOrEmpty)
        {
            AttributeData tableAttr = attrs[0];
            if (tableAttr.ConstructorArguments.Length > 0 &&
                tableAttr.ConstructorArguments[0].Value is string ctorName &&
                !string.IsNullOrWhiteSpace(ctorName))
            {
                tableName = ctorName;
            }
            else
            {
                ImmutableArray<System.Collections.Generic.KeyValuePair<string, TypedConstant>> namedArgs = tableAttr.NamedArguments;
                for (int i = 0; i < namedArgs.Length; i++)
                {
                    if (namedArgs[i].Key == "Name" &&
                        namedArgs[i].Value.Value is string explicitName &&
                        !string.IsNullOrWhiteSpace(explicitName))
                    {
                        tableName = explicitName;
                        break;
                    }
                }
            }
        }

        return new TableDeclarationModel(ns, symbol.Name, tableName);
    }

    private static void EXECUTE(SourceProductionContext context, ImmutableArray<TableDeclarationModel> models)
    {
        if (models.IsDefaultOrEmpty)
        {
            return;
        }

        // Phase 1 will emit static row layouts and table accessors for each discovered partial struct.
    }
}
