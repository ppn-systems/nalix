// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using System.Globalization;
using Nalix.Abstractions.Primitives;

namespace Nalix.Database.Benchmarks;

/// <summary>
/// Cold-open profiler reproducing a chat-client workload (rooms x messages, encrypted, plain vs Tiered).
/// Each open runs in a fresh child process so process memory numbers are not polluted by seeding.
/// </summary>
/// <remarks>
/// Usage: <c>open-profile [messagesPerRoom] [rooms...]</c>. Child mode: <c>open-profile-child dir budget indexed encrypted</c>.
/// </remarks>
internal static class OpenProfile
{
    private const long TieredBudgetBytes = 8L * 1024L * 1024L;
    private const int OpenRepeats = 2;

    private static readonly string[] s_columns =
        ["rooms", "indexed", "encrypted", "budgetMB", "openMs", "baselineMB", "openWsMB", "idleWsMB", "managedMB", "report"];

    public static int Run(string[] args)
    {
        int messagesPerRoom = args.Length > 1 ? int.Parse(args[1], CultureInfo.InvariantCulture) : 400;
        int[] roomCounts = args.Length > 2
            ? Array.ConvertAll(args[2..], static s => int.Parse(s, CultureInfo.InvariantCulture))
            : [50, 200, 1000];

        string root = Path.Combine(Path.GetTempPath(), "nlxdb_openprofile_" + Guid.NewGuid().ToString("N"));
        _ = Directory.CreateDirectory(root);
        try
        {
            Console.WriteLine(string.Join('\t', s_columns));
            foreach (int rooms in roomCounts)
            {
                foreach (bool encrypted in (bool[])[true, false])
                {
                    foreach (bool indexed in (bool[])[true, false])
                    {
                        string dir = Path.Combine(root, string.Create(CultureInfo.InvariantCulture, $"r{rooms}_i{indexed}_e{encrypted}"));
                        Seed(dir, rooms, messagesPerRoom, indexed, encrypted);
                        foreach (long budget in (long[])[0L, TieredBudgetBytes])
                        {
                            string line = string.Empty;
                            for (int i = 0; i < OpenRepeats; i++)
                            {
                                line = RunChild(dir, budget, indexed, encrypted);
                            }

                            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"{rooms}\t{indexed}\t{encrypted}\t{budget / (1024 * 1024)}\t{line}"));
                        }
                    }
                }
            }
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
        }

        return 0;
    }

    public static int RunChildMode(string[] args)
    {
        string dir = args[1];
        long budget = long.Parse(args[2], CultureInfo.InvariantCulture);
        bool indexed = bool.Parse(args[3]);
        bool encrypted = bool.Parse(args[4]);

        using Process self = Process.GetCurrentProcess();
        double baselineMb = ToMb(self.WorkingSet64);

        long start = Stopwatch.GetTimestamp();
        using DatabaseDataSource db = Build(dir, budget, indexed, encrypted);
        double openMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;

        self.Refresh();
        double openWsMb = ToMb(self.WorkingSet64);
        double managedMb = ToMb(GC.GetTotalMemory(forceFullCollection: true));
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        self.Refresh();
        double idleWsMb = ToMb(self.WorkingSet64);

        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"{openMs:F0}\t{baselineMb:F0}\t{openWsMb:F0}\t{idleWsMb:F0}\t{managedMb:F0}\t{db.GenerateReport()}"));
        return 0;
    }

    private static void Seed(string dir, int rooms, int messagesPerRoom, bool indexed, bool encrypted)
    {
        using DatabaseDataSource db = Build(dir, 0L, indexed, encrypted);
        ulong nextId = 1UL;
        for (uint room = 1U; room <= (uint)rooms; room++)
        {
            (ulong FirstId, uint Room, int Count, bool Indexed) state = (nextId, room, messagesPerRoom, indexed);
            _ = db.ExecuteTransaction(state, static (tx, s) =>
            {
                for (int m = 0; m < s.Count; m++)
                {
                    ulong id = s.FirstId + (ulong)m;
                    long sentAt = 1_700_000_000_000L + (long)id * 1000L;
                    string sender = string.Create(CultureInfo.InvariantCulture, $"user_{(id * 7919UL) % 500UL:D4}");
                    string content = string.Create(CultureInfo.InvariantCulture, $"msg {id} in room {s.Room}: lorem ipsum dolor sit amet, consectetur adipiscing elit {id * 31UL:X}");
                    if (s.Indexed)
                    {
                        _ = tx.Table<ulong, ChatMessageRow>().Insert(new ChatMessageRow
                        {
                            Id = id,
                            RoomId = s.Room,
                            SentAtUnixMs = sentAt,
                            Sender = sender,
                            Content = content
                        });
                    }
                    else
                    {
                        _ = tx.Table<ulong, ChatMessageNoIndexRow>().Insert(new ChatMessageNoIndexRow
                        {
                            Id = id,
                            RoomId = s.Room,
                            SentAtUnixMs = sentAt,
                            Sender = sender,
                            Content = content
                        });
                    }
                }
            });
            nextId += (ulong)messagesPerRoom;
        }

        _ = db.CreateSnapshot(pruneWalSegments: true);
    }

    private static DatabaseDataSource Build(string dir, long budget, bool indexed, bool encrypted)
    {
        DatabaseDataSourceBuilder builder = new DatabaseDataSourceBuilder()
            .Configure(opts => opts.TieredMemoryBudgetBytes = budget)
            .UseDirectory(dir);
        if (encrypted)
        {
            _ = builder.UseEncryption(CreateKey());
        }

        _ = indexed
            ? builder.RegisterTable<ulong, ChatMessageRow>()
            : builder.RegisterTable<ulong, ChatMessageNoIndexRow>();
        return builder.Build();
    }

    private static string RunChild(string dir, long budget, bool indexed, bool encrypted)
    {
        string processPath = System.Environment.ProcessPath ?? throw new InvalidOperationException("Process path unavailable.");
        ProcessStartInfo psi = new(processPath)
        {
            RedirectStandardOutput = true,
            UseShellExecute = false
        };

        string entry = typeof(OpenProfile).Assembly.Location;
        if (Path.GetFileNameWithoutExtension(processPath).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            psi.ArgumentList.Add(entry);
        }

        psi.ArgumentList.Add("open-profile-child");
        psi.ArgumentList.Add(dir);
        psi.ArgumentList.Add(budget.ToString(CultureInfo.InvariantCulture));
        psi.ArgumentList.Add(indexed.ToString());
        psi.ArgumentList.Add(encrypted.ToString());

        using Process child = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start child process.");
        string output = child.StandardOutput.ReadToEnd().Trim();
        child.WaitForExit();
        return output;
    }

    private static Bytes32 CreateKey()
    {
        byte[] raw = new byte[Bytes32.Size];
        for (int i = 0; i < raw.Length; i++)
        {
            raw[i] = (byte)(i + 1);
        }

        return new Bytes32(raw);
    }

    private static double ToMb(long bytes) => bytes / (1024.0 * 1024.0);
}
