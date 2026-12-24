// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Globalization;

namespace Nalix.Observability.Internal.History;

/// <summary>
/// The on-disk history format: one append-only file per UTC day, <c>yyyyMMdd.nxh</c>.
/// </summary>
/// <remarks>
/// <code>
/// file    := magic "NXH1" record*
/// record  := COLUMN | SAMPLE | SAMPLE2            (little-endian)
/// COLUMN  := 0x01 id:u16 len:u8 name:utf8[len]    defines a metric name for this file
/// SAMPLE  := 0x02 time:i64 count:u16 (id:u16 value:f32)[count]                     (read only)
/// SAMPLE2 := 0x03 flags:u8 time:i64 elapsed:u32 narrow:u16 wide:u16
///            (id:u16 value:f32)[narrow] (id:u16 value:f64)[wide]
/// </code>
/// <para>
/// One SAMPLE2 is written per tick, also when nothing changed. <c>time</c> is the wall clock, Unix milliseconds.
/// <c>elapsed</c> is the number of milliseconds, by a monotonic clock, since the last sample the same run has
/// written: 0 for the first sample of a run (of a recorder instance), at least 1 for every later one, going on
/// over a day change and over a sample that failed.
/// </para>
/// <para>
/// With flag bit 0 (0x01) set, the record lists every metric known at that time, and a metric
/// it does not list is unknown from there on. The first sample after a file is opened is FULL, and so is at least
/// every <see cref="FullInterval"/>th one after it. Without the flag, a metric that is not listed is unchanged and
/// a value of NaN means "unknown from here on".
/// </para>
/// <para>
/// A value is stored in the wide part when it is a whole number of 16 777 216 (2^24) or more in absolute size that
/// a 32-bit float cannot hold exactly; every other value is stored as a 32-bit float.
/// </para>
/// <para>
/// SAMPLE is what older versions wrote. It stores only the metrics that changed and cannot say that one is no
/// longer known. It is still read, and a day file holding it is continued with SAMPLE2 records.
/// <b>Downgrade:</b> a server of an older version reads such a file only up to the first SAMPLE2 record, and when
/// it writes to the file, cuts it there.
/// </para>
/// <para>
/// Every file starts from an empty state, which makes each day independently readable. A torn record at the tail
/// (crash mid-write) is ignored by readers.
/// </para>
/// </remarks>
internal static class HistoryFormat
{
    public const byte ColumnTag = 0x01;
    public const byte OldSampleTag = 0x02;
    public const byte SampleTag = 0x03;
    public const int FullInterval = 64;
    public const int MaxColumns = 4096;
    public const int MaxNameBytes = 255;
    public const string Extension = ".nxh";

    public static ReadOnlySpan<byte> Magic => "NXH1"u8;

    public static string FileName(DateOnly day) => day.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + Extension;

    public static bool TryParseDay(string path, out DateOnly day)
        => DateOnly.TryParseExact(Path.GetFileNameWithoutExtension(path), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

    public static DateOnly DayOf(long unixMs) => DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(unixMs).UtcDateTime);

    public static long StartOf(DateOnly day) => new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).ToUnixTimeMilliseconds();
}
