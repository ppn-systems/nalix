// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
using Nalix.Environment.Time;

namespace Nalix.Network.Internal.Security;

/// <summary>
/// Smooths the connection attempt rate with an exponentially weighted moving average. Adaptive proof-of-work
/// difficulty follows this rate.
/// </summary>
internal sealed class ConnectionRateMeter
{
    private const double EwmaAlpha = 0.3;

    private double _ewmaConnectionRate;
    private long _ewmaLastUpdateTicks;
    private long _ewmaLastConnectionAttempts;
    private SpinLock _ewmaLock = new(false);

    /// <summary>Gets the smoothed rate, in attempts per second.</summary>
    public double Rate => Volatile.Read(ref _ewmaConnectionRate);

    /// <summary>Folds the attempts made since the previous update into the average.</summary>
    /// <param name="totalAttempts">
    /// The caller's live attempt counter. Read inside the lock, so that concurrent updates never see it go backwards.
    /// </param>
    public void Update(ref long totalAttempts)
    {
        long nowTicks = Clock.NowUtc().Ticks;
        bool lockTaken = false;
        try
        {
            _ewmaLock.Enter(ref lockTaken);

            double elapsed = (nowTicks - _ewmaLastUpdateTicks) / (double)TimeSpan.TicksPerSecond;
            if (elapsed > 0)
            {
                long currentTotal = Interlocked.Read(ref totalAttempts);
                long windowAttempts = currentTotal - _ewmaLastConnectionAttempts;
                double currentRate = windowAttempts / elapsed;

                _ewmaConnectionRate = (EwmaAlpha * currentRate) + ((1 - EwmaAlpha) * _ewmaConnectionRate);
                _ewmaLastUpdateTicks = nowTicks;
                _ewmaLastConnectionAttempts = currentTotal;
            }
        }
        finally
        {
            if (lockTaken)
            {
                _ewmaLock.Exit();
            }
        }
    }
}
