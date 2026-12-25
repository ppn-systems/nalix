// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Microsoft.CodeAnalysis;

namespace Nalix.Analyzers.Generators.Internal;

/// <summary>
/// The rules about the wire form of a type that the formatter and the packet schema generators both apply.
/// </summary>
internal static class WireRules
{
    /// <summary>
    /// Gets whether the generated formatter writes a member of this type as its memory image, padding included,
    /// which is <c>Unsafe.SizeOf&lt;T&gt;()</c> bytes. <see cref="decimal"/> and <c>DateTimeOffset</c> have writers of
    /// their own, as <c>T?</c> and <c>[GenerateFormatter]</c> structs have.
    /// </summary>
    public static bool IsWrittenRaw(ITypeSymbol type)
        => type.TypeKind == TypeKind.Struct
        && type.IsUnmanagedType
        && type.OriginalDefinition.SpecialType is not (SpecialType.System_Nullable_T or SpecialType.System_Decimal)
        && !(type.Name == KnownNames.DateTimeOffsetName && type.ContainingNamespace?.ToDisplayString() == "System")
        && !HasGenerateFormatter(type);

    /// <summary>
    /// Gets whether the type carries <c>[GenerateFormatter]</c>.
    /// </summary>
    public static bool HasGenerateFormatter(ITypeSymbol type)
    {
        foreach (AttributeData attr in type.GetAttributes())
        {
            if (attr.AttributeClass?.Name == KnownNames.GenerateFormatterAttributeName)
            {
                return true;
            }
        }

        return false;
    }
}
