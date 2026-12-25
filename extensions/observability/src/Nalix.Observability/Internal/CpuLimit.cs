// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Observability.Internal;

/// <summary>
/// How many cores the process may use: its processors, or less under a CPU quota. A quota can be changed while the
/// process runs, so it is read again, at most once a minute.
/// </summary>
internal sealed class CpuLimit
{
    private static readonly TimeSpan s_maxAge = TimeSpan.FromMinutes(1);

    private readonly int _processors;
    private readonly Func<double?> _quota;
    private readonly TimeProvider _clock;
    private long _readAt;
    private double _cores;

    public CpuLimit(int processors, Func<double?> quota, TimeProvider clock)
    {
        _processors = processors;
        _quota = quota;
        _clock = clock;
        _readAt = clock.GetTimestamp();
        _cores = this.READ();
    }

    /// <summary>The limit of this process. Only Linux has control groups.</summary>
    public static CpuLimit OfThisProcess() => new(
        System.Environment.ProcessorCount,
        static () => OperatingSystem.IsLinux() ? CgroupCpuQuota.Read("/proc/self") : null,
        TimeProvider.System);

    /// <summary>Gets the limit in cores, which may be a fraction.</summary>
    public double Cores
    {
        get
        {
            long readAt = Volatile.Read(ref _readAt);
            long now = _clock.GetTimestamp();

            // One caller reads; the others take the last value meanwhile.
            if (_clock.GetElapsedTime(readAt, now) >= s_maxAge && Interlocked.CompareExchange(ref _readAt, now, readAt) == readAt)
            {
                Volatile.Write(ref _cores, this.READ());
            }

            return Volatile.Read(ref _cores);
        }
    }

    private double READ() => _quota() is double quota && quota < _processors ? quota : _processors;
}
