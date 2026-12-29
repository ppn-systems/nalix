// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Exceptions;

/// <summary>
/// The exception that is thrown when an insert or update violates a primary key or unique index constraint.
/// </summary>
public sealed class DuplicateKeyException : InvalidOperationException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="DuplicateKeyException"/> class.
    /// </summary>
    public DuplicateKeyException()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DuplicateKeyException"/> class with a specified error message.
    /// </summary>
    /// <param name="message">The message that describes the key violation.</param>
    public DuplicateKeyException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DuplicateKeyException"/> class with a specified error message and inner exception.
    /// </summary>
    /// <param name="message">The message that describes the key violation.</param>
    /// <param name="innerException">The exception that is the cause of the current exception.</param>
    public DuplicateKeyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
