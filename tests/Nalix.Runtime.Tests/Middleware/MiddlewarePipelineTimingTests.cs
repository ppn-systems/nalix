// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading.Tasks;
using FluentAssertions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Runtime.Middleware;
using Nalix.Runtime.Routing;
using Nalix.Runtime.Tests.TestSupport;
using Xunit;

namespace Nalix.Runtime.Tests.Middleware;

/// <summary>Which part of an execution each figure covers, although one clock reading now serves two of them.</summary>
[Collection(TestCollections.HandlerTiming)]
public sealed class MiddlewarePipelineTimingTests
{
    private static readonly TimeSpan s_work = TimeSpan.FromMilliseconds(100);

    [Fact]
    public async Task MiddlewareMetrics_WhenFirstMiddlewareWorksBeforeNext_DoesNotChargeTheSecondForIt()
    {
        MiddlewarePipeline<IPacket> pipeline = new();
        pipeline.Use(new PipelineFactory.Inbound((context, next) =>
        {
            PipelineFactory.Spin(s_work);
            return next(context.CancellationToken);
        }));
        pipeline.Use(PipelineFactory.Pass());

        await pipeline.ExecuteAsync(
            PipelineFactory.Context(), new PacketDispatchOptions<IPacket>(), PipelineFactory.Handler(static _ => default));

        TimeSpan.FromTicks(pipeline.MiddlewareMetrics[0].TotalExecutionTicks).Should().BeGreaterThanOrEqualTo(s_work);
        TimeSpan.FromTicks(pipeline.MiddlewareMetrics[1].TotalExecutionTicks).Should().BeLessThan(s_work);
    }

    [Fact]
    public async Task MiddlewareMetrics_WithOnlyOutboundMiddleware_DoesNotChargeItForTheHandler()
    {
        MiddlewarePipeline<IPacket> pipeline = new();
        pipeline.Use(new PipelineFactory.Outbound(static (context, next) => next(context.CancellationToken)));

        await pipeline.ExecuteAsync(
            PipelineFactory.Context(), new PacketDispatchOptions<IPacket>(), PipelineFactory.Handler(static _ =>
            {
                PipelineFactory.Spin(s_work);
                return default;
            }));

        pipeline.MiddlewareMetrics[0].TotalExecutions.Should().Be(1);
        TimeSpan.FromTicks(pipeline.MiddlewareMetrics[0].TotalExecutionTicks).Should().BeLessThan(s_work);
        TimeSpan.FromTicks(pipeline.Metrics.TotalExecutionTicks).Should().BeGreaterThanOrEqualTo(s_work);
    }

    [Fact]
    public async Task Metrics_WhenFirstMiddlewareFailsAfterNext_StillCoversItsWork()
    {
        MiddlewarePipeline<IPacket> pipeline = new();
        pipeline.Use(new PipelineFactory.Inbound(static async (context, next) =>
        {
            await next(context.CancellationToken).ConfigureAwait(false);
            PipelineFactory.Spin(s_work);
            throw new InvalidOperationException("after-next");
        }));
        pipeline.Use(PipelineFactory.Pass());

        Func<Task> act = async () => await pipeline.ExecuteAsync(
            PipelineFactory.Context(), new PacketDispatchOptions<IPacket>(), PipelineFactory.Handler(static _ => default));

        _ = await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("after-next");
        TimeSpan.FromTicks(pipeline.Metrics.TotalExecutionTicks).Should().BeGreaterThanOrEqualTo(s_work);
    }
}
