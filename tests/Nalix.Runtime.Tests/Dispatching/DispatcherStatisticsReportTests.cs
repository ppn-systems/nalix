// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Middleware;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Security;
using Nalix.Abstractions.Primitives;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Internal.Compilation;
using Nalix.Runtime.Middleware.Standard;
using Nalix.Runtime.Routing;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Dispatching;

[SuppressMessage("Reliability", "CA2007:Consider calling ConfigureAwait on the awaited task", Justification = "xUnit tests intentionally follow the test synchronization context.")]
[Collection(TestCollections.HandlerTiming)]
public sealed class DispatcherStatisticsReportTests
{
    [Theory]
    [InlineData(typeof(PacketDispatchChannel), false)]
    [InlineData(typeof(PacketDispatchChannel), true)]
    [InlineData(typeof(InlinePacketDispatcher), false)]
    [InlineData(typeof(InlinePacketDispatcher), true)]
    public async Task WriteReportData_WithFastSlowAndThrowingHandlers_NamesEachAndCountsFailures(Type dispatcherType, bool withMiddleware)
    {
        // The first exception of a process costs far more than the ones after it; pay that outside the measured
        // handlers, so their total times only compare what the handlers themselves do.
        using (Harness warmUp = new(dispatcherType, middleware: null))
        {
            await warmUp.RunAsync(StatisticsController.ThrowSyncOpCode);
            await warmUp.RunAsync(StatisticsController.ThrowAsyncOpCode);
        }

        using Harness harness = new(dispatcherType, withMiddleware ? new PassMiddleware() : null);
        Stopwatch slow = new();
        List<double> slowTimes = [];

        for (int i = 0; i < 10; i++)
        {
            slow.Restart();
            await harness.RunAsync(StatisticsController.SlowOpCode);
            slowTimes.Add(slow.Elapsed.TotalMilliseconds);
        }

        for (int i = 0; i < 3; i++)
        {
            await harness.RunAsync(StatisticsController.FastOpCode);
            await harness.RunAsync(StatisticsController.ThrowSyncOpCode);
            await harness.RunAsync(StatisticsController.ThrowAsyncOpCode);
        }

        using JsonDocument report = harness.Report();
        JsonElement pipeline = report.RootElement.GetProperty("PipelineMetrics");
        JsonElement[] handlers = [.. report.RootElement.GetProperty("Handlers").EnumerateArray()];

        Assert.Equal(6, pipeline.GetProperty("HandlerErrors").GetInt64());
        Assert.Equal(0, pipeline.GetProperty("TotalErrors").GetInt64());
        Assert.Equal(0, pipeline.GetProperty("Timeouts").GetInt64());
        Assert.Equal(0, pipeline.GetProperty("Denied").GetInt64());
        Assert.Equal(19, pipeline.GetProperty("TotalExecutions").GetInt64());
        Assert.Equal(0, pipeline.GetProperty("ActiveExecutions").GetInt64());

        Assert.Equal("StatisticsController.Slow", handlers[0].GetProperty("Name").GetString());
        Assert.Equal(
            ["StatisticsController.Fast", "StatisticsController.Slow", "StatisticsController.ThrowAsync", "StatisticsController.ThrowSync"],
            handlers.Select(h => h.GetProperty("Name").GetString()).Order(StringComparer.Ordinal));
        Assert.Equal(3, Handler(handlers, StatisticsController.ThrowSyncOpCode).GetProperty("HandlerErrors").GetInt64());
        Assert.Equal(3, Handler(handlers, StatisticsController.ThrowAsyncOpCode).GetProperty("HandlerErrors").GetInt64());
        Assert.Equal(0, handlers[0].GetProperty("HandlerErrors").GetInt64());

        double real = slowTimes.Order().ElementAt(4);
        Assert.InRange(handlers[0].GetProperty("P50TimeMs").GetDouble(), real * 0.75, real * 1.25);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriteReportData_WhenPacketIsRefused_CountsOneDenialAndNoError(bool withPermissionMiddleware)
    {
        using Harness harness = new(typeof(PacketDispatchChannel), withPermissionMiddleware ? new PermissionMiddleware() : null);

        await harness.RunAsync(StatisticsController.DeniedOpCode);

        using JsonDocument report = harness.Report();
        JsonElement pipeline = report.RootElement.GetProperty("PipelineMetrics");
        Assert.Equal(1, pipeline.GetProperty("Denied").GetInt64());
        Assert.Equal(0, pipeline.GetProperty("HandlerErrors").GetInt64());
        Assert.Equal(0, pipeline.GetProperty("TotalErrors").GetInt64());
        Assert.Equal(1, report.RootElement.GetProperty("Handlers")[0].GetProperty("Denied").GetInt64());
    }

    [Fact]
    public async Task WriteReportData_WhenPacketTimeoutFires_CountsOneTimeoutAndNoError()
    {
        using Harness harness = new(typeof(PacketDispatchChannel), new TimeoutMiddleware());

        await harness.RunAsync(StatisticsController.TimeoutOpCode);

        using JsonDocument report = harness.Report();
        JsonElement pipeline = report.RootElement.GetProperty("PipelineMetrics");
        Assert.Equal(1, pipeline.GetProperty("Timeouts").GetInt64());
        Assert.Equal(0, pipeline.GetProperty("HandlerErrors").GetInt64());
        Assert.Equal(0, pipeline.GetProperty("TotalErrors").GetInt64());
        Assert.Equal(1, report.RootElement.GetProperty("Handlers")[0].GetProperty("Timeouts").GetInt64());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriteReportData_WhenDispatchIsCancelled_CountsNeitherErrorNorTimeout(bool withMiddleware)
    {
        using Harness harness = new(typeof(PacketDispatchChannel), withMiddleware ? new TimeoutMiddleware() : null);
        using CancellationTokenSource shutdown = new(TimeSpan.FromMilliseconds(5));

        await harness.RunAsync(StatisticsController.SlowOpCode, shutdown.Token);

        using JsonDocument report = harness.Report();
        JsonElement pipeline = report.RootElement.GetProperty("PipelineMetrics");
        Assert.Equal(0, pipeline.GetProperty("HandlerErrors").GetInt64());
        Assert.Equal(0, pipeline.GetProperty("Timeouts").GetInt64());
    }

    [Theory]
    [InlineData(StatisticsController.ThrowSyncOpCode)]
    [InlineData(StatisticsController.ThrowAsyncOpCode)]
    public async Task WriteReportData_WhenConnectionIsClosedAndHandlerHitsTeardown_CountsNoHandlerError(ushort opCode)
    {
        PacketDispatchOptions<IPacket> options = new();
        ((IPacketHandlerBuilder<IPacket>)options).RegisterHandler(
            opCode,
            new PacketMetadata(new PacketOpcodeAttribute(opCode), null, new PacketPermissionAttribute(PermissionLevel.NONE), null, null),
            "Teardown",
            instance: null,
            typeof(ValueTask),
            expectedPacketType: null,
            opCode == StatisticsController.ThrowSyncOpCode
                ? static (_, _) => throw new ObjectDisposedException("connection")
                : static async (_, _) =>
                {
                    await Task.Yield();
                    throw new ObjectDisposedException("connection");
                });
        using FakeConnection connection = new();
        connection.Dispose();
        _ = options.TryResolveHandler(opCode, out PacketHandler<IPacket> handler);

        try
        {
            await options.ExecuteResolvedHandlerAsync(handler, new TestPacket(), connection, encryptedOnWire: false);
        }
        catch (ObjectDisposedException)
        {
            // A synchronous throw reaches the dispatcher.
        }

        Assert.Equal(0, options.CaptureStatistics().HandlerErrors);
    }

    [Fact]
    public async Task GenerateReport_AfterHandlersRan_ListsTheHandlers()
    {
        using Harness harness = new(typeof(PacketDispatchChannel), middleware: null);

        await harness.RunAsync(StatisticsController.FastOpCode);

        string text = harness.Dispatcher.GenerateReport();
        Assert.Contains("Handler Errors       : 0", text, StringComparison.Ordinal);
        Assert.Contains("StatisticsController.Fast", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CaptureStatistics_WhenTwoHandlersShareAName_AddsTheOpCode()
    {
        PacketDispatchOptions<IPacket> options = new();
        using FakeConnection connection = new();
        foreach (ushort opCode in (ushort[])[0x2301, 0x2302])
        {
            ((IPacketHandlerBuilder<IPacket>)options).RegisterHandler(
                opCode,
                new PacketMetadata(new PacketOpcodeAttribute(opCode), null, new PacketPermissionAttribute(PermissionLevel.NONE), null, null),
                "Same",
                instance: null,
                typeof(void),
                expectedPacketType: null,
                static (_, _) => default);
            _ = options.TryResolveHandler(opCode, out PacketHandler<IPacket> handler);
            await options.ExecuteResolvedHandlerAsync(handler, new TestPacket(), connection, encryptedOnWire: false);
        }

        string[] names = [.. options.CaptureStatistics().Handlers.Select(h => h.Name).Order(StringComparer.Ordinal)];

        Assert.Equal(["Same (0x2301)", "Same (0x2302)"], names);
    }

    /// <summary>A static controller has no instance to take its name from.</summary>
    [Fact]
    public async Task CaptureStatistics_OfAStaticController_NamesItByItsType()
    {
        PacketDispatchOptions<IPacket> options = new();
        _ = options.WithHandler(typeof(StaticStatisticsController));
        using FakeConnection connection = new();
        _ = options.TryResolveHandler(StaticStatisticsController.OpCode, out PacketHandler<IPacket> handler);
        EchoPacket packet = new() { Header = new PacketHeader { OpCode = StaticStatisticsController.OpCode } };

        await options.ExecuteResolvedHandlerAsync(handler, packet, connection, encryptedOnWire: false);

        Assert.Equal("StaticStatisticsController.Run", options.CaptureStatistics().Handlers[0].Name);
    }

    /// <summary>
    /// A packet can run on a handler of a controller whose registration then fails on a later opcode. It has started,
    /// so it must also stay among the finished ones, or the active count never returns to zero.
    /// </summary>
    [Fact]
    public void Metrics_WhenRegistrationIsRolledBackAfterAHandlerRan_HasNoActiveExecution()
    {
        PacketDispatchOptions<IPacket> options = new();
        ((IPacketHandlerBuilder<IPacket>)options).RegisterHandler(
            StatisticsController.DeniedOpCode,
            new PacketMetadata(new PacketOpcodeAttribute(StatisticsController.DeniedOpCode), null, null, null, null),
            "Taken",
            instance: null,
            typeof(void),
            expectedPacketType: null,
            static (_, _) => default);
        using FakeConnection connection = new();

        // Registration reports the packet type of each handler right after adding it, before the next one.
        using RegistrationHook hook = new($"type-map opcode=0x{StatisticsController.FastOpCode:X4} ", () =>
        {
            _ = options.TryResolveHandler(StatisticsController.FastOpCode, out PacketHandler<IPacket> handler);
            EchoPacket packet = new() { Header = new PacketHeader { OpCode = StatisticsController.FastOpCode } };
            Assert.True(options.ExecuteResolvedHandlerAsync(handler, packet, connection, encryptedOnWire: false).IsCompletedSuccessfully);
        });

        _ = Assert.Throws<InternalErrorException>(() => options.WithHandler(new StatisticsController()));

        Assert.False(options.TryResolveHandler(StatisticsController.FastOpCode, out _));
        Assert.Equal(1, options.Metrics.TotalExecutions);
        Assert.Equal(0, options.Metrics.ActiveExecutions);
    }

    [Fact]
    public void ExecuteResolvedHandlerAsync_AfterWarmUp_DoesNotAllocatePerPacket()
    {
        PacketDispatchOptions<IPacket> options = new();
        ((IPacketHandlerBuilder<IPacket>)options).RegisterHandler(
            1,
            new PacketMetadata(new PacketOpcodeAttribute((ushort)1), null, new PacketPermissionAttribute(PermissionLevel.NONE), null, null),
            "Noop",
            instance: null,
            typeof(void),
            expectedPacketType: null,
            static (_, _) => default);
        _ = options.TryResolveHandler(1, out PacketHandler<IPacket> handler);
        using FakeConnection connection = new();
        TestPacket packet = new();

        const int Count = 1000;
        long before = 0;
        for (int i = 0; i < 2 * Count; i++)
        {
            if (i == Count)
            {
                before = GC.GetAllocatedBytesForCurrentThread();
            }

            Assert.True(options.ExecuteResolvedHandlerAsync(handler, packet, connection, encryptedOnWire: false).IsCompletedSuccessfully);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(2 * Count, options.Metrics.TotalExecutions);
    }

    private static JsonElement Handler(JsonElement[] handlers, ushort opCode)
        => handlers.Single(h => h.GetProperty("OpCode").GetInt32() == opCode);

    /// <summary>Runs an action once, when a diagnostic entry that starts with a text is written.</summary>
    private sealed class RegistrationHook : IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly string _prefix;
        private readonly IDisposable _subscription;
        private Action? _action;

        public RegistrationHook(string prefix, Action action)
        {
            _prefix = prefix;
            _action = action;
            _subscription = DiagnosticsEvents.Source.Subscribe(this);
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value.Value is DiagnosticLog log && log.Message.StartsWith(_prefix, StringComparison.Ordinal))
            {
                Interlocked.Exchange(ref _action, null)?.Invoke();
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void Dispose() => _subscription.Dispose();
    }

    [MiddlewareOrder(0)]
    [MiddlewareStage(MiddlewareStage.Inbound)]
    private sealed class PassMiddleware : IPacketMiddleware<IPacket>
    {
        public ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next) => next(context.CancellationToken);
    }

    /// <summary>A dispatcher with the statistics controller, run the way its own dispatch path runs a handler.</summary>
    private sealed class Harness : IDisposable
    {
        private readonly FakeConnection _connection = new();
        private PacketDispatchOptions<IPacket> _options = null!;

        public Harness(Type dispatcherType, IPacketMiddleware<IPacket>? middleware)
        {
            Action<PacketDispatchOptions<IPacket>> configure = options =>
            {
                _options = options;
                _ = options.WithHandler(new StatisticsController());
                if (middleware is not null)
                {
                    _ = options.WithMiddleware(middleware);
                }
            };

            this.Dispatcher = (IPacketDispatch)Activator.CreateInstance(dispatcherType, configure)!;
        }

        public IPacketDispatch Dispatcher { get; }

        public async Task RunAsync(ushort opCode, CancellationToken token = default)
        {
            _ = _options.TryResolveHandler(opCode, out PacketHandler<IPacket> handler);
            EchoPacket packet = new() { Header = new PacketHeader { OpCode = opCode, SequenceId = 1 } };

            try
            {
                await _options.ExecuteResolvedHandlerAsync(handler, packet, _connection, encryptedOnWire: false, token);
            }
            catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException)
            {
                // The dispatcher logs what escapes the pipeline; the counts are what is under test.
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
            (this.Dispatcher as IDisposable)?.Dispose();
            _connection.Dispose();
        }
    }
}
