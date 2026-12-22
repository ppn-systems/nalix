// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
using FluentAssertions;
using Nalix.Network.Internal.Security;
using Xunit;

namespace Nalix.Network.Tests.Internal.Security;

public sealed class EvictionSamplerTests
{
    [Fact]
    public void TryPick_WhenNothingCanBeEvicted_LooksAtBoundedNumberOfEntries()
    {
        ConcurrentDictionary<int, long> map = CreateMap(10_000);
        int visited = 0;
        EvictionSampler<int, long> sampler = new(map, (_, _) => { visited++; return false; }, static seen => seen);

        sampler.TryPick(0, out _).Should().BeFalse();

        visited.Should().BeLessThanOrEqualTo(EvictionSampler<int, long>.MaxVisits);
    }

    [Fact]
    public void TryPick_WhenMapIsLarge_ComparesOnlySampleSizeEntries()
    {
        ConcurrentDictionary<int, long> map = CreateMap(10_000);
        int visited = 0;
        EvictionSampler<int, long> sampler = new(map, (_, _) => { visited++; return true; }, static seen => seen);

        sampler.TryPick(0, out _).Should().BeTrue();

        visited.Should().Be(EvictionSampler<int, long>.SampleSize);
    }

    [Fact]
    public void TryPick_WhenOneEntryIsIdle_FindsItWithinOneSweep()
    {
        ConcurrentDictionary<int, long> map = CreateMap(1_000);
        EvictionSampler<int, long> sampler = new(map, static (seen, _) => seen == 777, static seen => seen);

        bool found = false;
        int key = -1;
        for (int calls = 0; calls <= (map.Count / EvictionSampler<int, long>.MaxVisits) + 1 && !found; calls++)
        {
            found = sampler.TryPick(0, out key);
        }

        found.Should().BeTrue("each call continues where the previous one stopped");
        key.Should().Be(777);
    }

    [Fact]
    public void TryPick_WhenAllEntriesFitInSample_ReturnsOldest()
    {
        ConcurrentDictionary<int, long> map = new() { [1] = 30, [2] = 10, [3] = 20 };
        EvictionSampler<int, long> sampler = new(map, static (_, _) => true, static seen => seen);

        sampler.TryPick(0, out int key).Should().BeTrue();

        key.Should().Be(2);
    }

    [Fact]
    public void TryPick_WhenMapIsEmpty_ReturnsFalse()
    {
        EvictionSampler<int, long> sampler = new(new(), static (_, _) => true, static seen => seen);

        sampler.TryPick(0, out _).Should().BeFalse();
    }

    private static ConcurrentDictionary<int, long> CreateMap(int count)
    {
        ConcurrentDictionary<int, long> map = new();
        for (int i = 0; i < count; i++)
        {
            map[i] = i;
        }

        return map;
    }
}
