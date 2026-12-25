// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Text.Json;
using Nalix.Hosting;
using Nalix.Observability.Internal;
using Nalix.Observability.Tests.TestSupport;

namespace Nalix.Observability.Tests.Internal;

/// <summary>
/// Verifies what <see cref="ExceptionCounter"/> counts. It runs alone, as every throw in the process counts.
/// </summary>
[Collection(TestCollections.ObservabilityState)]
public sealed class ExceptionCounterTests
{
    [Fact]
    public void Count_AfterThrows_GrowsByAtLeastAsMany()
    {
        ExceptionCounter.Start();
        long before = Reported();

        long last = ExceptionCounter.Count;
        for (int i = 0; i < 1_000; i++)
        {
            Throw();
            long now = ExceptionCounter.Count;
            Assert.True(now > last);
            last = now;
        }

        Assert.True(Reported() - before >= 1_000);
    }

    [Fact]
    public void Count_WhenObservabilityIsSwitchedOnTwice_CountsAThrowOnce()
    {
        using ObservabilityKeyScope key = new();
        string path = key.NewPath();
        SwitchOn(path);
        SwitchOn(path);

        long before = ExceptionCounter.Count;
        Throw();

        Assert.Equal(1, ExceptionCounter.Count - before);
    }

    private static void SwitchOn(string keyPath)
        => _ = NetworkApplication.CreateBuilder().UseObservability(options =>
        {
            options.PrivateKeyPath = keyPath;
            options.HistoryEnabled = false;
        });

    private static long Reported()
    {
        using JsonDocument document = ReportJson.Capture(ProcessReport.Instance);
        return document.RootElement.GetProperty("ExceptionCount").GetInt64();
    }

    private static void Throw()
    {
        try
        {
            throw new InvalidOperationException("counted");
        }
        catch (InvalidOperationException)
        {
        }
    }
}
