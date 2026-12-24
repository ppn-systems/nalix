// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Abstractions.Networking;

namespace Nalix.Network.Internal.Tcp;

/// <summary>
/// Represents the outcome of an inbound TCP accept operation.
/// </summary>
internal readonly struct AcceptResult
{
    /// <summary>
    /// Gets the accept operation result.
    /// </summary>
    public AcceptConnectionResult Result { get; }

    /// <summary>
    /// Gets the accepted connection when the operation succeeds; otherwise, <see langword="null"/>.
    /// </summary>
    public IConnection? Connection { get; }

    /// <summary>
    /// Gets what the accept call threw when <see cref="Result"/> is <see cref="AcceptConnectionResult.AcceptFailed"/>.
    /// </summary>
    public Exception? Error { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="AcceptResult"/> struct.
    /// </summary>
    /// <param name="result">The accept operation result.</param>
    /// <param name="connection">
    /// The accepted connection when <paramref name="result"/> is <see cref="AcceptConnectionResult.Accepted"/>;
    /// otherwise, <see langword="null"/>.
    /// </param>
    /// <param name="error">What the accept call threw, if it failed.</param>
    public AcceptResult(AcceptConnectionResult result, IConnection? connection, Exception? error = null)
    {
        this.Result = result;
        this.Connection = connection;
        this.Error = error;
    }
}
