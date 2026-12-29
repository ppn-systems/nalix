// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Exceptions;

/// <summary>
/// The exception that is thrown when on-disk WAL or snapshot data fails checksum or structural verification.
/// </summary>
public sealed class DatabaseCorruptionException : InvalidOperationException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="DatabaseCorruptionException"/> class.
    /// </summary>
    public DatabaseCorruptionException()
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DatabaseCorruptionException"/> class with a specified error message.
    /// </summary>
    /// <param name="message">The message that describes the corruption error.</param>
    public DatabaseCorruptionException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="DatabaseCorruptionException"/> class with a specified error message and inner exception.
    /// </summary>
    /// <param name="message">The message that describes the corruption error.</param>
    /// <param name="innerException">The exception that is the cause of the current exception.</param>
    public DatabaseCorruptionException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
