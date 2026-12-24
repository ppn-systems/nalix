// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Observability.Internal.History;
using Nalix.Observability.Tests.TestSupport;

namespace Nalix.Observability.Tests.Internal.History;

/// <summary>
/// Verifies which counters <see cref="HistoryRates"/> derives a rate from.
/// </summary>
public sealed class HistoryRatesTests : IDisposable
{
    private static readonly long s_day = HistoryTestSupport.Day;

    private readonly TempHistoryDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    [Fact]
    public void WriteTo_AfterAFailedSample_UsesNoneOfItsCounters()
    {
        HistoryRates rates = new();
        using (HistoryWriter writer = new(_directory.FullPath))
        {
            writer.Begin(s_day, 0);
            rates.Begin();
            rates.Observe("Buffers.RentCount", 1_000);
            rates.WriteTo(writer, 0);
            writer.End();

            // This sample fails after the counter was observed: it is never completed.
            rates.Begin();
            rates.Observe("Buffers.RentCount", 5_000);

            // The counter is not measured in this one, so there is nothing to derive a rate from.
            writer.Begin(s_day + 20_000, 20_000);
            rates.Begin();
            rates.WriteTo(writer, 20_000);
            writer.End();
        }

        using HistoryRecorder recorder = _directory.CreateRecorder();

        Assert.Null(HistoryTestSupport.Query(recorder, s_day, s_day + 29_999, 1, "Buffers.RentsPerSecond").Maximum[0]);
    }
}
