// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Environment.Datagrams.Paths;
using Nalix.Environment.Options;

namespace Nalix.Environment.Tests.Datagrams;

public sealed class MtuDiscoveryTests
{
    private const long Srtt = 50_000;
    private const long Pto = 200_000;

    [Fact]
    public void BlackHoleFallback_WhenAProbeSentBeforeItIsLostAfterIt_StillWaitsTheRaiseDelayAndSearchesAgain()
    {
        MtuDiscovery mtu = new(enabled: true);
        long now = 1_000_000;

        // The search is under way: 1232 passed, the 1350 probe is in flight.
        mtu.Schedule(now, Srtt);
        now += Srtt;
        Assert.False(mtu.OnTimer(now, hasRttSample: true, Pto));
        Assert.Equal(1232, mtu.PendingProbeSize);
        mtu.OnProbeSent();
        mtu.OnProbeAcked(1232, now + Srtt, Srtt);
        now += 2 * Srtt;
        Assert.False(mtu.OnTimer(now, hasRttSample: true, Pto));
        Assert.Equal(1350, mtu.PendingProbeSize);
        mtu.OnProbeSent();

        // A blackout: full-size datagrams are lost and the MTU falls back.
        now += Pto;
        Assert.False(mtu.OnLargePacketLost(now));
        Assert.False(mtu.OnLargePacketLost(now));
        Assert.True(mtu.OnLargePacketLost(now));
        Assert.Equal(DatagramEngineOptions.MinimumMtu, mtu.Mtu);
        long fallbackAt = now;

        // The 1350 probe, sent before the fallback, is declared lost after it.
        now += Pto;
        mtu.OnProbeLost(now, Srtt);

        // The blackout lasts a few more seconds; the engine probes whenever a probe is wanted.
        long blackoutEnd = fallbackAt + 5_000_000;
        for (; now < blackoutEnd; now += Pto)
        {
            _ = mtu.OnTimer(now, hasRttSample: true, Pto);
            if (mtu.PendingProbeSize is int size and > 0)
            {
                mtu.OnProbeSent();
                mtu.OnProbeLost(now + Pto, Srtt);
            }
        }

        // After the raise delay the search starts again from the smallest candidate.
        Assert.Equal(fallbackAt + MtuDiscovery.RaiseDelayMicros, mtu.NextProbeTime);
        Assert.False(mtu.OnTimer(fallbackAt + MtuDiscovery.RaiseDelayMicros, hasRttSample: true, Pto));
        Assert.Equal(1232, mtu.PendingProbeSize);
    }
}
