// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Internal.Compilation;
using Nalix.Runtime.Middleware;
using Nalix.Runtime.Routing;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Middleware;

// Eight busy threads: it runs alone, so that tests which measure handler times do not share the cores with it.
[Collection(TestCollections.HandlerTiming)]
public sealed class MiddlewarePipelineConcurrencyTests
{
    private const int Threads = 8;
    private const int PacketsPerThread = 100_000;
    private const int Initial = 3;
    private const int Added = 16;

    [Fact]
    public void MiddlewareMetrics_WhileMiddlewareIsRegisteredUnderLoad_CountsEveryPacketAndNeverFalls()
    {
        MiddlewarePipeline<IPacket> pipeline = new();
        PacketDispatchOptions<IPacket> dispatch = new();
        PacketHandler<IPacket> handler = PipelineFactory.Handler(static _ => default);
        for (int i = 0; i < Initial; i++)
        {
            pipeline.Use(PipelineFactory.Pass());
        }

        TimeSpan limit = TimeSpan.FromSeconds(60);
        using Barrier start = new(Threads + 1);
        List<Exception> failures = [];
        int running = Threads;
        Thread[] workers = new Thread[Threads];
        for (int i = 0; i < workers.Length; i++)
        {
            PacketContext<IPacket> context = PipelineFactory.Context();
            workers[i] = new Thread(() =>
            {
                start.SignalAndWait();
                try
                {
                    for (int packet = 0; packet < PacketsPerThread; packet++)
                    {
                        pipeline.ExecuteAsync(context, dispatch, handler).GetAwaiter().GetResult();
                    }
                }
                catch (Exception ex)
                {
                    lock (failures)
                    {
                        failures.Add(ex);
                    }
                }
                finally
                {
                    _ = Interlocked.Decrement(ref running);
                }
            })
            { IsBackground = true };
            workers[i].Start();
        }

        PerMiddlewareMetrics[] last = [];
        string? fallen = null;
        int added = 0;
        start.SignalAndWait();
        long began = Stopwatch.GetTimestamp();
        while (Volatile.Read(ref running) != 0 && Stopwatch.GetElapsedTime(began) < limit)
        {
            if (added < Added)
            {
                pipeline.Use(PipelineFactory.Pass());
                added++;
            }

            PerMiddlewareMetrics[] read = pipeline.MiddlewareMetrics.ToArray();
            for (int i = 0; i < last.Length; i++)
            {
                if (read[i].TotalExecutions < last[i].TotalExecutions
                    || read[i].TotalExecutionTicks < last[i].TotalExecutionTicks
                    || read[i].MaxExecutionTicks < last[i].MaxExecutionTicks)
                {
                    fallen ??= $"middleware {i}: {last[i].TotalExecutions} -> {read[i].TotalExecutions}";
                }
            }

            last = read;
        }

        foreach (Thread worker in workers)
        {
            worker.Join(limit).Should().BeTrue("every packet completes");
        }

        failures.Should().BeEmpty();
        fallen.Should().BeNull("no figure may go down while the pipeline is rebuilt");
        for (int i = 0; i < Initial; i++)
        {
            pipeline.MiddlewareMetrics[i].TotalExecutions.Should().Be(Threads * PacketsPerThread);
        }
    }
}
