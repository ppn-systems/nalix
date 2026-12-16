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
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Editing;

namespace Nalix.Analyzers.CodeFixes;

[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(PacketDeserializeCodeFixProvider)), Shared]
public sealed class PacketDeserializeCodeFixProvider : CodeFixProvider
{
    private const string Title = "Add Deserialize(ReadOnlySpan<byte>)";
    private const string EquivalenceKey = "Nalix.Packet.Deserialize.Add";

    public override ImmutableArray<string> FixableDiagnosticIds => ["NALIX012", "NALIX052"];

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
        TypeDeclarationSyntax? typeDeclaration = node.FirstAncestorOrSelf<TypeDeclarationSyntax>();
        if (typeDeclaration is null)
        {
            return;
        }

        TypeSyntax packetType = CreatePacketTypeSyntax(typeDeclaration);
        bool includeNewModifier = diagnostic.Id == "NALIX012";
        context.RegisterCodeFix(
            CodeAction.Create(
                title: Title,
                createChangedDocument: cancellationToken => AddDeserializeMethodAsync(context.Document, typeDeclaration, packetType, includeNewModifier, cancellationToken),
                equivalenceKey: EquivalenceKey),
            diagnostic);
    }

    private static async Task<Document> AddDeserializeMethodAsync(
        Document document,
        TypeDeclarationSyntax typeDeclaration,
        TypeSyntax packetType,
        bool includeNewModifier,
        CancellationToken cancellationToken)
    {
        DocumentEditor editor = await DocumentEditor.CreateAsync(document, cancellationToken).ConfigureAwait(false);

        MethodDeclarationSyntax method = SyntaxFactory.MethodDeclaration(
                packetType,
                SyntaxFactory.Identifier("Deserialize"))
            .AddModifiers(
                SyntaxFactory.Token(SyntaxKind.PublicKeyword),
                SyntaxFactory.Token(SyntaxKind.StaticKeyword))
            .AddParameterListParameters(
                SyntaxFactory.Parameter(SyntaxFactory.Identifier("buffer"))
                    .WithType(
                        SyntaxFactory.GenericName("ReadOnlySpan")
                            .WithTypeArgumentList(
                                SyntaxFactory.TypeArgumentList(
                                    SyntaxFactory.SingletonSeparatedList<TypeSyntax>(
                                        SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.ByteKeyword)))))))
            .WithExpressionBody(includeNewModifier
                ? SyntaxFactory.ArrowExpressionClause(
                    SyntaxFactory.InvocationExpression(
                            SyntaxFactory.MemberAccessExpression(
                                SyntaxKind.SimpleMemberAccessExpression,
                                SyntaxFactory.GenericName("PacketBase")
                                    .WithTypeArgumentList(
                                        SyntaxFactory.TypeArgumentList(
                                            SyntaxFactory.SingletonSeparatedList(packetType))),
                                SyntaxFactory.IdentifierName("Deserialize")))
                        .WithArgumentList(
                            SyntaxFactory.ArgumentList(
                                SyntaxFactory.SingletonSeparatedList(
                                    SyntaxFactory.Argument(SyntaxFactory.IdentifierName("buffer"))))))
                : SyntaxFactory.ArrowExpressionClause(
                    SyntaxFactory.ThrowExpression(
                        SyntaxFactory.ObjectCreationExpression(
                                SyntaxFactory.QualifiedName(
                                    SyntaxFactory.AliasQualifiedName(
                                        SyntaxFactory.IdentifierName(SyntaxFactory.Token(SyntaxKind.GlobalKeyword)),
                                        SyntaxFactory.IdentifierName("System")),
                                    SyntaxFactory.IdentifierName("NotImplementedException")))
                            .WithArgumentList(SyntaxFactory.ArgumentList()))))
            .WithSemicolonToken(SyntaxFactory.Token(SyntaxKind.SemicolonToken));

        if (includeNewModifier)
        {
            method = method.AddModifiers(SyntaxFactory.Token(SyntaxKind.NewKeyword));
        }

        editor.InsertMembers(typeDeclaration, typeDeclaration.Members.Count, [method]);
        return editor.GetChangedDocument();
    }

    /// <summary>
    /// Returns the packet type as it is written inside its own declaration: a generic packet needs its type
    /// parameters (<c>P&lt;T&gt;</c>), because the bare name <c>P</c> names no type there.
    /// </summary>
    private static TypeSyntax CreatePacketTypeSyntax(TypeDeclarationSyntax typeDeclaration)
    {
        TypeParameterListSyntax? typeParameters = typeDeclaration.TypeParameterList;
        if (typeParameters is null || typeParameters.Parameters.Count == 0)
        {
            return SyntaxFactory.IdentifierName(typeDeclaration.Identifier.ValueText);
        }

        return SyntaxFactory.GenericName(typeDeclaration.Identifier.ValueText)
            .WithTypeArgumentList(
                SyntaxFactory.TypeArgumentList(
                    SyntaxFactory.SeparatedList<TypeSyntax>(
                        typeParameters.Parameters.Select(static parameter => SyntaxFactory.IdentifierName(parameter.Identifier.ValueText)))));
    }
}
