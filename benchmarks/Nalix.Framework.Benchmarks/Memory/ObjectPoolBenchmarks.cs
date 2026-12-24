using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BenchmarkDotNet.Attributes;
using Nalix.Abstractions;
using Nalix.Environment.Configuration;
using Nalix.Framework.Memory.Objects;
using Nalix.Framework.Options;
using Nalix.Benchmarks.Shared;
using Nalix.Benchmarks.Shared.Helpers;

namespace Nalix.Framework.Benchmarks.Memory;

[Config(typeof(NalixBenchmarkConfig))]
public class ObjectPoolBenchmarks
{
    private ObjectPoolManager _poolManager = null!;
    private ObjectPoolManager _threadCacheManager = null!;
    private ObjectPoolManager _reportManager = null!;
    private ArrayBufferWriter<byte> _reportBuffer = null!;
    private Utf8JsonWriter _reportWriter = null!;


    /// <summary>Base of the pooled types that fill the manager <see cref="WriteReportData"/> reports on.</summary>
    public class ReportPoolable : IPoolable
    {
        public void ResetForPool()
        {
        }
    }

    public sealed class Pooled00 : ReportPoolable;
    public sealed class Pooled01 : ReportPoolable;
    public sealed class Pooled02 : ReportPoolable;
    public sealed class Pooled03 : ReportPoolable;
    public sealed class Pooled04 : ReportPoolable;
    public sealed class Pooled05 : ReportPoolable;
    public sealed class Pooled06 : ReportPoolable;
    public sealed class Pooled07 : ReportPoolable;
    public sealed class Pooled08 : ReportPoolable;
    public sealed class Pooled09 : ReportPoolable;
    public sealed class Pooled10 : ReportPoolable;
    public sealed class Pooled11 : ReportPoolable;
    public sealed class Pooled12 : ReportPoolable;
    public sealed class Pooled13 : ReportPoolable;
    public sealed class Pooled14 : ReportPoolable;
    public sealed class Pooled15 : ReportPoolable;
    public sealed class Pooled16 : ReportPoolable;
    public sealed class Pooled17 : ReportPoolable;
    public sealed class Pooled18 : ReportPoolable;
    public sealed class Pooled19 : ReportPoolable;
    public sealed class Pooled20 : ReportPoolable;
    public sealed class Pooled21 : ReportPoolable;
    public sealed class Pooled22 : ReportPoolable;
    public sealed class Pooled23 : ReportPoolable;
    public sealed class Pooled24 : ReportPoolable;
    public sealed class Pooled25 : ReportPoolable;
    public sealed class Pooled26 : ReportPoolable;
    public sealed class Pooled27 : ReportPoolable;
    public sealed class Pooled28 : ReportPoolable;
    public sealed class Pooled29 : ReportPoolable;
    public sealed class Pooled30 : ReportPoolable;
    public sealed class Pooled31 : ReportPoolable;
    public sealed class Pooled32 : ReportPoolable;
    public sealed class Pooled33 : ReportPoolable;
    public sealed class Pooled34 : ReportPoolable;
    public sealed class Pooled35 : ReportPoolable;
    public sealed class Pooled36 : ReportPoolable;
    public sealed class Pooled37 : ReportPoolable;
    public sealed class Pooled38 : ReportPoolable;
    public sealed class Pooled39 : ReportPoolable;
    public sealed class Pooled40 : ReportPoolable;
    public sealed class Pooled41 : ReportPoolable;
    public sealed class Pooled42 : ReportPoolable;
    public sealed class Pooled43 : ReportPoolable;
    public sealed class Pooled44 : ReportPoolable;
    public sealed class Pooled45 : ReportPoolable;
    public sealed class Pooled46 : ReportPoolable;
    public sealed class Pooled47 : ReportPoolable;
    public sealed class Pooled48 : ReportPoolable;
    public sealed class Pooled49 : ReportPoolable;

    public class SamplePoolable : IPoolable
    {
        public int Value1 { get; set; }
        public string? Value2 { get; set; }

        public void ResetForPool()
        {
            Value1 = 0;
            Value2 = null;
        }
    }

    [GlobalSetup]
    public void Setup()
    {
        // Disable trimming to avoid scheduling recurring jobs that depend on TaskManager/InstanceManager
        var options = ConfigurationManager.Instance.Get<ObjectPoolOptions>();
        options.EnableObjectTrimming = false;
        options.EnableDiagnostics = false;
        options.EnableLeakDetection = false;

        _poolManager = new ObjectPoolManager(options);

        // Preallocate (warmup) to ensure the pool has cached instances ready
        var obj = _poolManager.Get<SamplePoolable>();
        _poolManager.Return(obj);

        _threadCacheManager = new ObjectPoolManager(new ObjectPoolOptions { EnableObjectTrimming = false, ThreadCacheDepth = 1 });
        _threadCacheManager.Return(_threadCacheManager.Get<SamplePoolable>());

        _reportManager = new ObjectPoolManager(options);
        RentReportTypes(_reportManager);
        _reportBuffer = new ArrayBufferWriter<byte>(64 * 1024);
        _reportWriter = new Utf8JsonWriter(_reportBuffer);
    }

