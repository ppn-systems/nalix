// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Threading;

namespace Nalix.Runtime.Internal;

/// <summary>
/// Maintains runtime-specific state for a connection, such as handshake status and directive throttling lock.
/// Pooled to avoid allocations.
/// </summary>
internal sealed class RuntimeConnectionState
{
    /// <summary>
    /// Gets or sets the handshake context state stored during the negotiation process.
    /// </summary>
    public object? HandshakeState;

    /// <summary>
    /// Gets or sets a value indicating whether a handshake has been successfully established.
    /// </summary>
    public bool HandshakeEstablished;

    /// <summary>
    /// Stores the last monotonic timestamp (ms) when a TIMEOUT directive was sent.
    /// </summary>
    public long InboundDirectiveTimeoutLastSentAtMs;

    /// <summary>
    /// Stores the last monotonic timestamp (ms) when a RATE_LIMITED directive was sent.
    /// Shared by rate-limit and concurrency middleware to avoid duplicate bursts.
    /// </summary>
    public long InboundDirectiveRateLimitedLastSentAtMs;

    /// <summary>
    /// Stores the last monotonic timestamp (ms) when an UNAUTHORIZED directive was sent.
    /// </summary>
    public long InboundDirectiveUnauthorizedLastSentAtMs;

    /// <summary>
    /// Stores the last monotonic timestamp (ms) when a control log entry was emitted.
    /// Prevents log flooding from repeated ERROR/FAIL/NOTICE packets.
    /// </summary>
    public long InboundControlLogLastSentAtMs;

    private int _sessionOwner;

    /// <summary>
    /// Gets who claimed the connection's session.
    /// </summary>
    public SessionOwner SessionOwner => (SessionOwner)Volatile.Read(ref _sessionOwner);

    /// <summary>
    /// Claims the connection's session. Exactly one claim wins, so a takeover and the close of the connection never
    /// both carry the session on.
    /// </summary>
    /// <param name="owner">The claim to make.</param>
    /// <returns><see langword="true"/> when this call made the claim.</returns>
    public bool TryClaimSession(SessionOwner owner)
        => Interlocked.CompareExchange(ref _sessionOwner, (int)owner, (int)SessionOwner.Connection) == (int)SessionOwner.Connection;

    /// <summary>
    /// Synchronization lock used to coordinate anti-spam directive send guards per connection.
    /// </summary>
    public Lock DirectiveGuardLock { get; } = new();
}

/// <summary>
/// Who carries a connection's session on.
/// </summary>
internal enum SessionOwner
{
    /// <summary>The connection itself; nothing claimed its session.</summary>
    Connection = 0,

    /// <summary>A resume moved the session to another connection: it is never saved for this one again.</summary>
    Moved = 1,

    /// <summary>The connection is closing and its final save carries the session on.</summary>
    Closing = 2,

    /// <summary>The connection closed without a final save: a stored copy is older than the connection was.</summary>
    Closed = 3,
}
