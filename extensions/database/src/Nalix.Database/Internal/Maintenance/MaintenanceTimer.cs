// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;

namespace Nalix.Database.Internal.Maintenance;

/// <summary>
/// Runs one maintenance action of a data source at a fixed interval, counted from the end of the previous run.
/// </summary>
/// <remarks>
/// A run never overlaps the previous one. A failed run does not stop the timer: the failure is kept in
/// <see cref="LastFailure"/> until a later run succeeds.
/// </remarks>
internal sealed class MaintenanceTimer : IDisposable
{
    /// <summary>The longest due time that a system timer accepts.</summary>
    private static readonly TimeSpan s_maxInterval = TimeSpan.FromMilliseconds(uint.MaxValue - 1L);

    private readonly Action _action;
    private readonly TimeSpan _interval;
    private readonly ITimer _timer;
    private Exception? _lastFailure;
    private int _disposed;

    /// <summary>Gets the failure of the last run, or <see langword="null"/> when it succeeded or nothing ran yet.</summary>
    public Exception? LastFailure => Volatile.Read(ref _lastFailure);

    public MaintenanceTimer(TimeProvider timeProvider, TimeSpan interval, Action action)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(action);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);

        _action = action;
        _interval = interval < s_maxInterval ? interval : s_maxInterval;

        // Armed only once the field is set, because the first run reads it.
        _timer = timeProvider.CreateTimer(
            static state => ((MaintenanceTimer)state!).Run(),
            this,
            Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
        this.Arm();
    }

    /// <summary>Stops further runs. A run that has already started is not waited for.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _timer.Dispose();
        }
    }

    [SuppressMessage(
        "Design",
        "CA1031:Do not catch general exception types",
        Justification = "Nobody awaits a timer callback: an exception that leaves it would end the process.")]
    private void Run()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            _action();
            Volatile.Write(ref _lastFailure, null);
        }
        catch (Exception ex)
        {
            Volatile.Write(ref _lastFailure, ex);
        }

        this.Arm();
    }

    private void Arm()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        try
        {
            _ = _timer.Change(_interval, Timeout.InfiniteTimeSpan);
        }
        catch (ObjectDisposedException)
        {
            // Disposed in between.
        }
    }
}
