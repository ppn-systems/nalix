// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Nalix.Analyzers.CodeFixes;

/// <summary>
/// Removes one attribute from a declaration without losing what was written above it.
/// </summary>
internal static class AttributeRemover
{
    /// <summary>
    /// Removes <paramref name="attribute"/> from <paramref name="declaration"/>. When it is the only attribute of its
    /// list, the whole list goes, and the trivia in front of it (a doc comment, a comment, a directive) moves to the
    /// token that follows, so a doc comment above the first attribute list stays on the declaration.
    /// </summary>
    public static TNode Remove<TNode>(TNode declaration, AttributeSyntax attribute)
        where TNode : SyntaxNode
    {
        if (attribute.Parent is not AttributeListSyntax list || !declaration.Contains(list))
        {
            return declaration;
        }

        if (list.Attributes.Count > 1)
        {
            return declaration.ReplaceNode(list, list.WithAttributes(list.Attributes.Remove(attribute)));
        }

        // An attribute list always precedes a modifier, a type or another list of the same declaration.
        SyntaxToken next = list.GetLastToken().GetNextToken();

        // The list's own indentation is dropped when the next token starts a new line, which brings its own.
        SyntaxTriviaList leading = list.GetLeadingTrivia();
        if (list.GetTrailingTrivia().Any(SyntaxKind.EndOfLineTrivia))
        {
            while (leading.Count > 0 && leading.Last().IsKind(SyntaxKind.WhitespaceTrivia))
            {
                leading = leading.RemoveAt(leading.Count - 1);
            }
        }

        SyntaxAnnotation listMarker = new();
        SyntaxAnnotation nextMarker = new();
        TNode annotated = declaration.ReplaceSyntax(
            nodes: [list],
            computeReplacementNode: (_, rewritten) => rewritten.WithAdditionalAnnotations(listMarker),
            tokens: [next],
            computeReplacementToken: (_, rewritten) => rewritten.WithAdditionalAnnotations(nextMarker),
            trivia: [],
            computeReplacementTrivia: static (_, rewritten) => rewritten);

        TNode removed = annotated.RemoveNode(annotated.GetAnnotatedNodes(listMarker).Single(), SyntaxRemoveOptions.KeepNoTrivia)!;
        SyntaxToken moved = removed.GetAnnotatedTokens(nextMarker).Single();
        return removed.ReplaceToken(moved, moved.WithLeadingTrivia(leading.AddRange(moved.LeadingTrivia)));
    }
}
