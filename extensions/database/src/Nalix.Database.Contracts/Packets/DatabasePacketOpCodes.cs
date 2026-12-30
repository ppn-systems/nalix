// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Contracts.Packets;

/// <summary>
/// Wire opcodes reserved for optional <c>Nalix.Database.Contracts</c> logical replication frames.
/// </summary>
public static class DatabasePacketOpCodes
{
    /// <summary>
    /// Streamed snapshot chunk packet (<see cref="ReplicationSnapshotChunk"/>).
    /// </summary>
    public const ushort ReplicationSnapshotChunk = 0xDB01;

    /// <summary>
    /// Atomic transaction change-set push packet (<see cref="ReplicationChangeSet"/>).
    /// </summary>
    public const ushort ReplicationChangeSet = 0xDB02;
}
