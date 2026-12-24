// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Runtime.CompilerServices;
using Nalix.Environment.Diagnostics;

namespace Nalix.Network.Internal.Metrics;

/// <summary>
/// The counters of one protocol. The protocol owns them; the connections a listener wired to it count here too.
/// </summary>
internal sealed class ProtocolStatistics
{
    private readonly ShardedCounter _received = new();
    private readonly ShardedCounter _sent = new();
    private readonly ShardedCounter _errors = new();

    /// <summary>Messages handed to the frame processor.</summary>
    public ulong Received => (ulong)_received.Sum();

    /// <summary>Messages sent.</summary>
    public long Sent => _sent.Sum();

    /// <summary>Errors.</summary>
    public ulong Errors => (ulong)_errors.Sum();

    /// <summary>Counts one received message.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void CountReceived() => _received.Increment();

    /// <summary>Counts one sent message.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void CountSent() => _sent.Increment();

    /// <summary>Counts one error.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void CountError() => _errors.Increment();
}
