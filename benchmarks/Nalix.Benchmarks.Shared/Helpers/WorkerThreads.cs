// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Nalix.Benchmarks.Shared.Helpers;

/// <summary>
/// Runs one body per thread at the same time, on threads that are created once. With one thread the body runs on the caller.
/// </summary>
public sealed class WorkerThreads : IDisposable
{
    private readonly Action<int> _body;
    private readonly Thread[] _workers;
    private readonly Barrier _start;
    private readonly Barrier _end;
    private volatile bool _stopped;

    public WorkerThreads(int count, Action<int> body)
    {
        _body = body;
        _workers = new Thread[count == 1 ? 0 : count];
        _start = new Barrier(count + 1);
        _end = new Barrier(count + 1);
        for (int i = 0; i < _workers.Length; i++)
        {
            int index = i;
            _workers[i] = new Thread(() => this.Work(index)) { IsBackground = true };
            _workers[i].Start();
        }
    }

    /// <summary>One thread, four, and as many as there are processors.</summary>
    public static IEnumerable<int> Counts => new[] { 1, 4, System.Environment.ProcessorCount }.Distinct();

    public void Run()
    {
        if (_workers.Length == 0)
        {
            _body(0);
            return;
        }

        _ = _start.SignalAndWait(Timeout.Infinite);
        _ = _end.SignalAndWait(Timeout.Infinite);
    }

    public void Dispose()
    {
        if (_workers.Length > 0)
        {
            _stopped = true;
            _ = _start.SignalAndWait(Timeout.Infinite);
            foreach (Thread worker in _workers)
            {
                worker.Join();
            }
        }

        _start.Dispose();
        _end.Dispose();
    }

    private void Work(int index)
    {
        while (true)
        {
            _ = _start.SignalAndWait(Timeout.Infinite);
            if (_stopped)
            {
                return;
            }

            _body(index);
            _ = _end.SignalAndWait(Timeout.Infinite);
        }
    }
}
