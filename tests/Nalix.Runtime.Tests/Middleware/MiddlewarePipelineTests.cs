// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Middleware;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Security;
using Nalix.Framework.Injection;
using Nalix.Framework.Memory.Objects;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Internal.Compilation;
using Nalix.Runtime.Middleware;
using Nalix.Runtime.Routing;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Middleware;

public sealed class MiddlewarePipelineTests
{
    private static MiddlewarePipeline<IPacket> CreatePipeline() => new();
    private static PacketDispatchOptions<IPacket> CreateDispatch() => new();
    private static PacketContext<IPacket> CreateContext() =>
        PacketContextFactory.Create<IPacket>(new Nalix.Codec.ProtocolFrames.SessionResume(), new FakeConnection());
    private static PacketHandler<IPacket> CreateHandler(Func<PacketContext<IPacket>, ValueTask<object?>> invoker)
    {
        PacketMetadata metadata = new(
            new PacketOpcodeAttribute(0x0001), timeout: null,
            permission: new PacketPermissionAttribute(PermissionLevel.NONE),
            encryption: null, rateLimit: null);
        return new PacketHandler<IPacket>(0x0001, metadata, null, "TestHandler", typeof(void),
            (obj, ctx) => invoker(ctx), null);
    }
    private static PacketHandler<IPacket> CreateNoopHandler() => CreateHandler(_ => default);

    [Fact]
    public async Task ExecuteAsync_WhenMiddlewareTakesAboutFiftyMilliseconds_ReportsTimesInTimeSpanTicks()
    {
        MiddlewarePipeline<IPacket> pipeline = CreatePipeline();
        PacketDispatchOptions<IPacket> dispatch = CreateDispatch();
        pipeline.Use(new DelayMiddleware());

        await pipeline.ExecuteAsync(CreateContext(), dispatch, CreateNoopHandler(), CancellationToken.None);

        // Stopwatch.Frequency is 1 GHz on Linux and macOS, so raw Stopwatch ticks read as TimeSpan ticks
        // would turn a 50 ms run into about 5 s.
        PipelineMetrics metrics = pipeline.Metrics;
        metrics.TotalExecutions.Should().Be(1);
        metrics.AverageExecutionTime.Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(40))
            .And.BeLessThan(TimeSpan.FromSeconds(2));
        TimeSpan.FromTicks(metrics.MaxExecutionTicks).Should().BeLessThan(TimeSpan.FromSeconds(2));

