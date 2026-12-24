// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Rbac.Contracts;

/// <summary>
/// Specifies how multiple required RBAC grants or roles are evaluated.
/// </summary>
public enum GrantMatch : byte
{
    /// <summary>
    /// Every declared grant or role must be satisfied.
    /// </summary>
    All = 0,

    /// <summary>
    /// At least one declared grant or role must be satisfied.
    /// </summary>
    Any = 1
}
