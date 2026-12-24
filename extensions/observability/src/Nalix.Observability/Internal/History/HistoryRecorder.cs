// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Text.Json;
using Nalix.Environment.Memory;
using Nalix.Framework.Injection;
using Nalix.Framework.Options;
using Nalix.Framework.Tasks;
using Nalix.Observability.Contracts;

namespace Nalix.Observability.Internal.History;

/// <summary>
/// Samples the configured subsystems on a recurring job and appends their numeric fields to the day file.
/// </summary>
/// <remarks>
/// Per tick: one <see cref="ObservationWriter.Write"/> into a pooled buffer, one forward-only
/// <see cref="Utf8JsonReader"/> pass that builds metric paths in a reused char buffer (no strings for known
/// metrics), and one file write. Nothing is retained in memory beyond the column table and the last values.
/// A metric that a tick does not record (a section that is gone or failed, a JSON <c>null</c>, a rate that cannot
/// be computed) is written as unknown. Fields whose name ends in <c>Ticks</c> are points in time, not
/// measurements, and are not recorded.
/// </remarks>
internal sealed class HistoryRecorder : IDisposable
{
    private const string RecurringName = "observability.history";

    private readonly HistoryWriter _writer;

    // Serializes Sample with Dispose: cancelling the recurring job does not wait for a tick already running, and a
    // tick that reached the writer after Dispose would reopen the day file and leave it open.
    private readonly Lock _gate = new();
    private bool _disposed;
    private readonly RuntimeObservationTargets _targets;
    private readonly int _retentionDays;
    private char[] _path = new char[256];
    private IDisposable? _job;
    private DateOnly _lastRetentionDay;
    private double _cpuMs = double.NaN;
    private double _cores = double.NaN;
    private double _allocated = double.NaN;
    private double _collections = double.NaN;
    private double _bufferRents = double.NaN;
    private double _bufferBytesRented = double.NaN;
    private double _dispatchExecutions = double.NaN;
    private double _dispatchErrors = double.NaN;
    private double _prevCpuMs = double.NaN;
    private double _prevAllocated = double.NaN;
    private double _prevCollections = double.NaN;
    private double _prevBufferRents = double.NaN;
    private double _prevBufferBytesRented = double.NaN;
    private double _prevDispatchExecutions = double.NaN;
    private double _prevDispatchErrors = double.NaN;
    private long? _prevClock;

    internal HistoryRecorder(ObservabilityOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Directory = options.HistoryDirectory;
        Interval = options.HistoryInterval < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : options.HistoryInterval;
        _targets = options.HistoryTargets;
        _retentionDays = Math.Max(1, options.HistoryRetentionDays);
        _writer = new HistoryWriter(Directory);
    }

    /// <summary>Gets the recorder started by <c>UseObservability</c>, or <see langword="null"/> when history is off.</summary>
    public static HistoryRecorder? Current { get; private set; }

    /// <summary>Gets the directory holding the day files.</summary>
    public string Directory { get; }

    /// <summary>Gets the recording interval.</summary>
    public TimeSpan Interval { get; }

    /// <summary>Gets the number of days kept.</summary>
    public int RetentionDays => _retentionDays;

    /// <summary>Creates a recorder, schedules its recurring job and makes it <see cref="Current"/> (replacing any previous one).</summary>
    public static void Start(ObservabilityOptions options)
    {
        Current?.Dispose();
        Current = new HistoryRecorder(options);
        Current.SCHEDULE();
    }

