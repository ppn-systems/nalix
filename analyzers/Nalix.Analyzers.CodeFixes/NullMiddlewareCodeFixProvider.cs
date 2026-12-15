// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Immutable;
using System.Composition;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Editing;

namespace Nalix.Analyzers.CodeFixes;

[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(NullMiddlewareCodeFixProvider)), Shared]
public sealed class NullMiddlewareCodeFixProvider : CodeFixProvider
{
    private const string RemoveRegistrationTitle = "Remove null middleware registration";
    private const string RemoveRegistrationEquivalenceKey = "Nalix.Middleware.Null.RemoveStatement";

    public override ImmutableArray<string> FixableDiagnosticIds => ["NALIX056"];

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
        InvocationExpressionSyntax? invocation = node.FirstAncestorOrSelf<InvocationExpressionSyntax>();
        if (invocation?.Expression is not MemberAccessExpressionSyntax memberAccess)
        {
            return;
        }

        // The registration returns the options it was called on, so dropping the call keeps the rest of a fluent
        // chain (and whatever the result is assigned to). Only a bare "options.WithMiddleware(null);" statement has
        // nothing left worth keeping: the receiver alone is not a valid statement, so the statement goes.
        // (A throw expression is not allowed as an argument, so the null cannot be replaced by one.)
        context.RegisterCodeFix(
            CodeAction.Create(
                title: RemoveRegistrationTitle,
                createChangedDocument: cancellationToken => RemoveRegistrationAsync(context.Document, invocation, memberAccess.Expression, cancellationToken),
                equivalenceKey: RemoveRegistrationEquivalenceKey),
            diagnostic);
    }

    private static async Task<Document> RemoveRegistrationAsync(
        Document document,
        InvocationExpressionSyntax invocation,
        ExpressionSyntax receiver,
        CancellationToken cancellationToken)
    {
        DocumentEditor editor = await DocumentEditor.CreateAsync(document, cancellationToken).ConfigureAwait(false);
        if (invocation.Parent is ExpressionStatementSyntax statement && receiver is not InvocationExpressionSyntax)
        {
            editor.RemoveNode(statement);
        }
        else
        {
            editor.ReplaceNode(invocation, receiver.WithTriviaFrom(invocation));
        }

        return editor.GetChangedDocument();
    }
}
