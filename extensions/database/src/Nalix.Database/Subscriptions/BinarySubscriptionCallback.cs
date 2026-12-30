// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Subscriptions;

/// <summary>
/// Receives incremental wire-ready <c>ChangeBatchFormat</c> delta bytes when a transaction commits.
/// </summary>
/// <param name="lsn">The committed <see cref="LogSequenceNumber"/>.</param>
/// <param name="changeBatchPayload">The serialized <c>ChangeBatchFormat</c> delta entries for this view.</param>
public delegate void BinarySubscriptionCallback(LogSequenceNumber lsn, ReadOnlySpan<byte> changeBatchPayload);
