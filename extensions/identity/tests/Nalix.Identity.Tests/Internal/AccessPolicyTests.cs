// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Security;
using Nalix.Identity.Internal;

namespace Nalix.Identity.Tests.Internal;

public sealed class AccessPolicyTests
{
    [Fact]
    public void IsAllowed_WhenEmailMatchesIgnoringCase_NormalizesAndGrantsConfiguredLevel()
    {
        IdentityOptions options = new();
        _ = options.AllowEmail("  Admin@Example.COM ", PermissionLevel.OBSERVER);

        AccessPolicy policy = AccessPolicy.Build(options);

        Assert.True(policy.IsAllowed("admin@example.com", PermissionLevel.OBSERVER, out string normalized));
        Assert.Equal("admin@example.com", normalized);
        Assert.False(policy.IsAllowed("admin@example.com", PermissionLevel.OWNER, out _));
    }

    [Fact]
    public void IsAllowed_WhenDomainRuleMatches_GrantsOnlyConfiguredLevels()
    {
        IdentityOptions options = new();
        _ = options.AllowDomain("@Company.VN", PermissionLevel.OBSERVER, PermissionLevel.USER);

        AccessPolicy policy = AccessPolicy.Build(options);

        Assert.True(policy.IsAllowed("ops@company.vn", PermissionLevel.OBSERVER, out string normalized));
        Assert.Equal("ops@company.vn", normalized);
        Assert.True(policy.IsAllowed("ops@company.vn", PermissionLevel.USER, out _));
        Assert.False(policy.IsAllowed("ops@company.vn", PermissionLevel.SUPERVISOR, out _));
        Assert.False(policy.IsAllowed("ops@other.vn", PermissionLevel.OBSERVER, out _));
    }

    [Fact]
    public void Build_WhenIniRulesUseCommaSemicolonAndPipe_ParsesValidRulesOnly()
    {
        IdentityOptions options = new()
        {
            DefaultPermissionLevel = PermissionLevel.OBSERVER,
            AllowedEmails = "viewer@gmail.com; operator@gmail.com=OBSERVER|USER; comma@gmail.com=OBSERVER, USER; invalid-without-at; bad@gmail.com=NONEXISTENT",
            AllowedDomains = "@team.dev, partner.io=USER"
        };

        AccessPolicy policy = AccessPolicy.Build(options);

        Assert.True(policy.IsAllowed("viewer@gmail.com", PermissionLevel.OBSERVER, out _));
        Assert.True(policy.IsAllowed("operator@gmail.com", PermissionLevel.USER, out _));
        Assert.True(policy.IsAllowed("comma@gmail.com", PermissionLevel.OBSERVER, out _));
        Assert.True(policy.IsAllowed("comma@gmail.com", PermissionLevel.USER, out _));
        Assert.True(policy.IsAllowed("dev@team.dev", PermissionLevel.OBSERVER, out _));
        Assert.True(policy.IsAllowed("ext@partner.io", PermissionLevel.USER, out _));
        Assert.False(policy.IsAllowed("ext@partner.io", PermissionLevel.OBSERVER, out _));
        Assert.False(policy.IsAllowed("bad@gmail.com", PermissionLevel.OBSERVER, out _));
    }

    [Fact]
    public void Build_WhenDefaultPermissionLevelCustomized_AppliesToStandaloneEntries()
    {
        IdentityOptions options = new()
        {
            DefaultPermissionLevel = PermissionLevel.USER,
            AllowedEmails = "member@company.com"
        };

        AccessPolicy policy = AccessPolicy.Build(options);

        Assert.True(policy.IsAllowed("member@company.com", PermissionLevel.USER, out _));
        Assert.False(policy.IsAllowed("member@company.com", PermissionLevel.OBSERVER, out _));
    }

    [Fact]
    public void IsAllowed_WhenPolicyIsEmpty_ReturnsFalse()
    {
        IdentityOptions options = new();

        AccessPolicy policy = AccessPolicy.Build(options);

        Assert.True(policy.IsEmpty);
        Assert.False(policy.IsAllowed("anyone@gmail.com", PermissionLevel.OBSERVER, out _));
    }

    [Fact]
    public void IsAllowed_WhenSpanProvidedAndInputLowercase_NormalizesAndPreservesExactReference()
    {
        IdentityOptions options = new();
        _ = options.AllowEmail("admin@example.com", PermissionLevel.OBSERVER, PermissionLevel.OWNER);
        AccessPolicy policy = AccessPolicy.Build(options);
        string alreadyNormalized = "admin@example.com";

        bool strAllowed = policy.IsAllowed(alreadyNormalized, PermissionLevel.OWNER, out string strResult);
        bool spanAllowed = policy.IsAllowed("  ADMIN@example.com ".AsSpan(), PermissionLevel.OBSERVER, out string spanResult);

        Assert.True(strAllowed);
        Assert.Same(alreadyNormalized, strResult);
        Assert.True(spanAllowed);
        Assert.Equal("admin@example.com", spanResult);
        Assert.False(policy.IsAllowed("admin@example.com".AsSpan(), PermissionLevel.USER, out _));
    }
}
