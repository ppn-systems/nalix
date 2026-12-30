// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Configs;
using BenchmarkDotNet.Diagnosers;
using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Benchmarks;

internal sealed class DatabaseBenchmarkConfig : ManualConfig
{
    public DatabaseBenchmarkConfig()
    {
        _ = this.AddDiagnoser(MemoryDiagnoser.Default);
        _ = this.AddColumn(StatisticColumn.P95);
    }
}

[Table("bench_accounts")]
public partial struct BenchAccount
{
    [Key]
    public ulong Id { get; set; }

    [Index(IsUnique = true)]
    public string Handle { get; set; }

    [Index(IsOrdered = true)]
    public long Balance { get; set; }

    public uint ShardId { get; set; }
}

[Config(typeof(DatabaseBenchmarkConfig))]
public class DatabaseLookupBenchmarks : IDisposable
{
    private DatabaseDataSource _db = null!;
    private BenchAccount[] _top10Buffer = null!;

    [GlobalSetup]
    public void Setup()
    {
        _top10Buffer = new BenchAccount[10];
        _db = new DatabaseDataSourceBuilder()
            .UseVolatileMemory()
            .RegisterTable<ulong, BenchAccount>()
            .Build();

        _ = _db.ExecuteTransaction(static tx =>
        {
            TableSet<ulong, BenchAccount> accounts = tx.Table<ulong, BenchAccount>();
            for (ulong i = 1UL; i <= 10_000UL; i++)
            {
                _ = accounts.Insert(new BenchAccount
                {
                    Id = i,
                    Handle = $"player_{i}",
                    Balance = (long)(i * 100UL),
                    ShardId = (uint)(i & 15UL)
                });
            }
        });
    }

    [GlobalCleanup]
    public void Cleanup() => this.Dispose();

    public void Dispose()
    {
        this.Dispose(true);
        GC.SuppressFinalize(this);
    }

    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            _db?.Dispose();
        }
    }

    [Benchmark(Baseline = true)]
    public long Read_TryFindByKey()
        => _db.Read(static snap =>
        {
            _ = snap.TryFindByKey<ulong, BenchAccount>(5000UL, out BenchAccount row);
            return row.Balance;
        });

    [Benchmark]
    public ulong Read_TryFindByUniqueIndex_Handle()
        => _db.Read(static snap =>
        {
            _ = snap.TryFindByUniqueIndex<ulong, BenchAccount, string>(BenchAccount.IndexByHandle, "player_5000", out BenchAccount row);
            return row.Id;
        });

    [Benchmark]
    public long Read_QueryRange_OrderedIndex_50Rows()
        => _db.Read(static snap =>
        {
            long sum = 0L;
            foreach (BenchAccount row in snap.QueryRange<ulong, BenchAccount, long>(BenchAccount.IndexByBalance, 500_000L, 505_000L))
            {
                sum += row.Balance;
            }

            return sum;
        });

    [Benchmark]
    public long Read_QueryTop10_OrderedIndex()
        => _db.Read(_top10Buffer, static (snap, buffer) =>
        {
            int count = snap.QueryTop<ulong, BenchAccount, long>(BenchAccount.IndexByBalance, buffer, descending: true);
            return count > 0 ? buffer[0].Balance : 0L;
        });
}
