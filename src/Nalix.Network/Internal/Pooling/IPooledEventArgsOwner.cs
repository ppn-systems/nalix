// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Network.Connections;

namespace Nalix.Network.Internal.Pooling;

/// <summary>
/// Implemented by connections that keep a local pool of <see cref="ConnectionEventArgs"/>, so that disposing an
/// instance hands it back to the connection it belongs to.
/// </summary>
/// <remarks>
/// The counterpart of <see cref="IPooledConnectContextPool"/> for event arguments. Arguments whose connection does
/// not implement it go back to the shared pool.
/// </remarks>
internal interface IPooledEventArgsOwner
{
    /// <summary>
    /// Returns <paramref name="args"/> to the pool it came from. Called at most once per rental:
    /// <see cref="ConnectionEventArgs.Dispose"/> claims the return first.
    /// </summary>
    /// <param name="args">The event arguments to return.</param>
    void ReturnEventArgs(ConnectionEventArgs args);
}
