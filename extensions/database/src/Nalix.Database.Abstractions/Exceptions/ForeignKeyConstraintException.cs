// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Exceptions;

/// <summary>
/// Exception thrown when an insert, update, or delete operation violates a declared foreign key constraint.
/// </summary>
public sealed class ForeignKeyConstraintException : DatabaseException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="ForeignKeyConstraintException"/> class.
    /// </summary>
    public ForeignKeyConstraintException()
        : base("Foreign key constraint violation.")
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ForeignKeyConstraintException"/> class with a specified error message.
    /// </summary>
    /// <param name="message">The error message.</param>
    public ForeignKeyConstraintException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ForeignKeyConstraintException"/> class with a specified error message and inner exception.
    /// </summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The inner exception.</param>
    public ForeignKeyConstraintException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
