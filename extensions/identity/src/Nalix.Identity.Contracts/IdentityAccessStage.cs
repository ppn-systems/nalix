// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Identity.Contracts;

/// <summary>
/// Defines the lifecycle stages of an <see cref="IdentityAccess"/> exchange.
/// </summary>
public enum IdentityAccessStage : byte
{
    /// <summary>
    /// Uninitialized stage.
    /// </summary>
    NONE = 0,

    /// <summary>
    /// Client submits an OIDC <c>id_token</c> JWT for Google or Microsoft and requests a permission level.
    /// </summary>
    TOKEN_REQUEST = 1,

    /// <summary>
    /// Client requests the server to start a GitHub OAuth Device Flow session for a permission level.
    /// </summary>
    DEVICE_START = 2,

    /// <summary>
    /// Server returns the public user verification code and verification URI for a Device Flow session.
    /// </summary>
    DEVICE_CHALLENGE = 3,

    /// <summary>
    /// Client polls the server to check whether the pending GitHub Device Flow authorization has completed.
    /// </summary>
    DEVICE_POLL = 4,

    /// <summary>
    /// Server informs the client that Device Flow authorization is still pending.
    /// </summary>
    DEVICE_PENDING = 5,

    /// <summary>
    /// Terminal authentication response carrying either the granted permission level and verified email or a failure reason.
    /// </summary>
    RESPONSE = 6
}
