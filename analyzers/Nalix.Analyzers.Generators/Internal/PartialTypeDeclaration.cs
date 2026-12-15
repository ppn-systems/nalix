// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Microsoft.CodeAnalysis;

namespace Nalix.Analyzers.Generators.Internal;

/// <summary>
/// Builds the header that reopens an existing type as another partial declaration.
/// </summary>
internal static class PartialTypeDeclaration
{
    private static readonly SymbolDisplayFormat s_nameFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameOnly,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.EscapeKeywordIdentifiers);

    /// <summary>
    /// Gets the partial declaration header for <paramref name="type"/>, such as <c>partial record struct Outer&lt;T&gt;</c>.
    /// </summary>
    /// <param name="type">The type to reopen, typically a containing type of a generated member's owner.</param>
    /// <returns>
    /// The header with the type's own kind, since every part must be the same kind (CS0261), and its type parameter
    /// list, without which the header would declare a different, non-generic type.
    /// </returns>
    public static string GetOpener(INamedTypeSymbol type)
    {
        string keyword = type switch
        {
            { TypeKind: TypeKind.Struct, IsRecord: true } => "record struct",
            { TypeKind: TypeKind.Struct } => "struct",
            { TypeKind: TypeKind.Interface } => "interface",
            { IsRecord: true } => "record",
            _ => "class",
        };

        return $"partial {keyword} {type.ToDisplayString(s_nameFormat)}";
    }
}
