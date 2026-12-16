// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Editing;

namespace Nalix.Analyzers.CodeFixes;

[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(SerializationConflictCodeFixProvider)), Shared]
public sealed class SerializationConflictCodeFixProvider : CodeFixProvider
{
    private const string Title = "Remove [SerializeOrder(...)]";
    private const string EquivalenceKey = "Nalix.Serialization.SerializeOrder.Remove";
    private const string SerializeOrderAttributeMetadataName = "Nalix.Abstractions.Serialization.SerializeOrderAttribute";

    public override ImmutableArray<string> FixableDiagnosticIds => ["NALIX015"];

    public override FixAllProvider GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        SyntaxNode? root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return;
        }

        Diagnostic diagnostic = context.Diagnostics[0];
        SyntaxNode? node = root.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true);
        MemberDeclarationSyntax? member = node.FirstAncestorOrSelf<PropertyDeclarationSyntax>();
        member ??= node.FirstAncestorOrSelf<FieldDeclarationSyntax>();
        if (member is null)
        {
            return;
        }

        context.RegisterCodeFix(
            CodeAction.Create(
                title: Title,
                createChangedDocument: cancellationToken => RemoveSerializeOrderAsync(context.Document, member, cancellationToken),
                equivalenceKey: EquivalenceKey),
            diagnostic);
    }

    private static async Task<Document> RemoveSerializeOrderAsync(Document document, MemberDeclarationSyntax member, CancellationToken cancellationToken)
    {
        DocumentEditor editor = await DocumentEditor.CreateAsync(document, cancellationToken).ConfigureAwait(false);
        INamedTypeSymbol? serializeOrderAttribute = editor.SemanticModel.Compilation.GetTypeByMetadataName(SerializeOrderAttributeMetadataName);
        if (serializeOrderAttribute is null)
        {
            return document;
        }

        // Match by the bound attribute type, so [SerializeOrderAttribute(...)], qualified and aliased spellings are
        // removed too, and an unrelated attribute that is only named SerializeOrder is kept.
        AttributeSyntax[] serializeOrders = [.. member.AttributeLists
            .SelectMany(static list => list.Attributes)
            .Where(attribute => SymbolEqualityComparer.Default.Equals(
                editor.SemanticModel.GetSymbolInfo(attribute, cancellationToken).Symbol?.ContainingType,
                serializeOrderAttribute))];

        MemberDeclarationSyntax updated = member.TrackNodes(serializeOrders);
        foreach (AttributeSyntax attribute in serializeOrders)
        {
            updated = AttributeRemover.Remove(updated, updated.GetCurrentNode(attribute)!);
        }

        editor.ReplaceNode(member, updated);
        return editor.GetChangedDocument();
    }
}
