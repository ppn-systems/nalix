// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Rbac.Contracts;

namespace Nalix.Rbac.Tests.Contracts;

public sealed class RbacGrantSetTests
{
    [Fact]
    public void HasGrant_WithExactAndPrefixRules_MatchesExpectedNodes()
    {
        RbacGrantSet set = RbacGrantSet.Compile(["metrics.read", "command.time.*"]);

        Assert.True(set.HasGrant("metrics.read"));
        Assert.True(set.HasGrant("METRICS.READ".AsSpan()));
        Assert.True(set.HasGrant("command.time.set"));
        Assert.True(set.HasGrant("command.time.freeze"));
        Assert.False(set.HasGrant("command.tp"));
        Assert.False(set.HasGrant(string.Empty));
    }

    [Fact]
    public void HasGrant_WhenExplicitDenyOverridesWildcard_ReturnsFalse()
    {
        RbacGrantSet set = RbacGrantSet.Compile(["*", "!chat.room.delete", "!admin.*"]);

        Assert.True(set.HasGrant("chat.message.post"));
        Assert.False(set.HasGrant("chat.room.delete"));
        Assert.False(set.HasGrant("admin.users.ban"));
    }

    [Fact]
    public void HasGrant_WhenExplicitOnlySet_BlocksWildcardUnlessExplicitlyGranted()
    {
        RbacGrantSet wildcardOnly = RbacGrantSet.Compile(["*", "finance.*"], ["system.shutdown", "finance.approve"]);
        RbacGrantSet withExplicit = RbacGrantSet.Compile(["*", "system.shutdown"], ["system.shutdown", "finance.approve"]);

        Assert.True(wildcardOnly.HasGrant("finance.read"));
        Assert.False(wildcardOnly.HasGrant("system.shutdown"));
        Assert.False(wildcardOnly.HasGrant("finance.approve"));

        Assert.True(withExplicit.HasGrant("system.shutdown"));
        Assert.False(withExplicit.HasGrant("finance.approve"));
    }

    [Fact]
    public void Matches_WithAllAndAnyModes_EvaluatesCorrectly()
    {
        RbacGrantSet set = RbacGrantSet.Compile(["metrics.read"]);

        Assert.True(set.Matches(["metrics.read", "logs.read"], GrantMatch.Any));
        Assert.False(set.Matches(["metrics.read", "logs.read"], GrantMatch.All));
        Assert.True(set.Matches(["metrics.read"], GrantMatch.All));
    }

    [Fact]
    public void FromWire_WhenRoundTrippedFromCompiledSet_PreservesEvaluationSemantics()
    {
        RbacGrantSet original = RbacGrantSet.Compile(
            ["*", "system.shutdown", "!chat.room.delete", "!billing.*"],
            ["system.shutdown", "finance.erase"]);

        RbacGrantSet restored = RbacGrantSet.FromWire(
            original.WireGrants,
            original.WireDenies,
            original.WireExplicitOnly,
            original.HasWildcardAll);

        Assert.True(restored.HasGrant("metrics.read"));
        Assert.True(restored.HasGrant("system.shutdown"));
        Assert.False(restored.HasGrant("finance.erase"));
        Assert.False(restored.HasGrant("chat.room.delete"));
        Assert.False(restored.HasGrant("billing.refund"));
    }

    [Fact]
    public void Merge_WhenSecondRoleDeniesGrantFromFirstRole_DenyWins()
    {
        RbacGrantSet writer = RbacGrantSet.Compile(["chat.post", "chat.pin"]);
        RbacGrantSet restricted = RbacGrantSet.Compile(["!chat.pin"]);

        RbacGrantSet merged = RbacGrantSet.Merge([writer, restricted]);

        Assert.True(merged.HasGrant("chat.post"));
        Assert.False(merged.HasGrant("chat.pin"));
    }
}
