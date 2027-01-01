// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Internal.Subscriptions;

internal interface ITableSubscriptionHub
{
    bool HasActiveSubscribers { get; }

    void StageRecord(LogSequenceNumber lsn, ChangeAction action, RowAddress address, int savedRowIndex);

    void CommitStaged();

    void DiscardStaged();

    /// <summary>Discards only what the transaction that would have committed as <paramref name="lsn"/> staged.</summary>
    void DiscardStaged(LogSequenceNumber lsn);

    void FlushCommitted();
}