    private static void RentReportTypes(ObjectPoolManager manager)
    {
        Rent<Pooled00>(manager);
        Rent<Pooled01>(manager);
        Rent<Pooled02>(manager);
        Rent<Pooled03>(manager);
        Rent<Pooled04>(manager);
        Rent<Pooled05>(manager);
        Rent<Pooled06>(manager);
        Rent<Pooled07>(manager);
        Rent<Pooled08>(manager);
        Rent<Pooled09>(manager);
        Rent<Pooled10>(manager);
        Rent<Pooled11>(manager);
        Rent<Pooled12>(manager);
        Rent<Pooled13>(manager);
        Rent<Pooled14>(manager);
        Rent<Pooled15>(manager);
        Rent<Pooled16>(manager);
        Rent<Pooled17>(manager);
        Rent<Pooled18>(manager);
        Rent<Pooled19>(manager);
        Rent<Pooled20>(manager);
        Rent<Pooled21>(manager);
        Rent<Pooled22>(manager);
        Rent<Pooled23>(manager);
        Rent<Pooled24>(manager);
        Rent<Pooled25>(manager);
        Rent<Pooled26>(manager);
        Rent<Pooled27>(manager);
        Rent<Pooled28>(manager);
        Rent<Pooled29>(manager);
        Rent<Pooled30>(manager);
        Rent<Pooled31>(manager);
        Rent<Pooled32>(manager);
        Rent<Pooled33>(manager);
        Rent<Pooled34>(manager);
        Rent<Pooled35>(manager);
        Rent<Pooled36>(manager);
        Rent<Pooled37>(manager);
        Rent<Pooled38>(manager);
        Rent<Pooled39>(manager);
        Rent<Pooled40>(manager);
        Rent<Pooled41>(manager);
        Rent<Pooled42>(manager);
        Rent<Pooled43>(manager);
        Rent<Pooled44>(manager);
        Rent<Pooled45>(manager);
        Rent<Pooled46>(manager);
        Rent<Pooled47>(manager);
        Rent<Pooled48>(manager);
        Rent<Pooled49>(manager);
    }

    private static void Rent<T>(ObjectPoolManager manager) where T : IPoolable, new() => manager.Return(manager.Get<T>());

    [Benchmark(Baseline = true)]
    public SamplePoolable RawAllocation()
    {
        return new SamplePoolable { Value1 = 42, Value2 = "baseline" };
    }

    [Benchmark]
    public void RentAndReturn_ObjectPool()
    {
        var obj = _poolManager.Get<SamplePoolable>();
        obj.Value1 = 42;
        obj.Value2 = "pooled";
        _poolManager.Return(obj);
    }

    /// <summary><see cref="RentAndReturn_ObjectPool"/> with one thread-local slot per type.</summary>
    [Benchmark]
    public void RentAndReturn_ObjectPool_ThreadCache()
    {
        var obj = _threadCacheManager.Get<SamplePoolable>();
        obj.Value1 = 42;
        obj.Value2 = "pooled";
        _threadCacheManager.Return(obj);
    }

    private const int Workers = 4;
    private const int PerWorker = 10_000;

    /// <summary>Four threads renting and returning at once: every packet and lease on a multi-core server.</summary>
    [Benchmark(OperationsPerInvoke = Workers * PerWorker)]
    public void RentAndReturn_ObjectPool_Parallel()
        => _ = Parallel.For(0, Workers, _ =>
        {
            for (int i = 0; i < PerWorker; i++)
            {
                SamplePoolable obj = _poolManager.Get<SamplePoolable>();
                obj.Value1 = i;
                _poolManager.Return(obj);
            }
        });

    /// <summary><see cref="RentAndReturn_ObjectPool_Parallel"/> with one thread-local slot per type.</summary>
    [Benchmark(OperationsPerInvoke = Workers * PerWorker)]
    public void RentAndReturn_ObjectPool_ThreadCache_Parallel()
        => _ = Parallel.For(0, Workers, _ =>
        {
            for (int i = 0; i < PerWorker; i++)
            {
                SamplePoolable obj = _threadCacheManager.Get<SamplePoolable>();
                obj.Value1 = i;
                _threadCacheManager.Return(obj);
            }
        });

    /// <summary>
    /// A type rented and never returned (a client's responses are handed to its caller): the pool stays empty.
    /// </summary>
    [Benchmark]
    public SamplePoolable Rent_NeverReturned() => _poolManager.Get<SamplePoolable>();

