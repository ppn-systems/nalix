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
        description: "Tables in Nalix.Database must be partial structs so source-generated row layouts stay zero-allocation and Native AOT compatible.");
}
