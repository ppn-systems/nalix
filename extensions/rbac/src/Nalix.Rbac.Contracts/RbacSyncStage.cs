// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Rbac.Contracts;

/// <summary>
/// Defines the lifecycle stage of an <see cref="RbacSync"/> packet.
/// </summary>
public enum RbacSyncStage : byte
{
    /// <summary>
    /// Uninitialized or invalid stage.
    /// </summary>
    NONE = 0,

    /// <summary>
    /// Client requests its current effective RBAC roles and permissions from the server.
    /// </summary>
    QUERY = 1,

    /// <summary>
    /// Server returns or pushes the connection's effective RBAC snapshot.
    /// </summary>
    SNAPSHOT = 2
}
