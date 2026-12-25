// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using System.Globalization;

namespace Nalix.SDK.Benchmarks;

/// <summary>Times one operation on one or several threads and prints a row: ns and bytes per operation.</summary>
internal static class Measure
{
    private const int MeasureMs = 400;
    private const int WarmupMs = 300;

    /// <summary>Runs the operation that <paramref name="create"/> builds for each of <paramref name="threads"/> threads.</summary>
    internal static void Row(string name, int threads, Func<int, Action> create)
    {
        if (Skips(name))
        {
            return;
        }

        Action[] operations = new Action[threads];
        for (int i = 0; i < threads; i++)
        {
            operations[i] = create(i);
        }

        // Twice: the first run warms up the tiered JIT.
        _ = Run(operations, WarmupMs);
        Thread.Sleep(200);
        _ = Run(operations, WarmupMs);
        (long count, double seconds, long bytes) = Run(operations, MeasureMs);

        // With several threads the figure is the time per operation per thread, as for one.
        Print(name, threads, seconds * 1e9 * threads / count, (double)bytes / count);
    }

    /// <summary>
    /// NALIX_BENCH_ROW=&lt;text&gt; measures only the rows whose name contains the text, to repeat a close one cheaply.
    /// </summary>
    internal static bool Skips(string name)
        => System.Environment.GetEnvironmentVariable("NALIX_BENCH_ROW") is { Length: > 0 } only
            && !name.Contains(only, StringComparison.Ordinal);

    internal static void Print(string name, int threads, double nanoseconds, double bytes, string? more = null)
        => Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{name}\t{threads}\t{nanoseconds:F1}\t{bytes:F1}")
            + (more is null ? string.Empty : "\t" + more));

    private static (long Count, double Seconds, long Bytes) Run(Action[] operations, int milliseconds)
    {
        using Barrier barrier = new(operations.Length);
        long total = 0;
        long bytes = 0;
        double seconds = 0;
        Thread[] threads = new Thread[operations.Length];

        for (int t = 0; t < threads.Length; t++)
        {
            Action operation = operations[t];
            threads[t] = new Thread(() =>
            {
                barrier.SignalAndWait();
                long allocated = GC.GetAllocatedBytesForCurrentThread();
                long started = Stopwatch.GetTimestamp();
                long end = started + (Stopwatch.Frequency * milliseconds / 1000);
                long count = 0;
                do
                {
                    for (int i = 0; i < 64; i++)
                    {
                        operation();
                    }

                    count += 64;
                }
                while (Stopwatch.GetTimestamp() < end);

                double elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
                _ = Interlocked.Add(ref total, count);
                _ = Interlocked.Add(ref bytes, GC.GetAllocatedBytesForCurrentThread() - allocated);
                lock (barrier)
                {
                    seconds = Math.Max(seconds, elapsed);
                }
            });
            threads[t].Start();
        }

        foreach (Thread thread in threads)
        {
            thread.Join();
        }

        return (total, seconds, bytes);
    }
}
