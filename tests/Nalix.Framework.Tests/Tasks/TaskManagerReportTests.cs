// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics;
using System.Globalization;
using Nalix.Framework.Tasks;
using Nalix.Framework.Tests.TestSupport;
using Xunit;

namespace Nalix.Framework.Tests.Tasks;

/// <summary>
/// Tests for the process section of <see cref="TaskManager.GenerateReport"/> that depend on the local time zone.
/// </summary>
[Collection(TestCollections.LocalTimeZone)]
public sealed class TaskManagerReportTests : IDisposable
{
    private readonly TaskManagerTestHost _host = new();

    /// <inheritdoc />
    public void Dispose()
        => _host.Dispose();

    [Fact]
    public void GenerateReport_WhenLocalTimeZoneIsNotUtc_PrintsProcessStartTimeInUtc()
    {
        string? previousTz = System.Environment.GetEnvironmentVariable("TZ");

        // UTC+07:00 with no daylight saving time. The TZ variable selects the local zone on Unix; where it does not,
        // the local zone is left as it is and the report must still label a UTC time as UTC.
        System.Environment.SetEnvironmentVariable("TZ", "Etc/GMT-7");
        TimeZoneInfo.ClearCachedData();
        try
        {
            using TaskManager manager = _host.CreateManager();

            string report = manager.GenerateReport();

            using Process process = Process.GetCurrentProcess();
            string expectedStartUtc = process.StartTime.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
            Assert.Contains($"({expectedStartUtc} UTC)", report, StringComparison.Ordinal);
        }
        finally
        {
            System.Environment.SetEnvironmentVariable("TZ", previousTz);
            TimeZoneInfo.ClearCachedData();
        }
    }
}
