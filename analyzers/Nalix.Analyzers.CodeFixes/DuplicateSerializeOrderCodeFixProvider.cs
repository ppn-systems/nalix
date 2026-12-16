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

[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(DuplicateSerializeOrderCodeFixProvider)), Shared]
public sealed class DuplicateSerializeOrderCodeFixProvider : CodeFixProvider
{
    private const string Title = "Assign next available SerializeOrder";
    private const string EquivalenceKey = "Nalix.Serialization.SerializeOrder.ResolveDuplicate";

    public override ImmutableArray<string> FixableDiagnosticIds => ["NALIX014"];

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
                title: Title,
                createChangedDocument: cancellationToken => FixDuplicateSerializeOrderAsync(context.Document, member, cancellationToken),
                equivalenceKey: EquivalenceKey),
            diagnostic);
    }

    private static async Task<Document> FixDuplicateSerializeOrderAsync(Document document, MemberDeclarationSyntax member, CancellationToken cancellationToken)
        => await ReassignSerializeOrdersAsync(document, [member], keepFirstOfEachOrder: false, cancellationToken).ConfigureAwait(false) ?? document;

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

        return members.Count == 0
            ? null
            : await ReassignSerializeOrdersAsync(document, members, keepFirstOfEachOrder: true, fixAllContext.CancellationToken).ConfigureAwait(false);
    }

    // One allocator for every member, so a Fix All gives each member its own order. In a Fix All the first member
    // holding an order keeps it and only the members after it move, so the whole duplicate group is not renumbered.
    private static async Task<Document?> ReassignSerializeOrdersAsync(
        Document document,
        IReadOnlyList<MemberDeclarationSyntax> members,
        bool keepFirstOfEachOrder,
        CancellationToken cancellationToken)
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

            AttributeSyntax? orderAttribute = member.AttributeLists
                .SelectMany(static list => list.Attributes)
                .FirstOrDefault(attribute => SymbolEqualityComparer.Default.Equals(
                    semanticModel.GetSymbolInfo(attribute, cancellationToken).Symbol?.ContainingType,
                    serializeOrderAttribute));
            if (orderAttribute is null)
            {
                continue;
            }

            if (keepFirstOfEachOrder
                && GetDeclaredOrder(semanticModel, member, allocator, cancellationToken) is int currentOrder
                && allocator.TryKeep(typeSymbol, currentOrder))
            {
                continue;
            }

            editor.ReplaceNode(orderAttribute, orderAttribute.WithArgumentList(SerializeOrderAllocator.CreateArgumentList(allocator.Next(typeSymbol))));
            changed = true;
        }

        return changed ? editor.GetChangedDocument() : null;
    }

    private static int? GetDeclaredOrder(SemanticModel semanticModel, MemberDeclarationSyntax member, SerializeOrderAllocator allocator, CancellationToken cancellationToken)
    {
        ISymbol? symbol = member switch
        {
            PropertyDeclarationSyntax property => semanticModel.GetDeclaredSymbol(property, cancellationToken),
            FieldDeclarationSyntax field when field.Declaration.Variables.Count > 0 => semanticModel.GetDeclaredSymbol(field.Declaration.Variables[0], cancellationToken),
            _ => null
        };

        foreach (AttributeData attribute in symbol?.GetAttributes() ?? [])
        {
            if (allocator.TryGetOrder(attribute, out int order))
            {
                return order;
            }
        }

        return null;
    }
}
