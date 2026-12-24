// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using Nalix.Abstractions;
using Nalix.Abstractions.Exceptions;
using Nalix.Environment.IO;

namespace Nalix.Framework.Extensions;

/// <summary>
/// Provides extension methods and utilities for diagnostic reports.
/// </summary>
public static class ReportExtensions
{
    #region Dashboard Utilities

    /// <summary>
    /// Formats a large number into a compact string (e.g., 1.2k, 3.5M).
    /// </summary>
    public static string FormatCompact(this long value)
    {
        if (value < 1000)
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }

        // One decimal rounds 999.95 up to 1000.0, so values from that point move to the next unit
        // (999_950 is "1M", not "1000.0k").
        if (value < 999_950)
        {
            return FormatDecimal(value / 1000.0, "k");
        }

        if (value < 999_950_000)
        {
            return FormatDecimal(value / 1000000.0, "M");
        }

        return FormatDecimal(value / 1000000000.0, "G");

        static string FormatDecimal(double val, string unit)
        {
            if (Math.Abs(val - Math.Round(val)) < 0.0001)
            {
                return val.ToString("F0", CultureInfo.InvariantCulture) + unit;
            }
            return val.ToString("F1", CultureInfo.InvariantCulture) + unit;
        }
    }

    /// <summary>
    /// Formats a large number into a compact string (e.g., 1.2k, 3.5M).
    /// </summary>
    public static string FormatCompact(this int value) => FormatCompact((long)value);

    /// <summary>
    /// Groups two values into a single compact string (e.g., "15 / 1024" or "1.2k / 5k").
    /// </summary>
    public static string FormatGroup(long current, long total, bool compact = false)
    {
        string c = compact ? FormatCompact(current) : current.ToString(CultureInfo.InvariantCulture);
        string t = compact ? FormatCompact(total) : total.ToString(CultureInfo.InvariantCulture);
        return $"{c} / {t}";
    }

    /// <summary>
    /// Formats a type name by shortening it if it exceeds a maximum length.
    /// </summary>
    public static string FormatTypeName(string name, int maxLength = 24)
    {
        ArgumentNullException.ThrowIfNull(name, nameof(name));
        ArgumentOutOfRangeException.ThrowIfLessThan(maxLength, 4, nameof(maxLength));

        if (name.Length <= maxLength)
        {
            return name.PadRight(maxLength);
        }

        return $"{name.AsSpan(0, maxLength - 3)}...".PadRight(maxLength);
    }

    /// <summary>
    /// Formats a TimeSpan into a compact human-readable string (e.g., 1.5s, 10m).
    /// </summary>
    public static string FormatTimeSpan(this TimeSpan value)
    {
        // Each limit sits where rounding would print the next unit's size in this one
        // (999.5ms is "1000ms" and 59.95s is "60.0s"), so those values move up a unit instead.
        double ms = value.TotalMilliseconds;
        if (ms < 999.5)
        {
            return ms.ToString("F0", CultureInfo.InvariantCulture) + "ms";
        }

        double sec = value.TotalSeconds;
        if (sec < 59.95)
        {
            return FormatDecimal(sec, "s");
        }

        double min = value.TotalMinutes;
        if (min < 59.95)
        {
            return FormatDecimal(min, "m");
        }

        double hours = value.TotalHours;
        if (hours < 23.95)
        {
            return FormatDecimal(hours, "h");
        }

        return FormatDecimal(value.TotalDays, "d");

        static string FormatDecimal(double val, string unit)
        {
            return Math.Abs(val % 1) < 0.001
                ? val.ToString("F0", CultureInfo.InvariantCulture) + unit
                : val.ToString("F1", CultureInfo.InvariantCulture) + unit;
        }
    }

    #endregion Dashboard Utilities

    #region Report Data

    /// <summary>Writes the number, or JSON <c>null</c> for a figure that was not measured.</summary>
    internal static void WriteNumberOrNull(this Utf8JsonWriter writer, string name, long? value)
    {
        if (value is long number)
        {
            writer.WriteNumber(name, number);
        }
        else
        {
            writer.WriteNull(name);
        }
    }

    /// <inheritdoc cref="WriteNumberOrNull(Utf8JsonWriter, string, long?)"/>
    internal static void WriteNumberOrNull(this Utf8JsonWriter writer, string name, double? value)
    {
        if (value is double number)
        {
            writer.WriteNumber(name, number);
        }
        else
        {
            writer.WriteNull(name);
        }
    }

    #endregion Report Data

    /// <summary>
    /// Saves the generated report of the manager to a file inside DataDirectory/reports.
    /// </summary>
    /// <param name="this">The reportable manager.</param>
    /// <param name="prefix">Optional filename prefix, e.g. "buffer" or "object".</param>
    /// <returns>The full path of the saved report file.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="this"/> is null.</exception>
    /// <remarks>
    /// File-system errors are allowed to propagate to the caller.
    /// </remarks>
    public static string SaveReportToFile(this IReportable @this, string prefix = "null")
    {
        ArgumentNullException.ThrowIfNull(@this, nameof(@this));
        string safePrefix = SANITIZE_FILE_NAME_SEGMENT(prefix?.ToLowerInvariant() ?? "null");
        string report = @this.GenerateReport();
        string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);

        _ = Directory.CreateDirectory(ReportDirectory.FullPath);

        string filePath = Path.Combine(ReportDirectory.FullPath, $"{safePrefix}-report-{stamp}.txt");
        int suffix = 1;
        while (File.Exists(filePath))
        {
            filePath = Path.Combine(ReportDirectory.FullPath, $"{safePrefix}-report-{stamp}-{suffix++}.txt");
        }

        File.WriteAllText(filePath, report);

        return filePath;
    }

    private static string SANITIZE_FILE_NAME_SEGMENT(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "null";
        }

        // Use a broader set of invalid characters for cross-platform consistency.
        // Windows is more restrictive than Linux, so we adopt a "least Abstractions denominator" approach.
        char[] invalidChars = ['*', '?', ':', '"', '<', '>', '|', '/', '\\', '\0'];
        char[] result = value.ToCharArray();
        for (int i = 0; i < result.Length; i++)
        {
            result[i] = Array.IndexOf(invalidChars, result[i]) >= 0 ? '_' : result[i];
        }

        return new string(result);
    }

    /// <summary>
    /// Where reports are saved. A type of its own, so that the directory is looked up and created when a report is
    /// first saved, not when a figure is first formatted or written.
    /// </summary>
    private static class ReportDirectory
    {
        public static string FullPath { get; }

        static ReportDirectory()
        {
            try
            {
                FullPath = Path.GetFullPath(Path.Combine(Directories.DataDirectory, "reports"));
                _ = Directory.CreateDirectory(FullPath);
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                FullPath = Path.Combine(AppContext.BaseDirectory, "reports");
            }
        }
    }
}
