// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Subscriptions;

/// <summary>
/// Receives incremental typed view transitions when a transaction commits.
/// </summary>
/// <typeparam name="TRow">The subscribed table row struct type.</typeparam>
/// <param name="lsn">The committed <see cref="LogSequenceNumber"/>.</param>
/// <param name="changes">The batch of view-relative transitions.</param>
public delegate void SubscriptionCallback<TRow>(LogSequenceNumber lsn, ReadOnlySpan<RowChange<TRow>> changes)
    where TRow : struct;