        PerMiddlewareMetrics middleware = pipeline.MiddlewareMetrics[0];
        middleware.TotalExecutions.Should().Be(1);
        TimeSpan.FromTicks(middleware.TotalExecutionTicks).Should().BeGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(40))
            .And.BeLessThan(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void ExecuteAsync_WithMiddlewareRegisteredOutOfOrder_RunsInDeclaredOrder()
    {
        List<string> order = [];
        MiddlewarePipeline<IPacket> pipeline = CreatePipeline();
        PacketDispatchOptions<IPacket> dispatch = CreateDispatch();
        pipeline.Use(new OrderC_Middleware(order));
        pipeline.Use(new OrderA_Middleware(order));
        pipeline.Use(new OrderB_Middleware(order));
        PacketContext<IPacket> ctx = CreateContext();
        pipeline.ExecuteAsync(ctx, dispatch, CreateNoopHandler(), CancellationToken.None).GetAwaiter().GetResult();
        order.Should().Equal("A", "B", "C");
    }

    [Fact]
    public void ExecuteAsync_WhenMiddlewareShortCircuits_SkipsRemainingChainAndHandler()
    {
        List<string> order = [];
        MiddlewarePipeline<IPacket> pipeline = CreatePipeline();
        PacketDispatchOptions<IPacket> dispatch = CreateDispatch();
        // Order: A(100) -> ShortCircuit(200) -> C(300). ShortCircuit stops C and handler.
        pipeline.Use(new OrderA_Middleware(order));
        pipeline.Use(new ShortCircuitMiddleware());
        pipeline.Use(new OrderC_Middleware(order));
        PacketContext<IPacket> ctx = CreateContext();
        bool handlerCalled = false;
        PacketHandler<IPacket> handler = CreateHandler(_ => { handlerCalled = true; return default; });
        pipeline.ExecuteAsync(ctx, dispatch, handler, CancellationToken.None).GetAwaiter().GetResult();
        order.Should().Equal("A");
        handlerCalled.Should().BeFalse();
    }

    [Fact]
    public void ExecuteAsync_WhenMiddlewareThrows_PropagatesException()
    {
        MiddlewarePipeline<IPacket> pipeline = CreatePipeline();
        PacketDispatchOptions<IPacket> dispatch = CreateDispatch();
        pipeline.Use(new ThrowingMiddleware());
        PacketContext<IPacket> ctx = CreateContext();
        Action act = () => pipeline.ExecuteAsync(ctx, dispatch, CreateNoopHandler(), CancellationToken.None).GetAwaiter().GetResult();
        act.Should().Throw<InvalidOperationException>().WithMessage("*test-exception*");
    }

    [Fact]
    public void ExecuteAsync_WithCancellationToken_InvokesHandler()
    {
        using CancellationTokenSource cts = new CancellationTokenSource();
        MiddlewarePipeline<IPacket> pipeline = CreatePipeline();
        PacketDispatchOptions<IPacket> dispatch = CreateDispatch();
        bool handlerExecuted = false;
        PacketHandler<IPacket> handler = CreateHandler(_ => { handlerExecuted = true; return default; });
        PacketContext<IPacket> ctx = CreateContext();
        pipeline.ExecuteAsync(ctx, dispatch, handler, cts.Token).GetAwaiter().GetResult();
        handlerExecuted.Should().BeTrue("the pipeline should execute the handler");
    }

    [Fact]
    public async Task ExecuteAsync_WithYieldingAsyncMiddleware_CompletesChainAndHandler()
    {
        List<string> order = [];
        MiddlewarePipeline<IPacket> pipeline = CreatePipeline();
        PacketDispatchOptions<IPacket> dispatch = CreateDispatch();
        pipeline.Use(new AsyncYieldingMiddleware(order));
        pipeline.Use(new OrderB_Middleware(order));
        PacketContext<IPacket> ctx = CreateContext();
        bool handlerCalled = false;
        PacketHandler<IPacket> handler = CreateHandler(_ => { handlerCalled = true; return default; });
        await pipeline.ExecuteAsync(ctx, dispatch, handler, CancellationToken.None);
        order.Should().Contain("Async1");
        handlerCalled.Should().BeTrue();
    }

    [Fact]
    public void ExecuteAsync_WithNoMiddleware_InvokesHandlerDirectly()
    {
        MiddlewarePipeline<IPacket> pipeline = CreatePipeline();
        PacketDispatchOptions<IPacket> dispatch = CreateDispatch();
        bool handlerCalled = false;
        PacketHandler<IPacket> handler = CreateHandler(_ => { handlerCalled = true; return default; });
        PacketContext<IPacket> ctx = CreateContext();
        pipeline.ExecuteAsync(ctx, dispatch, handler, CancellationToken.None).GetAwaiter().GetResult();
        handlerCalled.Should().BeTrue();
    }

    [Fact]
    public void ExecuteAsync_WithMultipleMiddleware_RunsAllThenHandlerInOrder()
    {
        List<string> order = [];
        MiddlewarePipeline<IPacket> pipeline = CreatePipeline();
        PacketDispatchOptions<IPacket> dispatch = CreateDispatch();
        pipeline.Use(new OrderA_Middleware(order));
        pipeline.Use(new OrderB_Middleware(order));
        pipeline.Use(new OrderC_Middleware(order));
        pipeline.Use(new OrderD_Middleware(order));
        bool handlerCalled = false;
        PacketHandler<IPacket> handler = CreateHandler(_ => { handlerCalled = true; order.Add("Handler"); return default; });
        PacketContext<IPacket> ctx = CreateContext();
        pipeline.ExecuteAsync(ctx, dispatch, handler, CancellationToken.None).GetAwaiter().GetResult();
        order.Should().Equal("A", "B", "C", "D", "Handler");
        handlerCalled.Should().BeTrue();
    }

    [Fact]
    public void ExecuteAsync_WhenRepeated_DoesNotAllocatePerPacketDelegate()
    {
        // This test verifies the primary optimization: the pipeline no longer creates
        // a Func<CancellationToken, ValueTask> delegate + closure per packet.
        //
        // We compare pipeline allocation vs baseline (context get/dispose only).
        // The delta should be near zero, proving the pipeline itself is allocation-free.
        MiddlewarePipeline<IPacket> pipeline = CreatePipeline();
        PacketDispatchOptions<IPacket> dispatch = CreateDispatch();
        pipeline.Use(new NoOpMiddleware());
        PacketHandler<IPacket> handler = CreateNoopHandler();

        // Warmup both paths
        for (int i = 0; i < 200; i++)
        {
            PacketContext<IPacket> ctx = CreateContext();
            pipeline.ExecuteAsync(ctx, dispatch, handler, CancellationToken.None).GetAwaiter().GetResult();
            ctx.Dispose();
        }

        GC.Collect(2, GCCollectionMode.Forced, true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, true);

        // Baseline: measure context get/dispose without pipeline
        long baselineBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++)
        {
            PacketContext<IPacket> ctx = CreateContext();
            ctx.Dispose();
        }
        long baselineAfter = GC.GetAllocatedBytesForCurrentThread();
        long baselineTotal = baselineAfter - baselineBefore;

        GC.Collect(2, GCCollectionMode.Forced, true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, true);

        // Pipeline: measure context get + pipeline execute + dispose
        long pipelineBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++)
        {
            PacketContext<IPacket> ctx = CreateContext();
            pipeline.ExecuteAsync(ctx, dispatch, handler, CancellationToken.None).GetAwaiter().GetResult();
            ctx.Dispose();
        }
        long pipelineAfter = GC.GetAllocatedBytesForCurrentThread();
        long pipelineTotal = pipelineAfter - pipelineBefore;

        // The delta (pipeline - baseline) should be near zero.
        // Old code allocated ~72 bytes/packet for delegate+closure = ~720,000 bytes for 10k packets.
        // New code should allocate near-zero extra for the pipeline path itself.
        long delta = pipelineTotal - baselineTotal;
        double deltaPerPacket = delta / 10_000.0;

        deltaPerPacket.Should().BeLessThan(20,
            $"pipeline should not add per-packet allocations beyond baseline (delta={delta}, per-packet={deltaPerPacket:F1})");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_ContinueOnErrorAndMiddlewareThrowsBeforeNext_RunsDownstreamOnce(bool failAsynchronously)
    {
        List<string> log = [];
        MiddlewarePipeline<IPacket> pipeline = CreatePipeline();
        PacketDispatchOptions<IPacket> dispatch = CreateDispatch();
        pipeline.Use(new FailingContinueMiddleware(log, failAsynchronously, throwAfterNext: false));
        pipeline.Use(new ContinueInboundMiddleware(log));
        pipeline.Use(new ContinueOutboundAlwaysMiddleware(log));
        pipeline.Use(new ContinueOutboundMiddleware(log));
        pipeline.Use(new ContinueLastOutboundMiddleware(log));
        pipeline.ConfigureErrorHandling(continueOnError: true, (_, type) => log.Add("Error:" + type.Name));
        PacketHandler<IPacket> handler = CreateHandler(_ => { log.Add("Handler"); return default; });

        await pipeline.ExecuteAsync(CreateContext(), dispatch, handler, CancellationToken.None);

        log.Should().Equal(
            "Failing", "Error:" + nameof(FailingContinueMiddleware), "Inbound", "Handler", "OutboundAlways", "Outbound", "LastOutbound");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_ContinueOnErrorAndMiddlewareThrowsAfterNext_RunsDownstreamOnce(bool failAsynchronously)
    {
        List<string> log = [];
        MiddlewarePipeline<IPacket> pipeline = CreatePipeline();
        PacketDispatchOptions<IPacket> dispatch = CreateDispatch();
        pipeline.Use(new FailingContinueMiddleware(log, failAsynchronously, throwAfterNext: true));
        pipeline.Use(new ContinueInboundMiddleware(log));
        pipeline.Use(new ContinueOutboundAlwaysMiddleware(log));
        pipeline.Use(new ContinueOutboundMiddleware(log));
        pipeline.Use(new ContinueLastOutboundMiddleware(log));
        pipeline.ConfigureErrorHandling(continueOnError: true, (_, type) => log.Add("Error:" + type.Name));
        PacketHandler<IPacket> handler = CreateHandler(_ => { log.Add("Handler"); return default; });

        await pipeline.ExecuteAsync(CreateContext(), dispatch, handler, CancellationToken.None);

        log.Should().Equal(
            "Failing", "Inbound", "Handler", "OutboundAlways", "Outbound", "LastOutbound", "Error:" + nameof(FailingContinueMiddleware));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_WhenMiddlewareFails_CountsOneErrorForTheFailingMiddleware(bool failAsynchronously)
    {
        List<string> log = [];
        MiddlewarePipeline<IPacket> pipeline = CreatePipeline();
        PacketDispatchOptions<IPacket> dispatch = CreateDispatch();
        pipeline.Use(new AsyncYieldingMiddleware(log));
        pipeline.Use(failAsynchronously ? new AsyncThrowingMiddleware() : new ThrowingMiddleware());

        Func<Task> act = async () => await pipeline.ExecuteAsync(CreateContext(), dispatch, CreateNoopHandler(), CancellationToken.None);

        _ = await act.Should().ThrowAsync<InvalidOperationException>();
        pipeline.Metrics.TotalErrors.Should().Be(1);

        long failingErrors = 0;
        long outerErrors = 0;
        foreach (PerMiddlewareMetrics m in pipeline.MiddlewareMetrics)
        {
            if (m.MiddlewareType == typeof(AsyncYieldingMiddleware))
            {
                outerErrors = m.TotalErrors;
            }
            else
            {
                failingErrors += m.TotalErrors;
            }
        }

        failingErrors.Should().Be(1);
        outerErrors.Should().Be(0, "the outer middleware only passed the downstream failure along");
    }

    [Fact]
    public async Task ExecuteAsync_WhenLaterMiddlewareForwardsContextToken_HandlerKeepsEarlierMiddlewaresToken()
    {
        using CancellationTokenSource narrowed = new();
        narrowed.Cancel();
        List<string> order = [];
        MiddlewarePipeline<IPacket> pipeline = CreatePipeline();
        PacketDispatchOptions<IPacket> dispatch = CreateDispatch();
        pipeline.Use(new NarrowingTokenMiddleware(narrowed.Token));
        pipeline.Use(new OrderA_Middleware(order));
        bool handlerCalled = false;
        PacketHandler<IPacket> handler = CreateHandler(_ => { handlerCalled = true; return default; });

        Func<Task> act = async () => await pipeline.ExecuteAsync(CreateContext(), dispatch, handler, CancellationToken.None);

        _ = await act.Should().ThrowAsync<OperationCanceledException>(
            "the token an earlier middleware passed to next must still reach the handler");
        order.Should().Equal("A");
        handlerCalled.Should().BeFalse();
    }

    // --- Test middleware types ---

    [Fact]
    public async Task Use_AfterMiddlewareHasRun_KeepsItsRecordedMetrics()
    {
        MiddlewarePipeline<IPacket> pipeline = CreatePipeline();
        PacketDispatchOptions<IPacket> dispatch = CreateDispatch();
        List<string> log = [];
        pipeline.Use(new OrderA_Middleware(log));

        await pipeline.ExecuteAsync(CreateContext(), dispatch, CreateNoopHandler(), CancellationToken.None);
        await pipeline.ExecuteAsync(CreateContext(), dispatch, CreateNoopHandler(), CancellationToken.None);
        pipeline.MiddlewareMetrics[0].TotalExecutions.Should().Be(2);

        // Both calls rebuild the pipeline snapshot, which used to start every middleware's metrics from zero.
        pipeline.ConfigureErrorHandling(continueOnError: true);
        pipeline.Use(new OrderB_Middleware(log));

        pipeline.MiddlewareMetrics.Length.Should().Be(2);
        pipeline.MiddlewareMetrics[0].TotalExecutions.Should().Be(2, "reconfiguring the pipeline must not erase the counts already recorded for a middleware");
        pipeline.MiddlewareMetrics[0].MiddlewareType.Should().Be<OrderA_Middleware>();
        pipeline.MiddlewareMetrics[1].TotalExecutions.Should().Be(0);
    }

    [MiddlewareOrder(10)]
    [MiddlewareStage(MiddlewareStage.Inbound)]
    private sealed class NarrowingTokenMiddleware(CancellationToken token) : IPacketMiddleware<IPacket>
    {
        public ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next) => next(token);
    }

    [MiddlewareOrder(100)]
    [MiddlewareStage(MiddlewareStage.Inbound)]
    private sealed class OrderA_Middleware(List<string> log) : IPacketMiddleware<IPacket>
    {
        public ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next)
        {
            log.Add("A");
            return next(context.CancellationToken);
        }
    }

    [MiddlewareOrder(200)]
    [MiddlewareStage(MiddlewareStage.Inbound)]
    private sealed class OrderB_Middleware(List<string> log) : IPacketMiddleware<IPacket>
    {
        public ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next)
        {
            log.Add("B");
            return next(context.CancellationToken);
        }
    }

    [MiddlewareOrder(300)]
    [MiddlewareStage(MiddlewareStage.Inbound)]
    private sealed class OrderC_Middleware(List<string> log) : IPacketMiddleware<IPacket>
    {
        public ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next)
        {
            log.Add("C");
            return next(context.CancellationToken);
        }
    }

    [MiddlewareOrder(400)]
    [MiddlewareStage(MiddlewareStage.Inbound)]
    private sealed class OrderD_Middleware(List<string> log) : IPacketMiddleware<IPacket>
    {
        public ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next)
        {
            log.Add("D");
            return next(context.CancellationToken);
        }
    }

    [MiddlewareOrder(200)]
    [MiddlewareStage(MiddlewareStage.Inbound)]
    private sealed class ShortCircuitMiddleware : IPacketMiddleware<IPacket>
    {
        public ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next) => default;
    }

    [MiddlewareOrder(600)]
    [MiddlewareStage(MiddlewareStage.Inbound)]
    private sealed class ThrowingMiddleware : IPacketMiddleware<IPacket>
    {
        public ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next)
            => throw new InvalidOperationException("test-exception");
    }

    [MiddlewareOrder(600)]
    [MiddlewareStage(MiddlewareStage.Inbound)]
    private sealed class AsyncThrowingMiddleware : IPacketMiddleware<IPacket>
    {
        public async ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next)
        {
            await Task.Yield();
            throw new InvalidOperationException("test-exception");
        }
    }

    [Fact]
    public async Task ExecuteAsync_ContinueOnErrorAndHandlerIsCancelled_PropagatesCancellationWithoutBlamingMiddleware()
    {
        List<string> log = [];
        MiddlewarePipeline<IPacket> pipeline = CreatePipeline();
        PacketDispatchOptions<IPacket> dispatch = CreateDispatch();
        pipeline.Use(new CancellationProbeMiddleware(log));
        pipeline.Use(new AsyncYieldingMiddleware(log));
        pipeline.ConfigureErrorHandling(continueOnError: true, (_, type) => log.Add("Error:" + type.Name));

        using CancellationTokenSource cts = new();
        PacketHandler<IPacket> handler = CreateHandler(_ =>
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        });

        await pipeline.ExecuteAsync(CreateContext(), dispatch, handler, cts.Token);

        log.Should().Equal("Async1", "Cancelled");
        pipeline.Metrics.TotalErrors.Should().Be(0, "a cancelled handler is not a middleware failure");
        foreach (PerMiddlewareMetrics m in pipeline.MiddlewareMetrics)
        {
            m.TotalErrors.Should().Be(0, $"{m.MiddlewareType.Name} only passed the cancellation along");
        }
    }

    [Fact]
    public async Task ExecuteAsync_ContinueOnErrorAndHandlerFails_PropagatesHandlerFailureWithoutBlamingMiddleware()
    {
        List<string> log = [];
        MiddlewarePipeline<IPacket> pipeline = CreatePipeline();
        PacketDispatchOptions<IPacket> dispatch = CreateDispatch();
        pipeline.Use(new AsyncYieldingMiddleware(log));
        pipeline.ConfigureErrorHandling(continueOnError: true, (_, type) => log.Add("Error:" + type.Name));
        PacketHandler<IPacket> handler = CreateHandler(_ => throw new InvalidOperationException("handler-boom"));

        Func<Task> act = async () => await pipeline.ExecuteAsync(CreateContext(), dispatch, handler, CancellationToken.None);

        _ = await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("handler-boom");
        log.Should().Equal("Async1");
        foreach (PerMiddlewareMetrics m in pipeline.MiddlewareMetrics)
        {
            m.TotalErrors.Should().Be(0, $"{m.MiddlewareType.Name} only passed the handler failure along");
        }
    }

    [Fact]
    public async Task ExecuteAsync_ContinueOnErrorAndLaterStageFailsSynchronously_DoesNotBlameInboundMiddleware()
    {
        List<string> log = [];
        MiddlewarePipeline<IPacket> pipeline = CreatePipeline();
        PacketDispatchOptions<IPacket> dispatch = CreateDispatch();
        pipeline.Use(new ContinueInboundMiddleware(log));
        pipeline.Use(new SyncThrowingOutboundMiddleware());
        pipeline.ConfigureErrorHandling(continueOnError: true, (_, type) =>
        {
            log.Add("Error:" + type.Name);
            if (type == typeof(SyncThrowingOutboundMiddleware))
            {
                throw new InvalidOperationException("error-handler-boom");
            }
        });

        // Everything here completes synchronously, so the failure leaves the outbound stage as a synchronous throw.
        Func<Task> act = async () => await pipeline.ExecuteAsync(CreateContext(), dispatch, CreateNoopHandler(), CancellationToken.None);

        _ = await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("error-handler-boom");
        log.Should().Equal("Inbound", "Error:" + nameof(SyncThrowingOutboundMiddleware));
        foreach (PerMiddlewareMetrics m in pipeline.MiddlewareMetrics)
        {
            if (m.MiddlewareType == typeof(ContinueInboundMiddleware))
            {
                m.TotalErrors.Should().Be(0, "the inbound middleware only passed the later failure along");
            }
        }
    }

    [MiddlewareOrder(10)]
    [MiddlewareStage(MiddlewareStage.Outbound)]
    private sealed class SyncThrowingOutboundMiddleware : IPacketMiddleware<IPacket>
    {
        public ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next)
            => throw new InvalidOperationException("outbound-boom");
    }

    [MiddlewareOrder(100)]
    [MiddlewareStage(MiddlewareStage.Inbound)]
    private sealed class CancellationProbeMiddleware(List<string> log) : IPacketMiddleware<IPacket>
    {
        public async ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next)
        {
            try
            {
                await next(context.CancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                log.Add("Cancelled");
            }
        }
    }

    [MiddlewareOrder(150)]
    [MiddlewareStage(MiddlewareStage.Inbound)]
    private sealed class AsyncYieldingMiddleware(List<string> log) : IPacketMiddleware<IPacket>
    {
        public async ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next)
        {
            await Task.Yield();
            log.Add("Async1");
            await next(context.CancellationToken).ConfigureAwait(false);
        }
    }

    [MiddlewareOrder(10)]
    [MiddlewareStage(MiddlewareStage.Inbound)]
    private sealed class FailingContinueMiddleware(List<string> log, bool failAsynchronously, bool throwAfterNext) : IPacketMiddleware<IPacket>
    {
        public ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next)
        {
            log.Add("Failing");
            return failAsynchronously ? this.FAIL_ASYNC(context, next) : this.FAIL_SYNC(context, next);
        }

        private ValueTask FAIL_SYNC(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next)
        {
            if (throwAfterNext)
            {
                next(context.CancellationToken).GetAwaiter().GetResult();
            }

            throw new InvalidOperationException("continue-boom");
        }

        private async ValueTask FAIL_ASYNC(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next)
        {
            await Task.Yield();
            if (throwAfterNext)
            {
                await next(context.CancellationToken).ConfigureAwait(false);
            }

            throw new InvalidOperationException("continue-boom");
        }
    }

    [MiddlewareOrder(20)]
    [MiddlewareStage(MiddlewareStage.Inbound)]
    private sealed class ContinueInboundMiddleware(List<string> log) : IPacketMiddleware<IPacket>
    {
        public ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next)
        {
            log.Add("Inbound");
            return next(context.CancellationToken);
        }
    }

    [MiddlewareOrder(10)]
    [MiddlewareStage(MiddlewareStage.Outbound, AlwaysExecute = true)]
    private sealed class ContinueOutboundAlwaysMiddleware(List<string> log) : IPacketMiddleware<IPacket>
    {
        public ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next)
        {
            log.Add("OutboundAlways");
            return next(context.CancellationToken);
        }
    }

    // Outbound runs in descending order, so order 5 runs after ContinueOutboundMiddleware (order 10).
    [MiddlewareOrder(5)]
    [MiddlewareStage(MiddlewareStage.Outbound)]
    private sealed class ContinueLastOutboundMiddleware(List<string> log) : IPacketMiddleware<IPacket>
    {
        public ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next)
        {
            log.Add("LastOutbound");
            return next(context.CancellationToken);
        }
    }

    [MiddlewareOrder(10)]
    [MiddlewareStage(MiddlewareStage.Outbound)]
    private sealed class ContinueOutboundMiddleware(List<string> log) : IPacketMiddleware<IPacket>
    {
        public ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next)
        {
            log.Add("Outbound");
            return next(context.CancellationToken);
        }
    }

    [MiddlewareStage(MiddlewareStage.Inbound)]
    private sealed class DelayMiddleware : IPacketMiddleware<IPacket>
    {
        public async ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next)
        {
            await Task.Delay(50, context.CancellationToken).ConfigureAwait(false);
            await next(context.CancellationToken).ConfigureAwait(false);
        }
    }

    [MiddlewareOrder(0)]
    [MiddlewareStage(MiddlewareStage.Inbound)]
    private sealed class NoOpMiddleware : IPacketMiddleware<IPacket>
    {
        public ValueTask InvokeAsync(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next)
            => next(context.CancellationToken);
    }
}