    private const int ParallelMisses = 48_000;

    /// <summary><see cref="Rent_NeverReturned"/> on every processor at once: the miss path under contention.</summary>
    [Benchmark(OperationsPerInvoke = ParallelMisses)]
    public void Rent_NeverReturned_Parallel()
    {
        int threads = System.Environment.ProcessorCount;
        _ = Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, worker =>
        {
            for (int i = 0; i < ParallelMisses / threads; i++)
            {
                _ = _poolManager.Get<SamplePoolable>();
            }
        });
    }

    /// <summary>One report of a server with 50 pooled types.</summary>
    [Benchmark]
    public int WriteReportData()
    {
        _reportBuffer.ResetWrittenCount();
        _reportWriter.Reset();
        _reportManager.WriteReportData(_reportWriter);
        _reportWriter.Flush();
        return _reportBuffer.WrittenCount;
    }

    private const int ParallelReports = 400;
    private (ArrayBufferWriter<byte> Buffer, Utf8JsonWriter Writer)[] _parallelWriters = null!;

    [GlobalSetup(Target = nameof(WriteReportData_Parallel))]
    public void SetupParallelReports()
    {
        this.Setup();
        _parallelWriters = new (ArrayBufferWriter<byte>, Utf8JsonWriter)[System.Environment.ProcessorCount];
        for (int i = 0; i < _parallelWriters.Length; i++)
        {
            ArrayBufferWriter<byte> buffer = new(64 * 1024);
            _parallelWriters[i] = (buffer, new Utf8JsonWriter(buffer));
        }
    }

    /// <summary><see cref="WriteReportData"/> on every processor at once, each with its own writer.</summary>
    [Benchmark(OperationsPerInvoke = ParallelReports)]
    public void WriteReportData_Parallel()
    {
        int threads = System.Environment.ProcessorCount;
        _ = Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, worker =>
        {
            (ArrayBufferWriter<byte> buffer, Utf8JsonWriter writer) = _parallelWriters[worker];
            for (int i = 0; i < ParallelReports / threads; i++)
            {
                buffer.ResetWrittenCount();
                writer.Reset();
                _reportManager.WriteReportData(writer);
                writer.Flush();
            }
        });
    }
}

/// <summary>
/// Threads that only rent and as many that only return, a bounded ring between each pair: a lease rented on the
/// receive thread and returned on a worker.
/// </summary>
[Config(typeof(NalixBenchmarkConfig))]
public class ObjectPoolHandoffBenchmarks
{
    private const int PerPair = 200_000;
    private const int RingSize = 64;

    private ObjectPoolManager _manager = null!;
    private WorkerThreads _threads = null!;
    private ObjectPoolBenchmarks.SamplePoolable?[][] _rings = null!;

    [ParamsSource(nameof(PairCounts))]
    public int Pairs;

    public static IEnumerable<int> PairCounts => new[] { 1, Math.Max(1, System.Environment.ProcessorCount / 2) }.Distinct();

    [GlobalSetup]
    public void Setup()
    {
        _manager = new ObjectPoolManager(new ObjectPoolOptions { EnableObjectTrimming = false });
        _ = _manager.Prealloc<ObjectPoolBenchmarks.SamplePoolable>(512);
        _rings = new ObjectPoolBenchmarks.SamplePoolable?[this.Pairs][];
        for (int i = 0; i < this.Pairs; i++)
        {
            _rings[i] = new ObjectPoolBenchmarks.SamplePoolable?[RingSize];
        }

        _threads = new WorkerThreads(this.Pairs * 2, this.Work);
    }

    [GlobalCleanup]
    public void Cleanup() => _threads.Dispose();

    /// <summary>Time per object rented on one thread and returned on another, over all pairs together.</summary>
    [Benchmark(OperationsPerInvoke = PerPair)]
    public void RentHereReturnThere() => _threads.Run();

    private void Work(int index)
    {
        ObjectPoolBenchmarks.SamplePoolable?[] ring = _rings[index / 2];
        SpinWait spin = default;
        for (int i = 0; i < PerPair; i++)
        {
            ref ObjectPoolBenchmarks.SamplePoolable? slot = ref ring[i % RingSize];
            if ((index & 1) == 0)
            {
                ObjectPoolBenchmarks.SamplePoolable rented = _manager.Get<ObjectPoolBenchmarks.SamplePoolable>();
                while (Volatile.Read(ref slot) != null)
                {
                    spin.SpinOnce(-1);
                }

                Volatile.Write(ref slot, rented);
            }
            else
            {
                ObjectPoolBenchmarks.SamplePoolable? received;
                while ((received = Volatile.Read(ref slot)) == null)
                {
                    spin.SpinOnce(-1);
                }

                Volatile.Write(ref slot, null);
                _manager.Return(received);
            }
        }
    }
}
