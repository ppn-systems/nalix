// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Exceptions;

/// <summary>
/// Exception thrown when a persisted WAL frame or snapshot does not match the registered table schema fingerprint.
/// </summary>
public sealed class DatabaseSchemaMismatchException : DatabaseException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="DatabaseSchemaMismatchException"/> class.
    /// </summary>
    public DatabaseSchemaMismatchException()
        : base("Database schema mismatch.")
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DatabaseSchemaMismatchException"/> class with a specified error message.
    /// </summary>
    /// <param name="message">The error message.</param>
    public DatabaseSchemaMismatchException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DatabaseSchemaMismatchException"/> class with a specified error message and inner exception.
    /// </summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The inner exception.</param>
    public DatabaseSchemaMismatchException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
