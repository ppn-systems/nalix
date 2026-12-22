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

[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(PacketOpcodeCodeFixProvider)), Shared]
public sealed class PacketOpcodeCodeFixProvider : CodeFixProvider
{
    private const string Title = "Add [PacketOpcode(...)]";
    private const string EquivalenceKey = "Nalix.PacketOpcode.Add";
    private const ushort FirstUserOpcode = 0x0100;

    public override ImmutableArray<string> FixableDiagnosticIds => ["NALIX002"];

    // The batch fixer computes each fix against the original document, so every handler would get the same opcode.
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
        MethodDeclarationSyntax? method = node.FirstAncestorOrSelf<MethodDeclarationSyntax>();
        if (method is null)
        {
            return;
        }

        context.RegisterCodeFix(
            CodeAction.Create(
                title: Title,
                createChangedDocument: cancellationToken => AddPacketOpcodeAsync(context.Document, method, cancellationToken),
                equivalenceKey: EquivalenceKey),
            diagnostic);
    }

    private static async Task<Document> AddPacketOpcodeAsync(Document document, MethodDeclarationSyntax method, CancellationToken cancellationToken)
        => await AddPacketOpcodesAsync(document, [method], cancellationToken).ConfigureAwait(false) ?? document;

    private static async Task<Document?> FixAllInDocumentAsync(FixAllContext fixAllContext, Document document, ImmutableArray<Diagnostic> diagnostics)
    {
        SyntaxNode? root = await document.GetSyntaxRootAsync(fixAllContext.CancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return null;
        }

        List<MethodDeclarationSyntax> methods = [.. diagnostics
            .Select(diagnostic => root.FindNode(diagnostic.Location.SourceSpan, getInnermostNodeForTie: true).FirstAncestorOrSelf<MethodDeclarationSyntax>())
            .OfType<MethodDeclarationSyntax>()
            .Distinct()
            .OrderBy(static method => method.SpanStart)];

        return methods.Count == 0
            ? null
            : await AddPacketOpcodesAsync(document, methods, fixAllContext.CancellationToken).ConfigureAwait(false);
    }

    // Every opcode handed out in this pass counts as used, so a Fix All gives each handler its own opcode.
    private static async Task<Document?> AddPacketOpcodesAsync(Document document, IReadOnlyList<MethodDeclarationSyntax> methods, CancellationToken cancellationToken)
    {
        SemanticModel? semanticModel = await document.GetSemanticModelAsync(cancellationToken).ConfigureAwait(false);
        if (semanticModel is null)
        {
            return null;
        }

        DocumentEditor editor = await DocumentEditor.CreateAsync(document, cancellationToken).ConfigureAwait(false);
        Dictionary<INamespaceSymbol, bool[]> usedByNamespace = new(SymbolEqualityComparer.Default);
        bool changed = false;
        foreach (MethodDeclarationSyntax method in methods)
        {
            if (semanticModel.GetDeclaredSymbol(method, cancellationToken) is not IMethodSymbol { ContainingType: INamedTypeSymbol controllerType })
            {
                continue;
            }

            INamespaceSymbol containingNamespace = controllerType.ContainingNamespace;
            if (!usedByNamespace.TryGetValue(containingNamespace, out bool[]? used))
            {
                used = CollectUsedOpcodes(controllerType);
                usedByNamespace.Add(containingNamespace, used);
            }

            ushort suggestedOpcode = NextFreeOpcode(used);
            used[suggestedOpcode] = true;
            string opcodeText = $"0x{suggestedOpcode:X4}";

            AttributeListSyntax attributeList = SyntaxFactory.AttributeList(
                SyntaxFactory.SingletonSeparatedList(
                    SyntaxFactory.Attribute(SyntaxFactory.IdentifierName("PacketOpcode"))
                        .WithArgumentList(
                            SyntaxFactory.AttributeArgumentList(
                                SyntaxFactory.SingletonSeparatedList(
                                    SyntaxFactory.AttributeArgument(
                                        SyntaxFactory.LiteralExpression(
                                            SyntaxKind.NumericLiteralExpression,
                                            SyntaxFactory.Literal(opcodeText, suggestedOpcode))))))));

            // AddAttribute keeps the method's leading trivia (its doc comment) above the new attribute.
            editor.AddAttribute(method, attributeList);
            changed = true;
        }

        return changed ? editor.GetChangedDocument() : null;
    }

    // Opcodes must be unique within a controller (NALIX001) and across the controllers of one namespace (NALIX036).
    // Reading them from symbols covers every partial part of a controller, wherever it is declared.
    private static bool[] CollectUsedOpcodes(INamedTypeSymbol controllerType)
    {
        bool[] used = new bool[ushort.MaxValue + 1];
        MarkUsedOpcodes(controllerType, used);

        Stack<INamedTypeSymbol> pending = new(controllerType.ContainingNamespace.GetTypeMembers());
        while (pending.Count > 0)
        {
            INamedTypeSymbol type = pending.Pop();
            foreach (INamedTypeSymbol nestedType in type.GetTypeMembers())
            {
                pending.Push(nestedType);
            }

            if (type.Locations.Any(static location => location.IsInSource)
                && type.GetAttributes().Any(static attribute => attribute.AttributeClass?.Name == "PacketHandlerAttribute"))
            {
                MarkUsedOpcodes(type, used);
            }
        }

        return used;
    }

    private static void MarkUsedOpcodes(INamedTypeSymbol type, bool[] used)
    {
        foreach (IMethodSymbol method in type.GetMembers().OfType<IMethodSymbol>())
        {
            foreach (AttributeData attribute in method.GetAttributes())
            {
                if (attribute.AttributeClass?.Name != "PacketOpcodeAttribute" || attribute.ConstructorArguments.Length != 1)
                {
                    continue;
                }

                switch (attribute.ConstructorArguments[0].Value)
                {
                    case ushort ushortValue:
                        used[ushortValue] = true;
                        break;
                    case int intValue when intValue is >= ushort.MinValue and <= ushort.MaxValue:
                        used[intValue] = true;
                        break;
                    default:
                        break;
                }
            }
        }
    }

    private static ushort NextFreeOpcode(bool[] used)
    {
        // 0x0000-0x00FF is reserved for the framework's own handlers (NALIX035), so suggest from the first user opcode.
        for (ushort candidate = FirstUserOpcode; candidate < ushort.MaxValue; candidate++)
        {
            if (!used[candidate])
            {
                return candidate;
            }
        }

        return ushort.MaxValue;
    }
}
