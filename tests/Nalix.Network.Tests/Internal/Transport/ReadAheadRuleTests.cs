// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Generic;
using Nalix.Network.Internal.Transport;
using Xunit;

namespace Nalix.Network.Tests.Internal.Transport;

public sealed class ReadAheadRuleTests
{
    [Fact]
    public void NoteLook_WhenLooksKeepFindingNothing_DoublesTheSkippedReadsUpToSixtyThree()
    {
        ReadAheadRule rule = default;
        List<int> skipped = [];

        for (int i = 0; i < 7; i++)
        {
            rule.NoteLook(found: false);
            skipped.Add(ReadsSkipped(ref rule));
        }

        Assert.Equal([1, 3, 7, 15, 31, 63, 63], skipped);
    }

    [Fact]
    public void NoteLook_WhenALookFindsSomething_SkipsNoneUntilTheNextMiss()
    {
        ReadAheadRule rule = default;
        rule.NoteLook(found: false);
        rule.NoteLook(found: false);

        rule.NoteLook(found: true);
        int afterFind = ReadsSkipped(ref rule);
        rule.NoteLook(found: false);

        Assert.Equal(0, afterFind);
        Assert.Equal(1, ReadsSkipped(ref rule));
    }

    [Theory]
    [InlineData(125, 125, true)]
    [InlineData(70, 125, false)]
    [InlineData(0, 125, false)]
    [InlineData(0, 0, false)] // A zero-byte read fills nothing, although it got all it asked for.
    public void NoteRead_WithCountOfBytes_LooksOnlyWhenTheReadWasFilled(int count, int asked, bool expected)
    {
        ReadAheadRule rule = default;

        rule.NoteRead(count, asked);

        Assert.Equal(expected, rule.ShouldLook);
    }

    [Fact]
    public void NoteWait_AfterAFilledRead_DoesNotLook()
    {
        ReadAheadRule rule = default;
        rule.NoteRead(125, asked: 125);

        rule.NoteWait();

        Assert.False(rule.ShouldLook);
    }

    /// <summary>Full reads that go by before the rule says to look again.</summary>
    private static int ReadsSkipped(ref ReadAheadRule rule)
    {
        int skipped = -1;
        do
        {
            skipped++;
            rule.NoteRead(125, asked: 125);
        }
        while (!rule.ShouldLook && skipped < 1000);

        return skipped;
    }
}
