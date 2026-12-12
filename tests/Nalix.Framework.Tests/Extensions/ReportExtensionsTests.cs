// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Primitives;
using Nalix.Codec.Extensions;
using Nalix.Environment.Extensions;
using Nalix.Framework.Extensions;

namespace Nalix.Framework.Tests.Extensions;

public sealed class ReportExtensionsTests
{
    [Fact]
    public void SaveReportToFile_WhenReportableIsNull_ThrowsArgumentNullException()
    {
        IReportable? reportable = null;

        Assert.Throws<ArgumentNullException>(() => reportable!.SaveReportToFile());
    }

    [Fact]
    public void SaveReportToFile_WhenCalled_CreatesFileWithReportContent()
    {
        FakeReportable reportable = new("hello-report");

        string path = reportable.SaveReportToFile("Prefix:*Value");

        try
        {
            Assert.True(File.Exists(path));
            Assert.Contains("prefix_", Path.GetFileName(path), StringComparison.OrdinalIgnoreCase);
            Assert.Equal("hello-report", File.ReadAllText(path));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void SaveReportToFile_WhenCalledTwiceRapidly_CreatesDistinctFiles()
    {
        FakeReportable first = new("first-report");
        FakeReportable second = new("second-report");

        string firstPath = first.SaveReportToFile("collision-check");
        string secondPath = second.SaveReportToFile("collision-check");

        try
        {
            Assert.NotEqual(firstPath, secondPath);
            Assert.Equal("first-report", File.ReadAllText(firstPath));
            Assert.Equal("second-report", File.ReadAllText(secondPath));
        }
        finally
        {
            if (File.Exists(firstPath))
            {
                File.Delete(firstPath);
            }

            if (File.Exists(secondPath))
            {
                File.Delete(secondPath);
            }
        }
    }

    [Fact]
    public void FormatTypeName_WhenMaxLengthLessThan4_ThrowsArgumentOutOfRangeException()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ReportExtensions.FormatTypeName("ExampleType", 3));
    }

    [Theory]
    [InlineData(1500, "1.5s")]
    [InlineData(90_000, "1.5m")]
    [InlineData(5_400_000, "1.5h")]
    [InlineData(129_600_000, "1.5d")]
    public void FormatTimeSpan_UnderCommaDecimalCulture_UsesInvariantDecimalPoint(long milliseconds, string expected)
    {
        global::System.Globalization.CultureInfo previous = global::System.Globalization.CultureInfo.CurrentCulture;

        try
        {
            // de-DE formats 1.5 as "1,5"; the task report around this value is written with the invariant culture.
            global::System.Globalization.CultureInfo.CurrentCulture = new global::System.Globalization.CultureInfo("de-DE");

            Assert.Equal(expected, TimeSpan.FromMilliseconds(milliseconds).FormatTimeSpan());
        }
        finally
        {
            global::System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData(999_949L, "999.9k")]
    [InlineData(999_950L, "1M")]
    [InlineData(999_999L, "1M")]
    [InlineData(999_949_999L, "999.9M")]
    [InlineData(999_950_000L, "1G")]
    public void FormatCompact_WhenRoundingReachesNextUnit_UsesNextUnit(long value, string expected)
        => Assert.Equal(expected, value.FormatCompact());

    [Theory]
    [InlineData(9_994_000L, "999ms")]
    [InlineData(9_995_000L, "1.0s")]
    [InlineData(599_400_000L, "59.9s")]
    [InlineData(599_600_000L, "1.0m")]
    [InlineData(35_976_000_000L, "1.0h")]
    [InlineData(862_560_000_000L, "1.0d")]
    public void FormatTimeSpan_WhenRoundingReachesNextUnit_UsesNextUnit(long ticks, string expected)
        => Assert.Equal(expected, TimeSpan.FromTicks(ticks).FormatTimeSpan());

    private sealed class FakeReportable(string text) : IReportable
    {
        private readonly string _text = text;

        public string GenerateReport() => _text;

#if NET10_0_OR_GREATER
        public void WriteReportData(System.Text.Json.Utf8JsonWriter writer)
        {
            writer.WriteString("text", _text);
        }
#endif
    }
}
