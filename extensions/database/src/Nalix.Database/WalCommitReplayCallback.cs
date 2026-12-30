// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database;

/// <summary>
/// Receives committed WAL frames replayed in LSN order for replication, CDC streaming, or audit inspection.
/// </summary>
/// <param name="lsn">The committed log sequence number.</param>
/// <param name="timestampUnixMs">The UTC Unix commit timestamp in milliseconds.</param>
/// <param name="changeBatchPayload">The serialized <c>ChangeBatchFormat</c> payload bytes for this commit.</param>
public delegate void WalCommitReplayCallback(
    LogSequenceNumber lsn,
    long timestampUnixMs,
    ReadOnlySpan<byte> changeBatchPayload);
