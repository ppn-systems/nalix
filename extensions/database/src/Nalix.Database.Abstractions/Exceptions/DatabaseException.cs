// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Exceptions;

namespace Nalix.Database.Abstractions.Exceptions;

/// <summary>
/// Serves as the base exception type for all <c>Nalix.Database</c> domain errors.
/// </summary>
public abstract class DatabaseException : BaseException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="DatabaseException"/> class.
    /// </summary>
    protected DatabaseException()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DatabaseException"/> class with a specified error message.
    /// </summary>
    /// <param name="message">The message that describes the error.</param>
    protected DatabaseException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DatabaseException"/> class with a specified error message and inner exception.
    /// </summary>
    /// <param name="message">The message that describes the error.</param>
    /// <param name="innerException">The exception that is the cause of the current exception.</param>
    protected DatabaseException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
