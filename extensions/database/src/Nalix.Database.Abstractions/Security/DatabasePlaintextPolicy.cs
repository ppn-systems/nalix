// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Abstractions.Security;

/// <summary>
/// Controls how encrypted database initialization handles an existing directory containing unencrypted files without a key vault.
/// </summary>
public enum DatabasePlaintextPolicy
{
    /// <summary>
    /// Fail-closed default: reject opening unencrypted files when encryption is enabled by throwing <see cref="Exceptions.DatabaseEncryptionException"/>.
    /// </summary>
    Reject = 0,

    /// <summary>
    /// Atomically encrypt existing plaintext database files in place and create the key vault during initialization.
    /// </summary>
    EncryptInPlace = 1
}
