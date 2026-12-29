// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Contracts.Messages;

/// <summary>
/// Defines the packet opcodes reserved for <c>Nalix.Database</c> command execution and logical replication.
/// </summary>
public static class DatabaseOpCodes
{
    /// <summary>Client request invoking a database command or procedure.</summary>
    public const ushort CommandBatch = 0xDB01;

    /// <summary>Server response reporting command completion, committed LSN, and optional payload.</summary>
    public const ushort CommandComplete = 0xDB02;

    /// <summary>Client request subscribing to a table or view replication stream.</summary>
    public const ushort ReplicationSubscribe = 0xDB03;

    /// <summary>Client request cancelling an active replication subscription.</summary>
    public const ushort ReplicationUnsubscribe = 0xDB04;

    /// <summary>Server stream chunk carrying initial table snapshot rows.</summary>
    public const ushort ReplicationSnapshotChunk = 0xDB05;

    /// <summary>Server push carrying an atomic committed transaction delta batch.</summary>
    public const ushort ReplicationChangeSet = 0xDB06;
}
