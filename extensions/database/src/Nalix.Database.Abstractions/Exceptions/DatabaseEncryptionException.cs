// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Exceptions;

/// <summary>
/// The exception that is thrown when database encryption, key verification, or AEAD authentication fails.
/// </summary>
public sealed class DatabaseEncryptionException : DatabaseException
{
    /// <summary>
    /// Gets the structured <see cref="DatabaseEncryptionErrorCode"/> describing the failure reason.
    /// </summary>
    public DatabaseEncryptionErrorCode ErrorCode { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="DatabaseEncryptionException"/> class.
    /// </summary>
    public DatabaseEncryptionException()
        => this.ErrorCode = DatabaseEncryptionErrorCode.None;

    /// <summary>
    /// Initializes a new instance of the <see cref="DatabaseEncryptionException"/> class with a specified error message.
    /// </summary>
    /// <param name="message">The message that describes the encryption error.</param>
    public DatabaseEncryptionException(string message)
        : base(message)
        => this.ErrorCode = DatabaseEncryptionErrorCode.None;

    /// <summary>
    /// Initializes a new instance of the <see cref="DatabaseEncryptionException"/> class with a specified error message and inner exception.
    /// </summary>
    /// <param name="message">The message that describes the encryption error.</param>
    /// <param name="innerException">The exception that is the cause of the current exception.</param>
    public DatabaseEncryptionException(string message, Exception innerException)
        : base(message, innerException)
        => this.ErrorCode = DatabaseEncryptionErrorCode.None;

    /// <summary>
    /// Initializes a new instance of the <see cref="DatabaseEncryptionException"/> class with a specific <see cref="DatabaseEncryptionErrorCode"/> and message.
    /// </summary>
    /// <param name="errorCode">The structured encryption error code.</param>
    /// <param name="message">The message that describes the encryption error.</param>
    public DatabaseEncryptionException(DatabaseEncryptionErrorCode errorCode, string message)
        : base(message)
        => this.ErrorCode = errorCode;

    /// <summary>
    /// Initializes a new instance of the <see cref="DatabaseEncryptionException"/> class with a specific <see cref="DatabaseEncryptionErrorCode"/>, message, and inner exception.
    /// </summary>
    /// <param name="errorCode">The structured encryption error code.</param>
    /// <param name="message">The message that describes the encryption error.</param>
    /// <param name="innerException">The exception that is the cause of the current exception.</param>
    public DatabaseEncryptionException(DatabaseEncryptionErrorCode errorCode, string message, Exception innerException)
        : base(message, innerException)
        => this.ErrorCode = errorCode;
}
