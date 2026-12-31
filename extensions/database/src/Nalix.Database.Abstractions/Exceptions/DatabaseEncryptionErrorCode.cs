// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Exceptions;

/// <summary>
/// Categorizes encryption-at-rest failures raised by <see cref="DatabaseEncryptionException"/>.
/// </summary>
public enum DatabaseEncryptionErrorCode
{
    /// <summary>
    /// No specific encryption error code was supplied.
    /// </summary>
    None = 0,

    /// <summary>
    /// The supplied master key failed to unwrap or authenticate the database key vault.
    /// </summary>
    InvalidKey = 1,

    /// <summary>
    /// The target database storage is encrypted, but no encryption key was configured.
    /// </summary>
    KeyRequired = 2,

    /// <summary>
    /// Unencrypted database files exist without a key vault and the active policy rejects automatic migration.
    /// </summary>
    PlaintextMigrationRequired = 3,

    /// <summary>
    /// The encrypted vault or file header declares an unsupported format version.
    /// </summary>
    UnsupportedFormatVersion = 4,

    /// <summary>
    /// The database key vault (<c>db.vault</c>) is malformed, truncated, or missing alongside encrypted files.
    /// </summary>
    CorruptedVault = 5,

    /// <summary>
    /// An encrypted database file header is truncated, missing magic bytes, or contains invalid metadata.
    /// </summary>
    CorruptedFileHeader = 6,

    /// <summary>
    /// An encrypted file header or data page failed AEAD authentication tag verification.
    /// </summary>
    AuthenticationFailed = 7,

    /// <summary>
    /// The encryption configuration or master key material is invalid (for example, an all-zero key or non-AEAD suite).
    /// </summary>
    InvalidConfiguration = 8
}
