// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Runtime.Internal;
using Nalix.Runtime.Internal.RateLimiting;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Internal.RateLimiting;

// The guard resolves its process-wide options.
[Collection(TestCollections.ProcessWideServices)]
public sealed class DirectiveGuardTests
{
    private const int CooldownMs = 60_000;

    [Fact]
    public void TryAcquireRefusal_WhenRequestsAreRefusedWithinTheCooldown_AnswersEachOfThem()
    {
        using FakeConnection connection = new();

        for (ushort sequenceId = 1; sequenceId <= DirectiveGuard.MaxRequestAnswers; sequenceId++)
        {
            Assert.True(DirectiveGuard.TryAcquireRefusal(connection, sequenceId, RateLimited, CooldownMs));
        }
    }

    [Fact]
    public void TryAcquireRefusal_WhenThePeerFloodsRequests_StopsAtTheLimit()
    {
        using FakeConnection connection = new();
        for (ushort sequenceId = 1; sequenceId <= DirectiveGuard.MaxRequestAnswers; sequenceId++)
        {
            _ = DirectiveGuard.TryAcquireRefusal(connection, sequenceId, RateLimited, CooldownMs);
        }

        Assert.False(DirectiveGuard.TryAcquireRefusal(connection, 5000, RateLimited, CooldownMs));
        Assert.True(DirectiveGuard.TryAcquireRefusal(connection, 5000, Unauthorized, CooldownMs));
    }

    [Fact]
    public void TryAcquireRefusal_WhenPacketsHaveNoSequenceId_AnswersOncePerCooldown()
    {
        using FakeConnection connection = new();

        Assert.True(DirectiveGuard.TryAcquireRefusal(connection, 0, RateLimited, CooldownMs));
        Assert.False(DirectiveGuard.TryAcquireRefusal(connection, 0, RateLimited, CooldownMs));
    }

    private static ref DirectiveWindow RateLimited(RuntimeConnectionState state) => ref state.RateLimitedDirectives;

    private static ref DirectiveWindow Unauthorized(RuntimeConnectionState state) => ref state.UnauthorizedDirectives;
}