    private void SCHEDULE()
    {
        _job = InstanceManager.Instance.GetOrCreateInstance<TaskManager>().ScheduleRecurring(
            name: RecurringName,
            interval: Interval,
            work: _ =>
            {
                Sample(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                return ValueTask.CompletedTask;
            },
            options: new RecurringOptions
            {
                NonReentrant = true,
                Tag = TaskNaming.Tags.Service,
                BackoffCap = TimeSpan.FromMinutes(1),
                ExecutionTimeout = TimeSpan.FromSeconds(5),
            });
    }

    /// <summary>Takes one sample at <paramref name="unixMs"/> and appends it.</summary>
    public void Sample(long unixMs) => this.Sample(unixMs, System.Environment.TickCount64);

    /// <summary>Takes one sample with both times given.</summary>
    /// <param name="unixMs">The wall clock time of the sample, Unix milliseconds.</param>
    /// <param name="monotonicMs">The same moment on a monotonic clock, in milliseconds; rates are computed from it.</param>
    internal void Sample(long unixMs, long monotonicMs)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            PRUNE(HistoryFormat.DayOf(unixMs));

            using BufferLease payload = ObservationWriter.Write(_targets, out _);
            _writer.Begin(unixMs, monotonicMs);
            _cpuMs = _cores = _allocated = double.NaN;
            _bufferRents = _bufferBytesRented = _dispatchExecutions = _dispatchErrors = double.NaN;
            _collections = double.NaN;

            FLATTEN(payload.Span);
            DERIVE(monotonicMs);
            _writer.End();
        }
    }

    public void Dispose()
    {
        _job?.Dispose();
        _job = null;

        // Waits for a sample that is already running, then stops later ones from touching the file.
        lock (_gate)
        {
            _disposed = true;
            _writer.Dispose();
        }

        if (ReferenceEquals(Current, this))
        {
            Current = null;
        }
    }

    // Walks the JSON once; numeric fields of objects become "Section.Child.Field". Arrays are skipped.
    private void FLATTEN(ReadOnlySpan<byte> json)
    {
        Utf8JsonReader reader = new(json, new JsonReaderOptions { MaxDepth = 64 });
        Span<int> stack = stackalloc int[64];
        int depth = 0;
        int length = 0;
        int nameStart = 0;
        int nameLength = 0;

        while (reader.Read())
        {
            switch (reader.TokenType)
            {
                case JsonTokenType.PropertyName:
                    nameStart = length == 0 ? 0 : length + 1;
                    nameLength = APPEND_NAME(ref reader, nameStart, length);
                    break;

                case JsonTokenType.StartObject:
                    if (depth < stack.Length)
                    {
                        stack[depth++] = length;
                    }

                    // The root object has no name; nested objects extend the path with their property name.
                    if (depth > 1)
                    {
                        length = nameStart + nameLength;
                    }

                    break;

                case JsonTokenType.EndObject:
                    if (depth > 0)
                    {
                        length = stack[--depth];
                    }

                    break;

                case JsonTokenType.StartArray:
                    reader.Skip();
                    break;

                case JsonTokenType.Number:
                    if (reader.TryGetDouble(out double value))
                    {
                        RECORD(_path.AsSpan(0, nameStart + nameLength), value);
                    }

                    break;

                case JsonTokenType.True:
                case JsonTokenType.False:
                case JsonTokenType.String:
                case JsonTokenType.Null:
                case JsonTokenType.None:
                case JsonTokenType.EndArray:
                case JsonTokenType.Comment:
                default:
                    break;
            }
        }
    }

    // Writes "<prefix>.<name>" (or "<name>" at the root) into the path buffer and returns the name length.
    private int APPEND_NAME(ref Utf8JsonReader reader, int nameStart, int prefixLength)
    {
        int max = reader.HasValueSequence ? checked((int)reader.ValueSequence.Length) : reader.ValueSpan.Length;
        if (_path.Length < nameStart + max)
        {
            Array.Resize(ref _path, Math.Max(_path.Length * 2, nameStart + max));
        }

        if (prefixLength > 0)
        {
            _path[prefixLength] = '.';
        }

        return reader.CopyString(_path.AsSpan(nameStart));
    }

    private void RECORD(ReadOnlySpan<char> path, double value)
    {
        // A point in time (e.g. ObjectPools.LastHealthCheckTicks) is not a measurement to average.
        if (path.EndsWith("Ticks", StringComparison.Ordinal))
        {
            return;
        }

        _writer.Write(path, value);

        if (path.SequenceEqual("Process.CpuTimeMs"))
        {
            _cpuMs = value;
        }
        else if (path.SequenceEqual("Process.ProcessorCount"))
        {
            _cores = value;
        }
        else if (path.SequenceEqual("Process.TotalAllocatedBytes"))
        {
            _allocated = value;
        }
        else if (path.SequenceEqual("Process.Gen0Collections"))
        {
            // GC.CollectionCount(0) already counts every collection, since a gen1 or gen2 GC also collects gen0.
            // Adding the gen1 and gen2 counts on top counted one full GC three times.
            _collections = value;
        }
        else if (path.SequenceEqual("Buffers.RentCount"))
        {
            _bufferRents = value;
        }
        else if (path.SequenceEqual("Buffers.TotalBytesRented"))
        {
            _bufferBytesRented = value;
        }
        else if (path.SequenceEqual("Dispatch.PipelineMetrics.TotalExecutions"))
        {
            _dispatchExecutions = value;
        }
        else if (path.SequenceEqual("Dispatch.PipelineMetrics.TotalErrors"))
        {
            _dispatchErrors = value;
        }
    }

    // Rates derived from cumulative counters, so history charts show CPU % rather than CPU time.
    // The interval is monotonic: a correction of the wall clock must not change a rate.
    private void DERIVE(long monotonicMs)
    {
        double elapsed = _prevClock is long previous ? monotonicMs - previous : 0;
        bool hasPrevious = elapsed > 0;

        if (hasPrevious && !double.IsNaN(_cpuMs) && _cores > 0 && _cpuMs >= _prevCpuMs)
        {
            _writer.Write("Process.CpuPercent", Math.Clamp((_cpuMs - _prevCpuMs) / (elapsed * _cores) * 100, 0, 100));
        }

        if (hasPrevious && !double.IsNaN(_allocated) && _allocated >= _prevAllocated)
        {
            _writer.Write("Process.AllocationBytesPerSecond", (_allocated - _prevAllocated) * 1000 / elapsed);
        }

        if (hasPrevious && !double.IsNaN(_collections) && _collections >= _prevCollections)
        {
            _writer.Write("Process.GcPerSecond", (_collections - _prevCollections) * 1000 / elapsed);
        }

        if (hasPrevious && !double.IsNaN(_bufferRents) && _bufferRents >= _prevBufferRents)
        {
            _writer.Write("Buffers.RentsPerSecond", (_bufferRents - _prevBufferRents) * 1000 / elapsed);
        }

        if (hasPrevious && !double.IsNaN(_bufferBytesRented) && _bufferBytesRented >= _prevBufferBytesRented)
        {
            _writer.Write("Buffers.BytesRentedPerSecond", (_bufferBytesRented - _prevBufferBytesRented) * 1000 / elapsed);
        }

        if (hasPrevious && !double.IsNaN(_dispatchExecutions) && _dispatchExecutions >= _prevDispatchExecutions)
        {
            _writer.Write("Dispatch.ExecutionsPerSecond", (_dispatchExecutions - _prevDispatchExecutions) * 1000 / elapsed);
        }

        if (hasPrevious && !double.IsNaN(_dispatchErrors) && _dispatchErrors >= _prevDispatchErrors)
        {
            _writer.Write("Dispatch.ErrorsPerSecond", (_dispatchErrors - _prevDispatchErrors) * 1000 / elapsed);
        }

        _prevCpuMs = _cpuMs;
        _prevAllocated = _allocated;
        _prevCollections = _collections;
        _prevBufferRents = _bufferRents;
        _prevBufferBytesRented = _bufferBytesRented;
        _prevDispatchExecutions = _dispatchExecutions;
        _prevDispatchErrors = _dispatchErrors;
        _prevClock = monotonicMs;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1031:Do not catch general exception types",
        Justification = "Retention is best-effort; a file that cannot be deleted is retried the next day.")]
    private void PRUNE(DateOnly today)
    {
        if (today == _lastRetentionDay)
        {
            return;
        }

        _lastRetentionDay = today;
        if (!System.IO.Directory.Exists(Directory))
        {
            return;
        }

        // A retention longer than the calendar ("keep everything", e.g. int.MaxValue) keeps every file; computing
        // its oldest day would go below DateOnly.MinValue and throw on the first sample of each day.
        if (_retentionDays - 1 >= today.DayNumber)
        {
            return;
        }

        DateOnly oldest = today.AddDays(-(_retentionDays - 1));
        foreach (string file in System.IO.Directory.EnumerateFiles(Directory, "*" + HistoryFormat.Extension))
        {
            if (HistoryFormat.TryParseDay(file, out DateOnly day) && day < oldest)
            {
                try
                {
                    File.Delete(file);
                }
                catch
                {
                    // Retried on the next day change.
                }
            }
        }
    }
}
