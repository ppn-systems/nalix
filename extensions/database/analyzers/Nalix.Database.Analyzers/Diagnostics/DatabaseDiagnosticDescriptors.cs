// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Microsoft.CodeAnalysis;

namespace Nalix.Database.Analyzers.Diagnostics;

internal static class DatabaseDiagnosticDescriptors
{
    private const string SchemaCategory = "Nalix.Database.Schema";

    internal static readonly DiagnosticDescriptor TableMustBePartialStruct = new(
        id: "NLXDB001",
        title: "Table type must be declared as a partial struct",
        messageFormat: "Type '{0}' annotated with [Table] must be declared as a partial struct",
        category: SchemaCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Tables in Nalix.Database must be partial structs so source-generated row layouts stay " +
            "zero-allocation and Native AOT compatible.");

    internal static readonly DiagnosticDescriptor TableMustHaveSingleKey = new(
        id: "NLXDB002",
        title: "Table struct must declare exactly one [Key] member",
        messageFormat: "Table '{0}' must declare exactly one public instance field or property annotated with [Key]",
        category: SchemaCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Every table in Nalix.Database requires a single primary key column annotated with [Key].");

    internal static readonly DiagnosticDescriptor UnsupportedColumnOrKeyType = new(
        id: "NLXDB003",
        title: "Unsupported table column or key type",
        messageFormat: "Member '{0}' on table '{1}' uses unsupported type '{2}'",
        category: SchemaCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Table columns must use supported primitive, Guid, string, byte[], ReadOnlyMemory<byte>, " +
            "BlobId, or Bytes32 types, and [Key] columns must be comparable.");

    internal static readonly DiagnosticDescriptor InvalidAutoIncrementTarget = new(
        id: "NLXDB004",
        title: "Invalid [AutoIncrement] target",
        messageFormat: "[AutoIncrement] on '{0}' is only valid on a [Key] member of type int, uint, long, or ulong",
        category: SchemaCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "[AutoIncrement] can only be applied to an integral [Key] column.");

    internal static readonly DiagnosticDescriptor IndexTargetMemberNotFound = new(
        id: "NLXDB005",
        title: "Index target member not found",
        messageFormat: "[Index(\"{0}\")] on table '{1}' does not match any public instance column member",
        category: SchemaCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Struct-level [Index] attributes must name an existing public instance field or property on the table.");

    internal static readonly DiagnosticDescriptor OrderedIndexRequiresComparableColumn = new(
        id: "NLXDB006",
        title: "Ordered index requires comparable column type",
        messageFormat: "[Index(IsOrdered = true)] on table '{0}' cannot target binary column '{1}' of type '{2}'",
        category: SchemaCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Ordered indexes require comparable column types and cannot target byte[], " +
            "ReadOnlyMemory<byte>, or Bytes32 columns.");

    internal static readonly DiagnosticDescriptor InvalidForeignKeyTarget = new(
        id: "NLXDB007",
        title: "Invalid [ForeignKey] target",
        messageFormat: "[ForeignKey] on '{0}.{1}' must reference a [Table] struct whose [Key] type matches '{2}'",
        category: SchemaCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Foreign key columns must reference a [Table] struct with a single [Key] column of the same type.");

    internal static readonly DiagnosticDescriptor InvalidDatabaseContextDeclaration = new(
        id: "NLXDB008",
        title: "Invalid [DatabaseContext] declaration",
        messageFormat: "Type '{0}' annotated with [DatabaseContext] must be a partial class inheriting from DatabaseContext",
        category: SchemaCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Database contexts annotated with [DatabaseContext] must be non-generic partial classes " +
            "deriving from Nalix.Database.DatabaseContext.");

    internal static readonly DiagnosticDescriptor UninitializedDatabaseTableProperty = new(
        id: "NLXDB009",
        title: "Uninitialized DatabaseTable property on [DatabaseContext]",
        messageFormat: "Property '{0}' on [DatabaseContext] '{1}' is a getter-only auto-property but '{1}' declares " +
            "a custom constructor that does not initialize it; use '=> this.Set<...>()' or assign 'this.{0} = this.Set<...>()' in the constructor",
        category: SchemaCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Getter-only DatabaseTable<TKey, TRow> auto-properties are auto-initialized only when the " +
            "[DatabaseContext] does not declare a custom constructor.");

    internal static readonly DiagnosticDescriptor InvalidColumnDeclarationOrDefault = new(
        id: "NLXDB011",
        title: "Invalid [Table] column declaration or [ColumnDefault] value",
        messageFormat: "Member '{0}' on table '{1}' is not a valid mutable public column or has an incompatible [ColumnDefault] value",
        category: SchemaCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Table columns must be public, non-static, mutable fields or properties, and [ColumnDefault] values " +
            "must match the column type and numeric range.");

    internal static readonly DiagnosticDescriptor InvalidIndexDeclaration = new(
        id: "NLXDB012",
        title: "Invalid [Index] declaration",
        messageFormat: "Invalid [Index] declaration on table '{0}': {1}",
        category: SchemaCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "[Index] attributes must have valid targets, no duplicate columns in composite indexes, and unique index names per table.");

    internal static readonly DiagnosticDescriptor ReservedTableMemberName = new(
        id: "NLXDB013",
        title: "Table member name conflicts with generated code",
        messageFormat: "'{0}' on table '{1}' conflicts with a member that Nalix.Database generates for [Table] structs; rename it",
        category: SchemaCategory,
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "The schema generator adds members such as Schema, TableName, GetKey, SetKey, Write, Read and " +
            "ReadCompatible to every [Table] struct, so the struct and its fields, properties, events and nested types " +
            "cannot use those names.");
}
