# Nalix.Identity

Zero-secret, Native-AOT-compatible external identity authentication for Nalix applications. Authenticates verified
emails directly via **Google OIDC**, **Microsoft Entra v2.0 OIDC**, **Sign in with Apple OIDC**, **Custom OIDC**
(Keycloak, Auth0, Okta, Cloudflare Access, Authentik, …), and **Server-Driven GitHub Device Flow**,
and grants server-configured `PermissionLevel`s (including `PermissionLevel.OBSERVER` for `Nalix.Observability`).

## Protocol

| Opcode | Packet | Permission | Purpose |
| :--- | :--- | :--- | :--- |
| `0x00F0` | `IdentityAccess` | `ESTABLISHED` (Encrypted) | Verifies an OIDC `id_token` or drives a GitHub Device Flow exchange; the server resolves `PermissionLevel` and sets `IConnection.UserId`. |

## Standard Nalix INI Configuration (`[Identity]`)

`IdentityOptions` inherits `ConfigurationLoader` and binds directly from the `[Identity]` section of Nalix's
configuration `.ini` file via `ConfigurationManager.Instance`:

```ini
[Identity]
GoogleClientId = <public-google-client-id>
MicrosoftClientId = <public-microsoft-client-id>
GitHubClientId = <public-github-client-id>
AppleClientId = <public-apple-services-id>
CustomOidcIssuer = https://sso.company.com/realms/devops
CustomOidcJwksUri = https://sso.company.com/realms/devops/protocol/openid-connect/certs
CustomOidcClientId = nalix-dashboard

# Explicit target=LEVEL bindings (1. Exact email -> 2. @domain -> 3. FallbackLevel)
AccessBindings = admin@gmail.com=OWNER; @company.com=OBSERVER
# NONE = fail-closed FORBIDDEN for unlisted users; open apps can set e.g. USER
FallbackLevel = NONE

ClockSkew = 00:01:00
MaxTokenAge = 01:00:00
MaxFailedAttempts = 5
SetConnectionUserId = true
```

## Usage with `Nalix.Observability`

```csharp
using Nalix.Abstractions.Security;
using Nalix.Hosting;
using Nalix.Identity;
using Nalix.Observability;

NetworkApplication host = NetworkApplication.CreateBuilder()
    .UseSecureConnections()
    .UseObservability()
    .UseIdentity() // Loads [Identity] from INI automatically
    // Or configure in code:
    // .UseIdentity(options =>
    // {
    //     options.GoogleClientId = "<public-google-client-id>";
    //     options.AllowEmail("admin@gmail.com", PermissionLevel.OBSERVER);
    //     options.AllowDomain("company.com", PermissionLevel.OBSERVER);
    // })
    .MapWebSocket<DefaultProtocol>()
        .OnPort(57207)
        .WithPath("/ws/")
        .Bind()
    .Build();
```

## Extending with Custom RBAC / Database Authorization

To integrate with an external RBAC engine or database, implement `IIdentityAccessResolver` and register it on
`IdentityOptions.AccessResolver` (or via `InstanceManager.Instance.Register<IIdentityAccessResolver>(...)`).
Verified principals include `Provider`, normalized `Email`, and immutable OIDC `Subject` (`sub`), and when
`IConnectionGroupRegistry` is active, authenticated connections are automatically mapped via `MapToUserAsync`.
