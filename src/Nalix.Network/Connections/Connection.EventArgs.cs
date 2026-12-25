// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Threading;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Framework.Memory.Objects;
using Nalix.Network.Internal;
using Nalix.Network.Internal.Pooling;

namespace Nalix.Network.Connections;

/// <summary>
/// Provides event data for connection-related events.
/// </summary>
/// <remarks>
/// This class is sealed to prevent derivation and ensure consistent behavior for connection event arguments.
/// </remarks>
public sealed class ConnectionEventArgs : EventArgs, IConnectionEventArgs, IPoolable, IPoolRentable
{
    #region Fields

    private IConnection? _connection;
    private int _returnedToPool;
    private IBufferLease? _lease;

    // Every message writes the fields above, and the pooled instances of unrelated connections are neighbours in
    // memory. The padding makes the object 88 bytes, so those fields of two instances never share a cache line.
#pragma warning disable CS0169, IDE0051 // Never read: it is there for its size.
    private readonly CacheLinePadding _padding;
#pragma warning restore CS0169, IDE0051

    #endregion Fields

    #region Properties

    /// <inheritdoc/>
    public IBufferLease? Lease => _lease;

    /// <inheritdoc />
    [AllowNull]
    public IConnection Connection
    {
        get
        {
            if (_connection is null)
            {
                Throw.ConnectionNotAvailable();
            }

            return _connection;
        }
    }

    /// <inheritdoc />
    public INetworkEndpoint NetworkEndpoint => this.Connection.NetworkEndpoint;

    #endregion Properties

    #region Constructors

    /// <summary>
    /// Initializes a new instance of the <see cref="ConnectionEventArgs"/> class with the specified connection.
    /// </summary>
    [DynamicDependency(nameof(_padding))] // The trimmer must keep the field, and with it the size of the object.
    public ConnectionEventArgs()
    {
    }

    #endregion Constructors

    #region APIs

    /// <inheritdoc />
    internal void Initialize(IConnection connection)
    {
        _lease?.Dispose();
        _lease = null;
        _connection = connection ?? throw new ArgumentNullException(nameof(connection), "Connection cannot be null when initializing ConnectionEventArgs");
    }

    /// <inheritdoc />
    internal void Initialize(IBufferLease lease, IConnection connection)
    {
        if (!ReferenceEquals(_lease, lease))
        {
            _lease?.Dispose();
        }

        _lease = lease ?? throw new ArgumentNullException(nameof(lease), "Buffer lease cannot be null when initializing ConnectionEventArgs with a buffer");
        _connection = connection ?? throw new ArgumentNullException(nameof(connection), "Connection cannot be null when initializing ConnectionEventArgs with a buffer");
    }

    /// <inheritdoc />
    public IBufferLease? ExchangeLease(IBufferLease? newLease)
    {
        IBufferLease? old = _lease;
        _lease = newLease;
        return old;
    }

    /// <inheritdoc />
    public void OnRent() => Volatile.Write(ref _returnedToPool, 0);

    /// <inheritdoc />
    public void ResetForPool()
    {
        _lease?.Dispose();

        _lease = null;
        _connection = null;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _returnedToPool, 1) != 0)
        {
            return;
        }

        IConnection? connection = _connection;

        // Local pool priority
        if (connection is IPooledEventArgsOwner owner)
        {
            owner.ReturnEventArgs(this);
            return;
        }

        // Rented for a connection that keeps no pool of its own. Arguments without a connection were never handed
        // out by a pool (or are already back in one), so there is nothing to return.
        if (connection is not null)
        {
            ObjectPoolManager.Shared.Return(this);
        }
    }

    #endregion APIs

    #region Nested Types

    [StructLayout(LayoutKind.Sequential, Size = 48)]
    private readonly struct CacheLinePadding;

    #endregion Nested Types
}
