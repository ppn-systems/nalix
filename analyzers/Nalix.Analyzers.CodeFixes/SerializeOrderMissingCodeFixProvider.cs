// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;
using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Editing;

namespace Nalix.Analyzers.CodeFixes;

[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(SerializeOrderMissingCodeFixProvider)), Shared]
public sealed class SerializeOrderMissingCodeFixProvider : CodeFixProvider
{
    private const string AddIgnoreTitle = "Add [SerializeIgnore]";
    private const string AddIgnoreEquivalenceKey = "Nalix.Serialization.SerializeIgnore.Add";
    private const string AddOrderTitle = "Add [SerializeOrder(next)]";
    private const string AddOrderEquivalenceKey = "Nalix.Serialization.SerializeOrder.AddNext";

    public override ImmutableArray<string> FixableDiagnosticIds => ["NALIX013"];

    // The batch fixer computes each fix against the original document, so every member would get the same order.
    public override FixAllProvider GetFixAllProvider() => FixAllProvider.Create(FixAllInDocumentAsync);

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
                title: AddIgnoreTitle,
                createChangedDocument: cancellationToken => AddSerializeIgnoreAsync(context.Document, member, cancellationToken),
                equivalenceKey: AddIgnoreEquivalenceKey),
            diagnostic);

        context.RegisterCodeFix(
            CodeAction.Create(
                title: AddOrderTitle,
                createChangedDocument: cancellationToken => AddSerializeOrderAsync(context.Document, member, cancellationToken),
                equivalenceKey: AddOrderEquivalenceKey),
            diagnostic);
    }

    private static async Task<Document> AddSerializeIgnoreAsync(Document document, MemberDeclarationSyntax member, CancellationToken cancellationToken)
    {
        DocumentEditor editor = await DocumentEditor.CreateAsync(document, cancellationToken).ConfigureAwait(false);
        editor.ReplaceNode(member, AddAttributeList(member, CreateSerializeIgnoreAttributeList()));
        return editor.GetChangedDocument();
    }

    private static async Task<Document> AddSerializeOrderAsync(Document document, MemberDeclarationSyntax member, CancellationToken cancellationToken)
        => await AddSerializeOrdersAsync(document, [member], cancellationToken).ConfigureAwait(false) ?? document;

    private static async Task<Document?> FixAllInDocumentAsync(FixAllContext fixAllContext, Document document, ImmutableArray<Diagnostic> diagnostics)
    {
        SyntaxNode? root = await document.GetSyntaxRootAsync(fixAllContext.CancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return null;
        }

        List<MemberDeclarationSyntax> members = [.. diagnostics
            .Select(diagnostic => SerializeOrderAllocator.FindMember(root, diagnostic))
            .OfType<MemberDeclarationSyntax>()
            .Distinct()
            .OrderBy(static member => member.SpanStart)];

        if (members.Count == 0)
        {
            return null;
        }

        if (fixAllContext.CodeActionEquivalenceKey == AddIgnoreEquivalenceKey)
        {
            DocumentEditor editor = await DocumentEditor.CreateAsync(document, fixAllContext.CancellationToken).ConfigureAwait(false);
            foreach (MemberDeclarationSyntax member in members)
            {
                editor.ReplaceNode(member, AddAttributeList(member, CreateSerializeIgnoreAttributeList()));
            }

            return editor.GetChangedDocument();
        }

        return await AddSerializeOrdersAsync(document, members, fixAllContext.CancellationToken).ConfigureAwait(false);
    }

    // One allocator for every member, so a Fix All gives each member its own order.
    private static async Task<Document?> AddSerializeOrdersAsync(Document document, IReadOnlyList<MemberDeclarationSyntax> members, CancellationToken cancellationToken)
    {
        SemanticModel? semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        INamedTypeSymbol? serializeOrderAttribute = semanticModel?.Compilation.GetTypeByMetadataName(SerializeOrderAllocator.SerializeOrderAttributeMetadataName);
        if (semanticModel is null || serializeOrderAttribute is null)
        {
            return null;
        }

        SerializeOrderAllocator allocator = new(serializeOrderAttribute, semanticModel.Compilation);
        DocumentEditor editor = await DocumentEditor.CreateAsync(document, cancellationToken).ConfigureAwait(false);
        bool changed = false;
        foreach (MemberDeclarationSyntax member in members)
        {
            TypeDeclarationSyntax? containingType = member.FirstAncestorOrSelf<TypeDeclarationSyntax>();
            if (containingType is null || semanticModel.GetDeclaredSymbol(containingType, cancellationToken) is not INamedTypeSymbol typeSymbol)
            {
                continue;
            }

            AttributeListSyntax attributeList = SyntaxFactory.AttributeList(
                SyntaxFactory.SingletonSeparatedList(
                    SyntaxFactory.Attribute(SyntaxFactory.IdentifierName("SerializeOrder"))
                        .WithArgumentList(SerializeOrderAllocator.CreateArgumentList(allocator.Next(typeSymbol)))));

            editor.ReplaceNode(member, AddAttributeList(member, attributeList));
            changed = true;
        }

        return changed ? editor.GetChangedDocument() : null;
    }

    private static AttributeListSyntax CreateSerializeIgnoreAttributeList()
        => SyntaxFactory.AttributeList(
            SyntaxFactory.SingletonSeparatedList(
                SyntaxFactory.Attribute(SyntaxFactory.IdentifierName("SerializeIgnore"))));

    private static MemberDeclarationSyntax AddAttributeList(MemberDeclarationSyntax member, AttributeListSyntax attributeList)
        => member switch
        {
            PropertyDeclarationSyntax property => property.AddAttributeLists(attributeList),
            FieldDeclarationSyntax field => field.AddAttributeLists(attributeList),
            _ => member
        };
}
