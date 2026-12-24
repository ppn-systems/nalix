// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Primitives;
using Nalix.Abstractions.Security;
using Nalix.Environment.Memory;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Internal.Compilation;
using Nalix.Runtime.Middleware.Standard;
using Nalix.Runtime.Routing;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Dispatching;

/// <summary>
/// Sends real frames through a dispatcher and compares the report with what the handlers and the test counted
/// themselves.
/// </summary>
[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
[Collection(TestCollections.HandlerTiming)]
public sealed class DispatcherStatisticsTruthTests
{
    private const ushort Fast = 0x2401;
    private const ushort ThrowSync = 0x2402;
    private const ushort ThrowAsync = 0x2403;
    private const ushort Stuck = 0x2404;
    private const ushort Restricted = 0x2405;

    private static readonly ushort[] s_opCodes = [Fast, ThrowSync, ThrowAsync, Stuck, Restricted];

    [Theory]
    [InlineData(typeof(PacketDispatchChannel), 64, 200)]
    [InlineData(typeof(InlinePacketDispatcher), 64, 200)]
    public async Task WriteReportData_UnderLoadOnManyConnections_LosesAndDoublesNoCount(Type dispatcherType, int connections, int perConnection)
    {
        using Server server = new(dispatcherType);

        // Every report moves this clock on, so the recent window rotates while the packets run.
        server.Options.StatisticsClock = new SteppingClock(TimeSpan.FromSeconds(7));

        int[] sent = new int[s_opCodes.Length];
        using CancellationTokenSource sending = new();
        Task<int> reader = Task.Run(() =>
        {
            int reports = 0;
            do
            {
                using JsonDocument report = server.Report();
                ReportAssert.Plausible(report.RootElement);
                _ = server.Dispatcher.GenerateReport();
                reports++;
            }
            while (!sending.IsCancellationRequested);

            return reports;
        });

        FakeConnection[] clients = [.. Enumerable.Range(0, connections).Select(_ => new FakeConnection())];
        _ = Parallel.For(0, connections, c =>
        {
            for (int i = 0; i < perConnection; i++)
            {
                // One in a hundred waits for its timeout; the rest are spread over the other handlers.
                int kind = i % 100 == 99 ? 3 : (i % 4) switch { 3 => 4, int other => other };
                _ = Interlocked.Increment(ref sent[kind]);
                server.Send(clients[c], s_opCodes[kind]);
            }
        });

        await server.WaitForAsync(connections * perConnection);
        await sending.CancelAsync();
        Assert.True(await reader.WaitAsync(TimeSpan.FromSeconds(30)) > 0);

        using JsonDocument final = server.Report();
        ReportAssert.AddsUp(final.RootElement);
        JsonElement pipeline = final.RootElement.GetProperty("PipelineMetrics");

        // The handlers counted their own runs; a refused packet never reaches one.
        Assert.Equal(sent[0], server.Runs(Fast));
        Assert.Equal(sent[1], server.Runs(ThrowSync));
        Assert.Equal(sent[2], server.Runs(ThrowAsync));
        Assert.Equal(sent[3], server.Cancellations);
        Assert.Equal(0, server.Runs(Restricted));

        Assert.Equal(connections * perConnection, pipeline.GetProperty("TotalExecutions").GetInt64());
        Assert.Equal(server.Runs(ThrowSync) + server.Runs(ThrowAsync), pipeline.GetProperty("HandlerErrors").GetInt64());
        Assert.Equal(server.Cancellations, pipeline.GetProperty("Timeouts").GetInt64());
        Assert.Equal(sent[4], pipeline.GetProperty("Denied").GetInt64());
        Assert.Equal(0, pipeline.GetProperty("TotalErrors").GetInt64());

        Dictionary<int, JsonElement> handlers = final.RootElement.GetProperty("Handlers").EnumerateArray()
            .ToDictionary(h => h.GetProperty("OpCode").GetInt32());
        for (int kind = 0; kind < s_opCodes.Length; kind++)
        {
            Assert.Equal(sent[kind], handlers[s_opCodes[kind]].GetProperty("TotalExecutions").GetInt64());
        }

        Assert.Equal(server.Runs(ThrowSync), handlers[ThrowSync].GetProperty("HandlerErrors").GetInt64());
        Assert.Equal(server.Runs(ThrowAsync), handlers[ThrowAsync].GetProperty("HandlerErrors").GetInt64());
        Assert.Equal(server.Cancellations, handlers[Stuck].GetProperty("Timeouts").GetInt64());
        Assert.Equal(sent[4], handlers[Restricted].GetProperty("Denied").GetInt64());

        foreach (FakeConnection client in clients)
        {
            client.Dispose();
        }
    }

    [Theory]
    [InlineData(typeof(PacketDispatchChannel))]
    [InlineData(typeof(InlinePacketDispatcher))]
    public async Task WriteReportData_WhenHandlerTakesAKnownTime_ReportsMilliseconds(Type dispatcherType)
    {
        const double Milliseconds = 30;
        using Server server = new(dispatcherType, busy: TimeSpan.FromMilliseconds(Milliseconds));
        using FakeConnection client = new();
        Stopwatch outer = Stopwatch.StartNew();

        server.Send(client, Fast);
        await server.WaitForAsync(1);

        double limit = outer.Elapsed.TotalMilliseconds;
        using JsonDocument report = server.Report();
        JsonElement handler = report.RootElement.GetProperty("Handlers")[0];
        JsonElement pipeline = report.RootElement.GetProperty("PipelineMetrics");

        foreach (string name in (string[])["AverageTimeMs", "MaxTimeMs", "TotalTimeMs"])
        {
            Assert.InRange(handler.GetProperty(name).GetDouble(), Milliseconds, limit);
        }

        foreach (string name in (string[])["P50TimeMs", "P95TimeMs", "P99TimeMs"])
        {
            Assert.InRange(handler.GetProperty(name).GetDouble(), Milliseconds * 0.75, limit);
            Assert.InRange(pipeline.GetProperty(name).GetDouble(), Milliseconds * 0.75, limit);
        }

        Assert.InRange(pipeline.GetProperty("WindowSeconds").GetDouble(), 0, 60);
    }

    [Theory]
    [InlineData(typeof(PacketDispatchChannel))]
    [InlineData(typeof(InlinePacketDispatcher))]
    public void WriteReportData_OfKnownDurations_PutsEachFigureInItsOwnField(Type dispatcherType)
    {
        using Server server = new(dispatcherType);
        _ = server.Options.TryResolveHandler(Fast, out PacketHandler<IPacket> handler);
        for (int i = 0; i < 100; i++)
        {
            // 90 runs of 1 ms, 7 of 10 ms and 3 of 100 ms: the three percentiles all differ.
            handler.Statistics!.Record(TimeSpan.FromMilliseconds(i < 90 ? 1 : i < 97 ? 10 : 100).Ticks);
        }

        using JsonDocument report = server.Report();
        JsonElement pipeline = report.RootElement.GetProperty("PipelineMetrics");
        JsonElement row = report.RootElement.GetProperty("Handlers")[0];

        foreach (JsonElement figures in (JsonElement[])[pipeline, row])
        {
            Assert.InRange(figures.GetProperty("P50TimeMs").GetDouble(), 0.75, 1.25);
            Assert.InRange(figures.GetProperty("P95TimeMs").GetDouble(), 7.5, 12.5);
            Assert.InRange(figures.GetProperty("P99TimeMs").GetDouble(), 75, 100);
        }

        Assert.Equal(4.6, row.GetProperty("AverageTimeMs").GetDouble(), precision: 6);
        Assert.Equal(100, row.GetProperty("MaxTimeMs").GetDouble(), precision: 6);
        Assert.Equal(460, row.GetProperty("TotalTimeMs").GetDouble(), precision: 6);
        Assert.Equal(100, row.GetProperty("TotalExecutions").GetInt64());
    }

    [Fact]
    public async Task WriteReportData_WhenPacketIsRefusedBeforeThePipeline_CountsItNowhere()
    {
        using Server server = new(typeof(PacketDispatchChannel));
        using FakeConnection client = new();
        ((IPacketHandlerBuilder<IPacket>)server.Options).RegisterHandler(
            0x2406, Server.Metadata(0x2406), "Typed", instance: null, typeof(void), typeof(EchoPacket), static (_, _) => default);
        _ = server.Options.TryResolveHandler(0x2406, out PacketHandler<IPacket> typed);

        // No handler for the opcode, then a packet of the wrong type: neither reaches the pipeline.
        server.Send(client, 0x2499);
        await server.Options.ExecuteResolvedHandlerAsync(typed, new TestPacket(), client, encryptedOnWire: false);
        server.Send(client, Fast);
        await server.WaitForAsync(1);

        using JsonDocument report = server.Report();
        ReportAssert.AddsUp(report.RootElement);
        Assert.Equal(1, report.RootElement.GetProperty("PipelineMetrics").GetProperty("TotalExecutions").GetInt64());
        Assert.Equal(Fast, report.RootElement.GetProperty("Handlers")[0].GetProperty("OpCode").GetInt32());
        Assert.Equal(1, report.RootElement.GetProperty("Handlers").GetArrayLength());
    }

    /// <summary>A dispatcher whose handlers count their own runs and cancellations.</summary>
    private sealed class Server : IDisposable
    {
        private readonly int[] _runs = new int[s_opCodes.Length];
        private int _cancellations;

        public Server(Type dispatcherType, TimeSpan busy = default)
        {
            Action<PacketDispatchOptions<IPacket>> configure = options =>
            {
                this.Options = options;
                _ = options.WithMiddleware(new TimeoutMiddleware());

                this.Register(Fast, (_, _) =>
                {
                    _ = Interlocked.Increment(ref _runs[0]);
                    long start = Stopwatch.GetTimestamp();
                    while (Stopwatch.GetElapsedTime(start) < busy)
                    {
                        Thread.SpinWait(64);
                    }

                    return default;
                });
                this.Register(ThrowSync, (_, _) =>
                {
                    _ = Interlocked.Increment(ref _runs[1]);
                    throw new InvalidOperationException("sync");
                });
                this.Register(ThrowAsync, async (_, _) =>
                {
                    _ = Interlocked.Increment(ref _runs[2]);
                    await Task.Yield();
                    throw new InvalidOperationException("async");
                });
                this.Register(Stuck, async (_, context) =>
                {
                    try
                    {
                        await Task.Delay(Timeout.Infinite, context.CancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        _ = Interlocked.Increment(ref _cancellations);
                        throw;
                    }

                    return null;
                }, timeoutMs: 500);
                this.Register(Restricted, (_, _) =>
                {
                    _ = Interlocked.Increment(ref _runs[4]);
                    return default;
                }, level: PermissionLevel.SYSTEM_ADMINISTRATOR);
            };

            this.Dispatcher = (IPacketDispatch)Activator.CreateInstance(dispatcherType, configure)!;
            this.Dispatcher.Activate();
        }

        public PacketDispatchOptions<IPacket> Options { get; private set; } = null!;

        public IPacketDispatch Dispatcher { get; }

        public int Cancellations => Volatile.Read(ref _cancellations);

        public int Runs(ushort opCode) => Volatile.Read(ref _runs[Array.IndexOf(s_opCodes, opCode)]);

        public static PacketMetadata Metadata(ushort opCode, int timeoutMs = 0, PermissionLevel level = PermissionLevel.NONE)
            => new(
                new PacketOpcodeAttribute(opCode),
                timeoutMs > 0 ? new PacketTimeoutAttribute(timeoutMs) : null,
                new PacketPermissionAttribute(level), null, null);

        public void Send(FakeConnection client, ushort opCode)
        {
            byte[] frame = new byte[PacketHeader.Size];
            MemoryMarshal.Write(frame, new PacketHeader { OpCode = opCode });
            using BufferLease lease = BufferLease.CopyFrom(frame);
            this.Dispatcher.HandlePacket(lease, client);
        }

        /// <summary>Waits until that many executions have finished. A lost one shows in the assertions that follow.</summary>
        public async Task WaitForAsync(int executions)
        {
            Stopwatch waited = Stopwatch.StartNew();
            while ((this.Options.Metrics.TotalExecutions < executions || this.Options.Metrics.ActiveExecutions != 0)
                   && waited.Elapsed < TimeSpan.FromSeconds(60))
            {
                await Task.Delay(10);
            }
        }

        public JsonDocument Report()
        {
            using MemoryStream stream = new();
            using (Utf8JsonWriter writer = new(stream))
            {
                this.Dispatcher.WriteReportData(writer);
            }

            return JsonDocument.Parse(stream.ToArray());
        }

        public void Dispose()
        {
            this.Dispatcher.Deactivate();
            (this.Dispatcher as IDisposable)?.Dispose();
        }

        private void Register(
            ushort opCode, Func<object?, PacketContext<IPacket>, ValueTask<object?>> invoker,
            int timeoutMs = 0, PermissionLevel level = PermissionLevel.NONE)
            => ((IPacketHandlerBuilder<IPacket>)this.Options).RegisterHandler(
                opCode, Metadata(opCode, timeoutMs, level), $"H{opCode:X4}", instance: null, typeof(void), typeof(MemoryPacket), invoker);
    }

    private sealed class SteppingClock(TimeSpan step) : TimeProvider
    {
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Add(ref _timestamp, step.Ticks);
    }
}
