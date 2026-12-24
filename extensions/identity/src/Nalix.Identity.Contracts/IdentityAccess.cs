// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Security;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;

namespace Nalix.Identity.Contracts;

/// <summary>
/// Represents a packet used to authenticate an external OIDC or OAuth device identity and grant a connection permission level.
/// </summary>
[Packet]
[ExcludeFromCodeCoverage]
[GenerateFormatterAttribute]
[SerializePackable(SerializeLayout.Explicit)]
[DebuggerDisplay("IDENTITY_ACCESS Stage={Stage}, Provider={Provider}, Level={AccessLevel}, Reason={Reason}")]
public sealed partial class IdentityAccess : PacketBase<IdentityAccess>, IPacketValidatable, IPacketStaticOpcode
{
    /// <summary>
    /// Maximum allowed length for a submitted OIDC <c>id_token</c> string.
    /// </summary>
    public const int MaxTokenLength = 8192;

    /// <summary>
    /// Maximum allowed length for a Device Flow user verification code.
    /// </summary>
    public const int MaxCodeLength = 64;

    /// <summary>
    /// Maximum allowed length for a verification URI or verified email address.
    /// </summary>
    public const int MaxUriOrEmailLength = 512;

    /// <inheritdoc/>
    public static ushort StaticOpCode => (ushort)ProtocolOpCode.IDENTITY_ACCESS;

    /// <summary>
    /// Gets or sets the identity access lifecycle stage.
    /// </summary>
    [SerializeOrder(0)]
    public IdentityAccessStage Stage { get; set; }

    /// <summary>
    /// Gets or sets the external identity provider.
    /// </summary>
    [SerializeOrder(1)]
    public IdentityProvider Provider { get; set; }

    /// <summary>
    /// Gets or sets the protocol reason returned by the server.
    /// </summary>
    [SerializeOrder(2)]
    public ProtocolReason Reason { get; set; }

    /// <summary>
    /// Gets or sets the requested or granted permission level.
    /// </summary>
    [SerializeOrder(3)]
    public PermissionLevel AccessLevel { get; set; }

    /// <summary>
    /// Gets or sets the polling interval in seconds for Device Flow challenges and pending replies.
    /// </summary>
    [SerializeOrder(4)]
    public ushort IntervalSeconds { get; set; }

    /// <summary>
    /// Gets or sets the expiration window in seconds for a Device Flow challenge.
    /// </summary>
    [SerializeOrder(5)]
    public ushort ExpiresInSeconds { get; set; }

