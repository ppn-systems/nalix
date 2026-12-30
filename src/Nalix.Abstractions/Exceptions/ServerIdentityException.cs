// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;

namespace Nalix.Abstractions.Exceptions;

/// <summary>
/// The server did not prove that it holds the key the client expects: the pinned (or first-use) public key during a
/// handshake, or the session secret during a resume.
/// </summary>
/// <remarks>
/// Unlike any other <see cref="NetworkException"/> this is not a connection problem that a retry can solve. Someone may
/// be impersonating the server, or the server's key was replaced: stop and let the user decide instead of reconnecting.
/// </remarks>
public class ServerIdentityException : NetworkException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ServerIdentityException"/> class.
    /// </summary>
    public ServerIdentityException()
        : base("The server could not prove its identity.") { }

    /// <summary>
    /// Initializes a new instance of the <see cref="ServerIdentityException"/> class with a specified error message.
    /// </summary>
    /// <param name="message">The error message that explains the reason for the exception.</param>
    public ServerIdentityException(string message)
        : base(message) { }

    /// <summary>
    /// Initializes a new instance of the <see cref="ServerIdentityException"/> class with a specified error message and a reference to the inner exception that is the cause of this exception.
    /// </summary>
    /// <param name="message">The error message that explains the reason for the exception.</param>
    /// <param name="innerException">The exception that is the cause of this exception.</param>
    public ServerIdentityException(string message, Exception innerException)
        : base(message, innerException) { }
}
