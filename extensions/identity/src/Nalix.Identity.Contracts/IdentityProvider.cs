// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Identity.Contracts;

/// <summary>
/// Identifies the external identity provider used to authenticate a connection.
/// </summary>
public enum IdentityProvider : byte
{
    /// <summary>
    /// No identity provider specified.
    /// </summary>
    NONE = 0,

    /// <summary>
    /// Google OpenID Connect (OIDC <c>id_token</c>).
    /// </summary>
    GOOGLE = 1,

    /// <summary>
    /// Microsoft Entra v2.0 OpenID Connect (OIDC <c>id_token</c>).
    /// </summary>
    MICROSOFT = 2,

    /// <summary>
    /// GitHub OAuth 2.0 Device Authorization Grant (RFC 8628).
    /// </summary>
    GITHUB = 3
}
