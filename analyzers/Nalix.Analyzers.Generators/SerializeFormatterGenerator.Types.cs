// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Nalix.Analyzers.Generators;

public sealed partial class SerializeFormatterGenerator
{
    public readonly struct ClosedGenericRegistration : IEquatable<ClosedGenericRegistration>
    {
        public string FullTypeName { get; }
        public string FormatterConstructionExpr { get; }
        public bool IsClass { get; }

        public ClosedGenericRegistration(string fullTypeName, string formatterConstructionExpr, bool isClass)
        {
            this.FullTypeName = fullTypeName;
            this.FormatterConstructionExpr = formatterConstructionExpr;
            this.IsClass = isClass;
        }

        public bool Equals(ClosedGenericRegistration other)
            => this.FullTypeName == other.FullTypeName &&
               this.FormatterConstructionExpr == other.FormatterConstructionExpr &&
               this.IsClass == other.IsClass;

        public override bool Equals(object obj) => obj is ClosedGenericRegistration other && this.Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = (hash * 23) + (this.FullTypeName?.GetHashCode() ?? 0);
                hash = (hash * 23) + (this.FormatterConstructionExpr?.GetHashCode() ?? 0);
                hash = (hash * 23) + this.IsClass.GetHashCode();
                return hash;
            }
        }
    }

    public readonly struct SerializeFormatterModel : IEquatable<SerializeFormatterModel>
    {
        public string HintName { get; }
        public string SourceCode { get; }
        public string FullTypeName { get; }
        public string FormatterFullName { get; }
        public string FormatterName { get; }
        public bool IsClass { get; }
        public bool IsGeneric { get; }
        public string? GeneratedNamespace { get; }
        public Diagnostic? Diagnostic { get; }
        public ImmutableArray<string> EnumTypes { get; }
        public ImmutableArray<string> TupleArgs { get; }
        public ImmutableArray<string> ExtraCollectionElementTypes { get; }
        public ImmutableArray<string> DictionaryTypes { get; }
        public ImmutableArray<ClosedGenericRegistration> ClosedGenerics { get; }
        public ImmutableArray<string> NullableValueTypes { get; }

        public SerializeFormatterModel(
            string hintName,
            string sourceCode,
            string fullTypeName,
            string formatterFullName,
            string formatterName,
            bool isClass,
            bool isGeneric,
            string? generatedNamespace,
            Diagnostic? diagnostic,
            ImmutableArray<string> enumTypes,
            ImmutableArray<string> tupleArgs,
            ImmutableArray<string> extraCollectionElementTypes,
            ImmutableArray<string> dictionaryTypes,
            ImmutableArray<ClosedGenericRegistration> closedGenerics,
            ImmutableArray<string> nullableValueTypes)
        {
            this.HintName = hintName;
            this.SourceCode = sourceCode;
            this.FullTypeName = fullTypeName;
            this.FormatterFullName = formatterFullName;
            this.FormatterName = formatterName;
            this.IsClass = isClass;
            this.IsGeneric = isGeneric;
            this.GeneratedNamespace = generatedNamespace;
            this.Diagnostic = diagnostic;
            this.EnumTypes = enumTypes;
            this.TupleArgs = tupleArgs;
            this.ExtraCollectionElementTypes = extraCollectionElementTypes;
            this.DictionaryTypes = dictionaryTypes;
            this.ClosedGenerics = closedGenerics;
            this.NullableValueTypes = nullableValueTypes;
        }

        public bool Equals(SerializeFormatterModel other)
        {
            if (this.HintName != other.HintName ||
                this.SourceCode != other.SourceCode ||
                this.FullTypeName != other.FullTypeName ||
                this.FormatterFullName != other.FormatterFullName ||
                this.FormatterName != other.FormatterName ||
                this.IsClass != other.IsClass ||
                this.IsGeneric != other.IsGeneric ||
                this.GeneratedNamespace != other.GeneratedNamespace)
            {
                return false;
            }

            if (this.Diagnostic == null && other.Diagnostic != null)
            {
                return false;
            }

            if (this.Diagnostic != null && other.Diagnostic == null)
            {
                return false;
            }

            if (this.Diagnostic != null && other.Diagnostic != null && !this.Diagnostic.Equals(other.Diagnostic))
            {
                return false;
            }

            // NB: EnumTypes/TupleArgs may be default (uninitialized) when this model came from a
            // `return default` path. Accessing a default ImmutableArray throws NRE, which the
            // incremental generator surfaces as an IDE-wide crash. Compare through the null-safe helper.
            return Internal.ModelEquality.SequenceEqual(this.EnumTypes, other.EnumTypes)
                && Internal.ModelEquality.SequenceEqual(this.TupleArgs, other.TupleArgs)
                && Internal.ModelEquality.SequenceEqual(this.ExtraCollectionElementTypes, other.ExtraCollectionElementTypes)
                && Internal.ModelEquality.SequenceEqual(this.DictionaryTypes, other.DictionaryTypes)
                && Internal.ModelEquality.SequenceEqual(this.ClosedGenerics, other.ClosedGenerics)
                && Internal.ModelEquality.SequenceEqual(this.NullableValueTypes, other.NullableValueTypes);
        }

        public override bool Equals(object obj) => obj is SerializeFormatterModel other && this.Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = (hash * 23) + (this.HintName?.GetHashCode() ?? 0);
                hash = (hash * 23) + (this.FullTypeName?.GetHashCode() ?? 0);
                hash = (hash * 23) + (this.FormatterFullName?.GetHashCode() ?? 0);
                hash = (hash * 23) + this.IsClass.GetHashCode();
                hash = (hash * 23) + this.IsGeneric.GetHashCode();
                return hash;
            }
        }
    }
}