    /// <summary>
    /// Gets or sets the OIDC <c>id_token</c> (in <see cref="IdentityAccessStage.TOKEN_REQUEST"/>) or the public Device Flow user code (in <see cref="IdentityAccessStage.DEVICE_CHALLENGE"/>).
    /// </summary>
    [SerializeOrder(6)]
    public string TokenOrCode { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the verification URI (in <see cref="IdentityAccessStage.DEVICE_CHALLENGE"/>) or the verified email address (in <see cref="IdentityAccessStage.RESPONSE"/>).
    /// </summary>
    [SerializeOrder(7)]
    public string UriOrEmail { get; set; } = string.Empty;

    /// <summary>
    /// Initializes a new instance of the <see cref="IdentityAccess"/> class.
    /// </summary>
    public IdentityAccess() => this.ResetForPool();

    /// <summary>
    /// Initializes the packet for an OIDC <c>id_token</c> authentication request.
    /// </summary>
    /// <param name="provider">The OIDC provider (<see cref="IdentityProvider.GOOGLE"/>, <see cref="IdentityProvider.MICROSOFT"/>, <see cref="IdentityProvider.APPLE"/>, or <see cref="IdentityProvider.CUSTOM_OIDC"/>).</param>
    /// <param name="requestedLevel">The permission level requested by the client.</param>
    /// <param name="idToken">The raw OIDC <c>id_token</c> JWT.</param>
    public void InitializeTokenRequest(IdentityProvider provider, PermissionLevel requestedLevel, string idToken)
    {
        ArgumentNullException.ThrowIfNull(idToken);

        this.Priority = PacketPriority.URGENT;
        this.Flags = PacketFlags.SYSTEM;
        this.Stage = IdentityAccessStage.TOKEN_REQUEST;
        this.Provider = provider;
        this.Reason = ProtocolReason.NONE;
        this.AccessLevel = requestedLevel;
        this.IntervalSeconds = 0;
        this.ExpiresInSeconds = 0;
        this.TokenOrCode = idToken;
        this.UriOrEmail = string.Empty;
    }

    /// <summary>
    /// Initializes the packet to start a server-driven Device Flow session.
    /// </summary>
    /// <param name="provider">The Device Flow provider (<see cref="IdentityProvider.GITHUB"/>).</param>
    /// <param name="requestedLevel">The permission level requested by the client.</param>
    public void InitializeDeviceStart(IdentityProvider provider, PermissionLevel requestedLevel)
    {
        this.Priority = PacketPriority.URGENT;
        this.Flags = PacketFlags.SYSTEM;
        this.Stage = IdentityAccessStage.DEVICE_START;
        this.Provider = provider;
        this.Reason = ProtocolReason.NONE;
        this.AccessLevel = requestedLevel;
        this.IntervalSeconds = 0;
        this.ExpiresInSeconds = 0;
        this.TokenOrCode = string.Empty;
        this.UriOrEmail = string.Empty;
    }

    /// <summary>
    /// Initializes the packet as a server Device Flow challenge containing the user code and verification URI.
    /// </summary>
    /// <param name="provider">The Device Flow provider.</param>
    /// <param name="userCode">The public user code to enter at the verification URI.</param>
    /// <param name="verificationUri">The verification URI.</param>
    /// <param name="intervalSeconds">The minimum polling interval in seconds.</param>
    /// <param name="expiresInSeconds">The remaining lifetime of the device challenge in seconds.</param>
    public void InitializeDeviceChallenge(
        IdentityProvider provider,
        string userCode,
        string verificationUri,
        ushort intervalSeconds,
        ushort expiresInSeconds)
    {
        ArgumentNullException.ThrowIfNull(userCode);
        ArgumentNullException.ThrowIfNull(verificationUri);

        this.Priority = PacketPriority.URGENT;
        this.Flags = PacketFlags.SYSTEM;
        this.Stage = IdentityAccessStage.DEVICE_CHALLENGE;
        this.Provider = provider;
        this.Reason = ProtocolReason.NONE;
        this.AccessLevel = PermissionLevel.NONE;
        this.IntervalSeconds = intervalSeconds;
        this.ExpiresInSeconds = expiresInSeconds;
        this.TokenOrCode = userCode;
        this.UriOrEmail = verificationUri;
    }

    /// <summary>
    /// Initializes the packet to poll an active Device Flow session on the current connection.
    /// </summary>
    /// <param name="provider">The Device Flow provider.</param>
    public void InitializeDevicePoll(IdentityProvider provider)
    {
        this.Priority = PacketPriority.URGENT;
        this.Flags = PacketFlags.SYSTEM;
        this.Stage = IdentityAccessStage.DEVICE_POLL;
        this.Provider = provider;
        this.Reason = ProtocolReason.NONE;
        this.AccessLevel = PermissionLevel.NONE;
        this.IntervalSeconds = 0;
        this.ExpiresInSeconds = 0;
        this.TokenOrCode = string.Empty;
        this.UriOrEmail = string.Empty;
    }

    /// <summary>
    /// Initializes the packet to indicate that Device Flow authorization is still pending.
    /// </summary>
    /// <param name="provider">The Device Flow provider.</param>
    /// <param name="intervalSeconds">The required minimum polling interval in seconds.</param>
    public void InitializeDevicePending(IdentityProvider provider, ushort intervalSeconds)
    {
        this.Priority = PacketPriority.URGENT;
        this.Flags = PacketFlags.SYSTEM;
        this.Stage = IdentityAccessStage.DEVICE_PENDING;
        this.Provider = provider;
        this.Reason = ProtocolReason.NONE;
        this.AccessLevel = PermissionLevel.NONE;
        this.IntervalSeconds = intervalSeconds;
        this.ExpiresInSeconds = 0;
        this.TokenOrCode = string.Empty;
        this.UriOrEmail = string.Empty;
    }

    /// <summary>
    /// Initializes the packet as a terminal authentication response.
    /// </summary>
    /// <param name="provider">The identity provider.</param>
    /// <param name="reason">The failure reason, or <see cref="ProtocolReason.NONE"/> on success.</param>
    /// <param name="grantedLevel">The permission level granted on success.</param>
    /// <param name="verifiedEmail">The verified email address on success.</param>
    public void InitializeResponse(
        IdentityProvider provider,
        ProtocolReason reason,
        PermissionLevel grantedLevel = PermissionLevel.NONE,
        string verifiedEmail = "")
    {
        ArgumentNullException.ThrowIfNull(verifiedEmail);

        this.Priority = PacketPriority.URGENT;
        this.Flags = PacketFlags.SYSTEM;
        this.Stage = IdentityAccessStage.RESPONSE;
        this.Provider = provider;
        this.Reason = reason;
        this.AccessLevel = grantedLevel;
        this.IntervalSeconds = 0;
        this.ExpiresInSeconds = 0;
        this.TokenOrCode = string.Empty;
        this.UriOrEmail = verifiedEmail;
    }

    /// <summary>
    /// Resets the packet to its pooled default state.
    /// </summary>
    public override void ResetForPool()
    {
        base.ResetForPool();

        this.Priority = PacketPriority.URGENT;
        this.Flags = PacketFlags.SYSTEM;
        this.Stage = IdentityAccessStage.NONE;
        this.Provider = IdentityProvider.NONE;
        this.Reason = ProtocolReason.NONE;
        this.AccessLevel = PermissionLevel.NONE;
        this.IntervalSeconds = 0;
        this.ExpiresInSeconds = 0;
        this.TokenOrCode = string.Empty;
        this.UriOrEmail = string.Empty;
    }

    /// <summary>
    /// Validates whether the packet contains valid fields for its current <see cref="Stage"/>.
    /// </summary>
    /// <param name="failureReason">When validation fails, receives a message describing the invalid state.</param>
    /// <returns><see langword="true"/> when the packet is valid; otherwise, <see langword="false"/>.</returns>
    public bool Validate([NotNullWhen(false)] out string? failureReason)
    {
        bool isValid = this.Stage switch
        {
            IdentityAccessStage.TOKEN_REQUEST =>
                this.Provider is IdentityProvider.GOOGLE
                    or IdentityProvider.MICROSOFT
                    or IdentityProvider.APPLE
                    or IdentityProvider.CUSTOM_OIDC &&
                this.AccessLevel > PermissionLevel.NONE &&
                this.Reason == ProtocolReason.NONE &&
                !string.IsNullOrEmpty(this.TokenOrCode) &&
                this.TokenOrCode.Length <= MaxTokenLength &&
                string.IsNullOrEmpty(this.UriOrEmail),

            IdentityAccessStage.DEVICE_START =>
                this.Provider == IdentityProvider.GITHUB &&
                this.AccessLevel > PermissionLevel.NONE &&
                this.Reason == ProtocolReason.NONE &&
                string.IsNullOrEmpty(this.TokenOrCode) &&
                string.IsNullOrEmpty(this.UriOrEmail),

            IdentityAccessStage.DEVICE_CHALLENGE =>
                this.Provider == IdentityProvider.GITHUB &&
                this.Reason == ProtocolReason.NONE &&
                !string.IsNullOrEmpty(this.TokenOrCode) &&
                this.TokenOrCode.Length <= MaxCodeLength &&
                !string.IsNullOrEmpty(this.UriOrEmail) &&
                this.UriOrEmail.Length <= MaxUriOrEmailLength &&
                this.IntervalSeconds > 0 &&
                this.ExpiresInSeconds > 0,

            IdentityAccessStage.DEVICE_POLL =>
                this.Provider == IdentityProvider.GITHUB &&
                this.Reason == ProtocolReason.NONE &&
                string.IsNullOrEmpty(this.TokenOrCode) &&
                string.IsNullOrEmpty(this.UriOrEmail),

            IdentityAccessStage.DEVICE_PENDING =>
                this.Provider == IdentityProvider.GITHUB &&
                this.Reason == ProtocolReason.NONE &&
                this.IntervalSeconds > 0,

            IdentityAccessStage.RESPONSE =>
                (this.Reason != ProtocolReason.NONE && this.AccessLevel == PermissionLevel.NONE) ||
                (this.Reason == ProtocolReason.NONE &&
                 this.AccessLevel > PermissionLevel.NONE &&
                 !string.IsNullOrEmpty(this.UriOrEmail) &&
                 this.UriOrEmail.Length <= MaxUriOrEmailLength),

            IdentityAccessStage.NONE or _ => false
        };

        failureReason = isValid ? null : "Invalid fields provided for identity access stage.";
        return isValid;
    }
}
