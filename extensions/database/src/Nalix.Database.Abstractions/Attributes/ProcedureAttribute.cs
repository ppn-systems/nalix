// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Attributes;

/// <summary>
/// Marks a method as an out-of-transaction procedure permitted to perform external I/O.
/// </summary>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
public sealed class ProcedureAttribute : Attribute
{
}
