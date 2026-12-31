// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using System.Globalization;
using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Storage;

namespace Nalix.Database.Benchmarks;

/// <summary>
/// Reproduction of issue #1221: a Tiered table (Guid key, two ordered indexes, 1000-byte payloads, 1 MB budget)
/// is seeded, checkpointed, then reopened with a byte-counting storage device.
/// </summary>
/// <remarks>
/// Usage: <c>tiered-repro [rows...]</c> (default 100000 400000).
/// </remarks>
internal static class TieredRepro
{
    private static readonly string[] s_columns =
    [
        "rows", "verifyOnOpen", "seedMs", "snapshotMB", "openMs", "openReadMB", "openSwapWrittenMB",
        "evictedPages", "heapBytesPerRowOutsideBudget", "indexResidentBytes",
        "deleteMs", "deleted", "deleteResidentMB",
    ];

    public static int Run(string[] args)
    {
        int[] rowCounts = args.Length > 1
            ? Array.ConvertAll(args[1..], static s => int.Parse(s, CultureInfo.InvariantCulture))
            : [100_000, 400_000];

        Console.WriteLine(string.Join('\t', s_columns));
        foreach (int rows in rowCounts)
        {
            string dir = Directory.CreateTempSubdirectory("nlx_repro_").FullName;
            try
            {
                long seedStart = Stopwatch.GetTimestamp();
                using (FileSystemStorageDevice seedInner = new(dir))
                using (CountingDevice seedDevice = new(seedInner))
                using (DatabaseDataSource db = Open(seedDevice))
                {
                    byte[] payload = new byte[1000];
                    for (int from = 0; from < rows; from += 1000)
                    {
                        int start = from;
                        _ = db.ExecuteTransaction(start, (tx, s) =>
                        {
                            for (int i = s; i < s + 1000 && i < rows; i++)
                            {
                                Random.Shared.NextBytes(payload);
                                _ = tx.Table<Guid, ReproMsg>().Insert(new ReproMsg
                                {
                                    Id = Guid.NewGuid(),
                                    Group = i % 1000,
                                    Seq = i,
                                    ExpiresAt = i % 50 == 0 ? 1 : 0,
                                    Payload = (byte[])payload.Clone(),
                                });
                            }
                        });
                    }

                    _ = db.CreateSnapshot();
                }

                double seedMs = Stopwatch.GetElapsedTime(seedStart).TotalMilliseconds;
                double snapshotMb = SumMb(dir, "snap_*.dat");

                foreach (bool verifyOnOpen in (bool[])[true, false])
                {
                    long before = GC.GetTotalMemory(true);
                    long openStart = Stopwatch.GetTimestamp();
                    using FileSystemStorageDevice reopenInner = new(dir);
                    using CountingDevice counting = new(reopenInner);
                    using DatabaseDataSource reopened = Open(counting, verifyOnOpen);
                    double openMs = Stopwatch.GetElapsedTime(openStart).TotalMilliseconds;
                    long openReadBytes = counting.BytesRead;
                    long openSwapBytes = counting.SwapBytesWritten;
                    long heap = GC.GetTotalMemory(true) - before;
                    long resident = reopened.TieredResidentBytes;

                    long deleteStart = Stopwatch.GetTimestamp();
                    int deleted = 0;
                    long deleteResident = 0;
                    if (!verifyOnOpen)
                    {
                        _ = reopened.ExecuteTransaction(tx =>
                        {
                            deleted = tx.Table<Guid, ReproMsg>().ExecuteDeleteByRange(ReproMsg.IndexByExpiresAt, 1L, 1L);
                            deleteResident = reopened.TieredResidentBytes;
                        });
                    }

                    double deleteMs = Stopwatch.GetElapsedTime(deleteStart).TotalMilliseconds;

                    Console.WriteLine(string.Create(
                        CultureInfo.InvariantCulture,
                        $"{rows}\t{verifyOnOpen}\t{seedMs:F0}\t{snapshotMb:F1}\t{openMs:F0}\t{openReadBytes / 1048576.0:F1}\t{openSwapBytes / 1048576.0:F1}\t{reopened.EvictedPageCount}\t{(heap - resident) / rows}\t{reopened.GenerateReport().Split("indexResident=")[1]}\t{deleteMs:F0}\t{deleted}\t{deleteResident / 1048576.0:F1}"));
                }
            }
            finally
            {
                Directory.Delete(dir, recursive: true);
            }
        }

        return 0;
    }

    private static DatabaseDataSource Open(IStorageDevice device, bool verifyOnOpen = true)
        => new DatabaseDataSourceBuilder()
            .UseStorageDevice(device)
            .Configure(o =>
            {
                o.TieredMemoryBudgetBytes = 1 << 20;
                o.VerifyTieredPagesOnOpen = verifyOnOpen;
            })
            .RegisterTable<Guid, ReproMsg>()
            .Build();

    private static double SumMb(string dir, string pattern)
    {
        long total = 0;
        foreach (string f in Directory.GetFiles(dir, pattern))
        {
            total += new FileInfo(f).Length;
        }

        return total / 1048576.0;
    }

    private sealed class CountingDevice(IStorageDevice inner) : IStorageDevice
    {
        private long _bytesRead;
        private long _swapBytesWritten;

        public long BytesRead => Volatile.Read(ref _bytesRead);

        public long SwapBytesWritten => Volatile.Read(ref _swapBytesWritten);

        public bool FileExists(string relativePath) => inner.FileExists(relativePath);

        public IReadOnlyList<string> ListFiles() => inner.ListFiles();

        public void DeleteFile(string relativePath) => inner.DeleteFile(relativePath);

        public void MoveFile(string sourceRelativePath, string destinationRelativePath, bool overwrite)
            => inner.MoveFile(sourceRelativePath, destinationRelativePath, overwrite);

        public IStorageFile OpenFile(string relativePath, bool writable, bool truncate = false)
            => new CountingFile(inner.OpenFile(relativePath, writable, truncate), this, relativePath.StartsWith("tier_", StringComparison.Ordinal));

        public void Dispose() => inner.Dispose();

        private sealed class CountingFile(IStorageFile file, CountingDevice owner, bool isSwap) : IStorageFile
        {
            public long Length => file.Length;

            public int ReadAt(long offset, Span<byte> destination)
            {
                int read = file.ReadAt(offset, destination);
                _ = Interlocked.Add(ref owner._bytesRead, read);
                return read;
            }

            public void WriteAt(long offset, ReadOnlySpan<byte> source)
            {
                if (isSwap)
                {
                    _ = Interlocked.Add(ref owner._swapBytesWritten, source.Length);
                }

                file.WriteAt(offset, source);
            }

            public void SetLength(long length) => file.SetLength(length);

            public void Flush(bool flushToDisk) => file.Flush(flushToDisk);

            public void Dispose() => file.Dispose();
        }
    }
}

[Table("repro_msg", EvictionPolicy = TableEvictionPolicy.Tiered)]
[Index(nameof(Group), nameof(Seq), IsOrdered = true)]
[Index(nameof(ExpiresAt), IsOrdered = true)]
public partial struct ReproMsg
{
    [Key]
    public Guid Id { get; set; }

    public long Group { get; set; }

    public long Seq { get; set; }

    public long ExpiresAt { get; set; }

    public byte[] Payload { get; set; }
}
