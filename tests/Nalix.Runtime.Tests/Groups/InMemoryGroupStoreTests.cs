// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions;
using Nalix.Runtime.Groups;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Groups;

[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
public sealed class InMemoryGroupStoreTests
{
    [Fact]
    public void GenerateReport_WhenEmpty_IncludesZeroCounts()
    {
        InMemoryGroupStore store = new();

        store.Should().BeAssignableTo<IReportable>();
        string report = store.GenerateReport();

        report.Should().Contain("InMemoryGroupStore Status:");
        report.Should().Contain("Active Groups      : 0");
        report.Should().Contain("Tracked Connections: 0");
        report.Should().Contain("Total Memberships  : 0");
    }

    [Fact]
    public async Task GenerateReport_AndWriteReportData_WithMembers_ReportAccurateCounts()
    {
        InMemoryGroupStore store = new();
        using FakeConnection conn1 = new();
        using FakeConnection conn2 = new();

        await store.AddToGroupAsync("alpha", conn1);
        await store.AddToGroupAsync("alpha", conn2);
        await store.AddToGroupAsync("beta", conn1);

        string report = store.GenerateReport();
        report.Should().Contain("Active Groups      : 2");
        report.Should().Contain("Tracked Connections: 2");
        report.Should().Contain("Total Memberships  : 3");

        using MemoryStream ms = new();
        using (Utf8JsonWriter writer = new(ms))
        {
            store.WriteReportData(writer);
        }

        using JsonDocument doc = JsonDocument.Parse(ms.ToArray());
        doc.RootElement.GetProperty("Type").GetString().Should().Be(nameof(InMemoryGroupStore));
        doc.RootElement.GetProperty("ActiveGroups").GetInt32().Should().Be(2);
        doc.RootElement.GetProperty("TrackedConnections").GetInt32().Should().Be(2);
        doc.RootElement.GetProperty("TotalMemberships").GetInt32().Should().Be(3);
    }

    [Fact]
    public void WriteReportData_WhenWriterIsNull_ThrowsArgumentNullException()
    {
        InMemoryGroupStore store = new();

        Action act = () => store.WriteReportData(null!);

        act.Should().Throw<ArgumentNullException>();
    }
}
