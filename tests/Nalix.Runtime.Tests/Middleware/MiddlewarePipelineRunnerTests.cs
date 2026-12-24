// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Reflection;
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

public sealed class MiddlewarePipelineRunnerTests
{
    private static readonly TimeSpan s_timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public void ExecuteAsync_WhenChainRunsInsideChainOnSameThread_EachSeesItsOwnContextAndToken()
    {
        MiddlewarePipeline<IPacket> inner = new();
        MiddlewarePipeline<IPacket> outer = new();
        PacketDispatchOptions<IPacket> dispatch = new();
        using CancellationTokenSource outerCts = new();
        using CancellationTokenSource innerCts = new();
        List<(IPacket Packet, CancellationToken Token)> seen = [];

        ValueTask Probe(IPacketContext<IPacket> context, Func<CancellationToken, ValueTask> next)
        {
            seen.Add((context.Packet, context.CancellationToken));
            return next(context.CancellationToken);
        }

        inner.Use(new PipelineFactory.Inbound(Probe));
        outer.Use(new PipelineFactory.Inbound(Probe));
        outer.Use(new PipelineFactory.Outbound(Probe));

        PacketContext<IPacket> innerContext = PipelineFactory.Context();
        innerContext.CancellationToken = innerCts.Token;
        PacketContext<IPacket> outerContext = PipelineFactory.Context();
        outerContext.CancellationToken = outerCts.Token;
        PacketHandler<IPacket> innerHandler = PipelineFactory.Handler(static _ => default);
        PacketHandler<IPacket> outerHandler = PipelineFactory.Handler(context =>
        {
            inner.ExecuteAsync(innerContext, dispatch, innerHandler, innerCts.Token).GetAwaiter().GetResult();
            return default;
        });
        // The first run leaves a runner waiting on this thread, which the outer chain below then takes.
        inner.ExecuteAsync(innerContext, dispatch, innerHandler, innerCts.Token).GetAwaiter().GetResult();
        innerContext.CancellationToken = innerCts.Token;
        seen.Clear();

        outer.ExecuteAsync(outerContext, dispatch, outerHandler, outerCts.Token).GetAwaiter().GetResult();

        seen.Should().Equal(
            (outerContext.Packet, outerCts.Token),
            (innerContext.Packet, innerCts.Token),
            (outerContext.Packet, outerCts.Token));
        AssertWaitingRunnerHoldsNothing();
    }

    [Fact]
    public async Task ExecuteAsync_WhenChainsSuspendAndEndOnOtherThreads_EachSeesItsOwnContextTokenAndPacket()
    {
        MiddlewarePipeline<IPacket> pipeline = new();
        PacketDispatchOptions<IPacket> dispatch = new();
        Dictionary<IPacketContext<IPacket>, TaskCompletionSource> gates = [];
        List<(IPacketContext<IPacket> Context, IPacket Packet, CancellationToken Token)> after = [];
        pipeline.Use(new PipelineFactory.Inbound(async (context, next) =>
        {
            IPacket packet = context.Packet;
            await next(context.CancellationToken).ConfigureAwait(false);
            after.Add((context, packet, context.CancellationToken));
            context.Packet.Should().BeSameAs(packet);
        }));
        PacketHandler<IPacket> handler = PipelineFactory.Handler(
            async context =>
            {
                await gates[context].Task.ConfigureAwait(false);
                return null;
            });

        PacketContext<IPacket>[] contexts = [PipelineFactory.Context(), PipelineFactory.Context(), PipelineFactory.Context()];
        using CancellationTokenSource first = new(), second = new(), third = new();
        CancellationToken[] tokens = [first.Token, second.Token, third.Token];
        List<Task> pending = [];
        for (int i = 0; i < contexts.Length; i++)
        {
            gates.Add(contexts[i], new TaskCompletionSource());
            pending.Add(pipeline.ExecuteAsync(contexts[i], dispatch, handler, tokens[i]).AsTask());
        }

        for (int i = contexts.Length - 1; i >= 0; i--)
        {
            Exception? failure = null;
            Thread completer = new(() =>
            {
                try
                {
                    // Runs the rest of the chain on this thread, which leaves its runner waiting here.
                    gates[contexts[i]].SetResult();
                    AssertWaitingRunnerHoldsNothing();
                }
                catch (Exception ex)
                {
                    failure = ex;
                }
            });
            completer.Start();
            completer.Join(s_timeout).Should().BeTrue();
            failure.Should().BeNull();
        }

        await Task.WhenAll(pending).WaitAsync(s_timeout);
        after.Should().Equal(
            (contexts[2], contexts[2].Packet, tokens[2]),
            (contexts[1], contexts[1].Packet, tokens[1]),
            (contexts[0], contexts[0].Packet, tokens[0]));
    }

    // The runner is private on purpose; the test only checks that the one kept for the next packet is empty.
    private static void AssertWaitingRunnerHoldsNothing()
    {
        object? runner = typeof(MiddlewarePipeline<IPacket>)
            .GetField("t_runner", BindingFlags.Static | BindingFlags.NonPublic)!
            .GetValue(null);
        runner.Should().NotBeNull("the runner of the last chain waits on the thread that ended it");

        foreach (FieldInfo field in runner!.GetType().GetFields(BindingFlags.Instance | BindingFlags.NonPublic))
        {
            if (field.Name == "_steps")
            {
                continue; // Bound to the runner and an index only.
            }

            object? value = field.GetValue(runner);
            object? empty = field.FieldType.IsValueType ? Activator.CreateInstance(field.FieldType) : null;
            if (value is Array array)
            {
                array.Length.Should().Be(0, field.Name);
            }
            else
            {
                value.Should().Be(empty, field.Name);
            }
        }
    }
}
