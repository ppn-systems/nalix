// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Observability.Internal;
using Nalix.Observability.Tests.TestSupport;

namespace Nalix.Observability.Tests.Internal;

/// <summary>
/// Verifies what <see cref="ThreadPoolProbe"/> reports, with a clock and a queue the test controls.
/// </summary>
public sealed class ThreadPoolProbeTests
{
    private readonly ManualClock _clock = new();
    private readonly Queue<IThreadPoolWorkItem> _queue = new();
    private readonly ThreadPoolProbe _probe;

    public ThreadPoolProbeTests() => _probe = new ThreadPoolProbe(_clock, _queue.Enqueue);

    [Fact]
    public void Sample_WhenNoProbeHasRunOrWaited_ReturnsNullAndQueuesOne()
    {
        long? delay = _probe.Sample();

        Assert.Null(delay);
        _ = Assert.Single(_queue);
    }

    [Fact]
    public void Sample_AfterAProbeRan_ReturnsItsWait()
    {
        _ = _probe.Sample();
        _clock.Advance(TimeSpan.FromMilliseconds(250));
        _queue.Dequeue().Execute();
        _clock.Advance(TimeSpan.FromSeconds(10));

        long? delay = _probe.Sample();

        Assert.Equal(250, delay);
        _ = Assert.Single(_queue);
    }

    [Fact]
    public void Sample_WhenTheFirstProbeStillWaits_ReturnsItsAgeAndQueuesNoOther()
    {
        _ = _probe.Sample();
        _clock.Advance(TimeSpan.FromSeconds(3));

        long? delay = _probe.Sample();

        Assert.Equal(3_000, delay);
        _ = Assert.Single(_queue);
    }

    [Theory]
    [InlineData(100, 250)]
    [InlineData(900, 900)]
    public void Sample_WhileAProbeWaits_ReturnsTheLongerOfLastDelayAndAge(int age, int expected)
    {
        _ = _probe.Sample();
        _clock.Advance(TimeSpan.FromMilliseconds(250));
        _queue.Dequeue().Execute();
        _ = _probe.Sample();
        _clock.Advance(TimeSpan.FromMilliseconds(age));

        long? delay = _probe.Sample();

        Assert.Equal(expected, delay);
        _ = Assert.Single(_queue);
    }
}
