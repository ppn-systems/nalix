# Nalix.Rbac

Standalone, Native AOT-compatible, zero-hot-path-allocation Role-Based Access Control (RBAC) extension for Nalix.

## Features

- **DAG Role Inheritance & Validation:** Cycle detection (3-color DFS), multi-parent flattening, and `ExplicitOnlyGrants` to prevent `*` wildcards from implicitly granting sensitive actions.
- **Expressive Grant Rules:** Exact (`metrics.read`), prefix wildcard (`command.time.*`), super-admin (`*`), and explicit deny (`!chat.room.delete`, `!admin.*`, `!*` — deny always wins).
- **AOT Source-Generated Handler Enforcement:** `[PacketGrant("...")]` and `[PacketRole("...")]` enforced in O(1) by `RbacMiddleware` via Nalix's generated `PacketMetadata`.
- **Anti-Escalation & Time-Boxed Grants:** `RbacHierarchyPolicy` (`StrictPriority` + `CallerHoldsAllRoleGrants` + `KeepsPermanentRole`) and `RoleAssignment.ExpiresAtUtc`.
- **Monotonic Epoch & Live Refresh:** `RbacService` protects live connections against out-of-order updates, supports `ReloadCatalogAsync`, `RevokeSubjectAsync` (including session-resume protection), and optional `RBAC_SYNC` wire snapshots.
- **Flexible Configuration:** Standard Nalix INI (`[Rbac]` section), optional `roles.json` (`RolesJsonPath`), or dynamic database resolution via `IRbacPrincipalResolver`.

## Quick Start (INI + Hosting)

```ini
[Rbac]
Roles = observer:level=OBSERVER,priority=10,grants=metrics.read|logs.read; admin:level=OWNER,priority=255,inherits=observer,grants=*
Bindings = ops@company.vn=admin; @company.com=observer
ExplicitOnlyGrants = system.shutdown
```

```csharp
using Nalix.Hosting;
using Nalix.Rbac;

NetworkApplication app = NetworkApplication.CreateBuilder()
    .UseRbac()
    .Build();
```

## Connecting Custom Auth or `Nalix.Identity`

Any login handler or `IIdentityAccessResolver` can resolve `IRbacService` and call `ResolveAndAssignAsync(connection, subjectId, ...)`.
