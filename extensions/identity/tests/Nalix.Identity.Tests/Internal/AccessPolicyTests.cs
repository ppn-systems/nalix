// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Security;
using Nalix.Identity.Internal;

namespace Nalix.Identity.Tests.Internal;

public sealed class AccessPolicyTests
{
    [Fact]
    public void TryResolve_WhenEmailMatchesIgnoringCase_NormalizesAndGrantsConfiguredLevel()
    {
        IdentityOptions options = new();
        _ = options.AllowEmail("  Admin@Example.COM ", PermissionLevel.OBSERVER);

        AccessPolicy policy = AccessPolicy.Build(options);

        Assert.True(policy.TryResolve("ADMIN@example.com", out PermissionLevel level, out string normalized));
        Assert.Equal(PermissionLevel.OBSERVER, level);
        Assert.Equal("admin@example.com", normalized);
        Assert.False(policy.TryResolve("other@example.com", out _, out _));
    }

    [Fact]
    public void TryResolve_WhenEmailDomainAndFallbackExist_FollowsPrecedence()
    {
        IdentityOptions options = new()
        {
            FallbackLevel = PermissionLevel.USER
        };
        _ = options.AllowEmail("ceo@company.vn", PermissionLevel.OWNER);
        _ = options.AllowDomain("@company.vn", PermissionLevel.OBSERVER);

        AccessPolicy policy = AccessPolicy.Build(options);

        Assert.True(policy.TryResolve("ceo@company.vn".AsSpan(), out PermissionLevel ceoLevel, out bool ceoFallback, out _));
        Assert.Equal(PermissionLevel.OWNER, ceoLevel);
        Assert.False(ceoFallback);

        Assert.True(policy.TryResolve("dev@company.vn".AsSpan(), out PermissionLevel devLevel, out bool devFallback, out _));
        Assert.Equal(PermissionLevel.OBSERVER, devLevel);
        Assert.False(devFallback);

        Assert.True(policy.TryResolve("stranger@gmail.com".AsSpan(), out PermissionLevel guestLevel, out bool guestFallback, out string normalized));
        Assert.Equal(PermissionLevel.USER, guestLevel);
        Assert.True(guestFallback);
        Assert.Equal("stranger@gmail.com", normalized);
    }

    [Fact]
    public void TryResolve_WhenPolicyIsEmpty_ReturnsFalse()
    {
        IdentityOptions options = new();

        AccessPolicy policy = AccessPolicy.Build(options);

        Assert.True(policy.IsEmpty);
        Assert.False(policy.TryResolve("anyone@gmail.com", out PermissionLevel level, out _));
        Assert.Equal(PermissionLevel.NONE, level);
    }

    [Fact]
    public void TryResolve_WhenDuplicateBindingExists_KeepsHigherPermissionLevel()
    {
        IdentityOptions options = new()
        {
            AccessBindings = "ops@company.vn=OBSERVER; ops@company.vn=USER, @partner.io=READ_ONLY"
        };

        AccessPolicy policy = AccessPolicy.Build(options);

        Assert.True(policy.TryResolve("ops@company.vn", out PermissionLevel opsLevel, out _));
        Assert.Equal(PermissionLevel.USER, opsLevel);
        Assert.True(policy.TryResolve("ext@partner.io", out PermissionLevel partnerLevel, out _));
        Assert.Equal(PermissionLevel.READ_ONLY, partnerLevel);
    }
}
