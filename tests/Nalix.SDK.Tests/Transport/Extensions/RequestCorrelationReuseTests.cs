// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Security;
using Nalix.Abstractions.Serialization;
using Nalix.Codec.DataFrames;
using Nalix.Hosting;
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;
using Nalix.SDK.Tests.TestSupport;
using Xunit;

namespace Nalix.SDK.Tests.Transport.Extensions;

[Collection(TestCollections.RealServer)]
public sealed partial class RequestCorrelationReuseTests : IDisposable
{
    public RequestCorrelationReuseTests()
    {
        TestAssemblySetup.EnsureHighLimits();
        if (!PacketRegistry.IsBuilt)
        {
            PacketRegistry.Build();
        }
    }

    public void Dispose() => Nalix.Framework.Injection.InstanceManager.Instance.Clear(dispose: false);

    [Fact]
    public async Task RequestAsync_ReusedAutoStampedRequestAfterTimeout_DoesNotMatchLateResponse()
    {
        CorrelationTestController.Reset();
        CorrelationTestController.RequestAReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CorrelationTestController.ReleaseResponseA = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CorrelationTestController.ResponseASent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CorrelationTestController.RequestBReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CorrelationTestController.ReleaseResponseB = new(TaskCreationOptions.RunContinuationsAsynchronously);

        (NetworkApplication app, ushort port) = await StartServerAsync();
        try
        {
            using TcpSession session = new(new TransportOptions { Address = "127.0.0.1", Port = port });
            await session.ConnectAsync();

            CorrelationRequestPacket reusedRequest = new() { Value = 11 };

            _ = await Assert.ThrowsAsync<TimeoutException>(async () =>
                await session.RequestAsync<CorrelationResponsePacket>(
                    reusedRequest,
                    options: RequestOptions.Default.WithTimeout(120).WithRetry(0),
                    predicate: null));

            ushort seqA = reusedRequest.Header.SequenceId;
            Assert.NotEqual((ushort)0, seqA);
            await CorrelationTestController.RequestAReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Task coordination = Task.Run(async () =>
            {
                await CorrelationTestController.RequestBReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
                CorrelationTestController.ReleaseResponseA.TrySetResult();
                await CorrelationTestController.ResponseASent.Task.WaitAsync(TimeSpan.FromSeconds(5));
                // Give the socket flush a brief moment so Reply A arrives on the wire before Reply B.
                await Task.Delay(30);
                CorrelationTestController.ReleaseResponseB.TrySetResult();
            });

            reusedRequest.Value = 22;
            CorrelationResponsePacket replyB = await session.RequestAsync<CorrelationResponsePacket>(
                reusedRequest,
                options: RequestOptions.Default.WithTimeout(5_000).WithRetry(0),
                predicate: null);

            await coordination.WaitAsync(TimeSpan.FromSeconds(5));

            ushort seqB = reusedRequest.Header.SequenceId;
            Assert.NotEqual(seqA, seqB);
            Assert.Equal((byte)22, replyB.Value);
            Assert.Equal(seqB, replyB.Header.SequenceId);
        }
        finally
        {
            await app.DeactivateAsync();
            app.Dispose();
        }
    }

    [Fact]
    public async Task TryRequestAsync_ReusedAutoStampedRequestAfterTimeout_DoesNotMatchLateResponse()
    {
        CorrelationTestController.Reset();
        CorrelationTestController.RequestAReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CorrelationTestController.ReleaseResponseA = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CorrelationTestController.ResponseASent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CorrelationTestController.RequestBReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CorrelationTestController.ReleaseResponseB = new(TaskCreationOptions.RunContinuationsAsynchronously);

        (NetworkApplication app, ushort port) = await StartServerAsync();
        try
        {
            using TcpSession session = new(new TransportOptions { Address = "127.0.0.1", Port = port });
            await session.ConnectAsync();

            CorrelationRequestPacket reusedRequest = new() { Value = 11 };

            RequestOutcome<CorrelationResponsePacket> outcomeA = await session.TryRequestAsync<CorrelationResponsePacket>(
                reusedRequest,
                options: RequestOptions.Default.WithTimeout(120).WithRetry(0),
                predicate: null);

            Assert.Equal(RequestOutcomeKind.TimedOut, outcomeA.Kind);
            ushort seqA = reusedRequest.Header.SequenceId;
            Assert.NotEqual((ushort)0, seqA);
            await CorrelationTestController.RequestAReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Task coordination = Task.Run(async () =>
            {
                await CorrelationTestController.RequestBReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
                CorrelationTestController.ReleaseResponseA.TrySetResult();
                await CorrelationTestController.ResponseASent.Task.WaitAsync(TimeSpan.FromSeconds(5));
                await Task.Delay(30);
                CorrelationTestController.ReleaseResponseB.TrySetResult();
            });

            reusedRequest.Value = 22;
            RequestOutcome<CorrelationResponsePacket> outcomeB = await session.TryRequestAsync<CorrelationResponsePacket>(
                reusedRequest,
                options: RequestOptions.Default.WithTimeout(5_000).WithRetry(0),
                predicate: null);

            await coordination.WaitAsync(TimeSpan.FromSeconds(5));

            ushort seqB = reusedRequest.Header.SequenceId;
            Assert.Equal(RequestOutcomeKind.Ok, outcomeB.Kind);
            Assert.NotNull(outcomeB.Value);
            Assert.NotEqual(seqA, seqB);
            Assert.Equal((byte)22, outcomeB.Value!.Value);
            Assert.Equal(seqB, outcomeB.Value!.Header.SequenceId);
        }
        finally
        {
            await app.DeactivateAsync();
            app.Dispose();
        }
    }

    [Fact]
    public async Task RequestAsync_WithPredicateOnReusedAutoStampedRequest_StampsNewSequenceIdAndMatches()
    {
        CorrelationTestController.Reset();
        CorrelationTestController.ImmediateEcho = true;

        (NetworkApplication app, ushort port) = await StartServerAsync();
        try
        {
            using TcpSession session = new(new TransportOptions { Address = "127.0.0.1", Port = port });
            await session.ConnectAsync();

            CorrelationRequestPacket reusedRequest = new() { Value = 11 };

            CorrelationResponsePacket reply1 = await session.RequestAsync<CorrelationResponsePacket>(
                reusedRequest,
                options: RequestOptions.Default.WithTimeout(5_000).WithRetry(0),
                predicate: r => r.Value == 11);

            ushort seq1 = reusedRequest.Header.SequenceId;
            Assert.Equal((byte)11, reply1.Value);

            reusedRequest.Value = 22;
            CorrelationResponsePacket reply2 = await session.RequestAsync<CorrelationResponsePacket>(
                reusedRequest,
                options: RequestOptions.Default.WithTimeout(5_000).WithRetry(0),
                predicate: r => r.Value == 22);

            ushort seq2 = reusedRequest.Header.SequenceId;
            Assert.NotEqual(seq1, seq2);
            Assert.Equal((byte)22, reply2.Value);
        }
        finally
        {
            await app.DeactivateAsync();
            app.Dispose();
        }
    }

    [Fact]
    public async Task TryRequestAsync_WithPredicateOnReusedAutoStampedRequest_StampsNewSequenceIdAndMatches()
    {
        CorrelationTestController.Reset();
        CorrelationTestController.ImmediateEcho = true;

        (NetworkApplication app, ushort port) = await StartServerAsync();
        try
        {
            using TcpSession session = new(new TransportOptions { Address = "127.0.0.1", Port = port });
            await session.ConnectAsync();

            CorrelationRequestPacket reusedRequest = new() { Value = 11 };

            RequestOutcome<CorrelationResponsePacket> outcome1 = await session.TryRequestAsync<CorrelationResponsePacket>(
                reusedRequest,
                options: RequestOptions.Default.WithTimeout(5_000).WithRetry(0),
                predicate: r => r.Value == 11);

            ushort seq1 = reusedRequest.Header.SequenceId;
            Assert.Equal(RequestOutcomeKind.Ok, outcome1.Kind);
            Assert.Equal((byte)11, outcome1.Value!.Value);

            reusedRequest.Value = 22;
            RequestOutcome<CorrelationResponsePacket> outcome2 = await session.TryRequestAsync<CorrelationResponsePacket>(
                reusedRequest,
                options: RequestOptions.Default.WithTimeout(5_000).WithRetry(0),
                predicate: r => r.Value == 22);

            ushort seq2 = reusedRequest.Header.SequenceId;
            Assert.Equal(RequestOutcomeKind.Ok, outcome2.Kind);
            Assert.NotEqual(seq1, seq2);
            Assert.Equal((byte)22, outcome2.Value!.Value);
        }
        finally
        {
            await app.DeactivateAsync();
            app.Dispose();
        }
    }

    [Fact]
    public async Task RequestAsync_WithCallerManagedSequenceId_PreservesExplicitId()
    {
        CorrelationTestController.Reset();
        CorrelationTestController.ImmediateEcho = true;

        (NetworkApplication app, ushort port) = await StartServerAsync();
        try
        {
            using TcpSession session = new(new TransportOptions { Address = "127.0.0.1", Port = port });
            await session.ConnectAsync();

            CorrelationRequestPacket request = new() { Value = 33 };
            Nalix.Abstractions.Primitives.PacketHeader header = request.Header;
            header.SequenceId = 4321;
            request.Header = header;

            CorrelationResponsePacket reply1 = await session.RequestAsync<CorrelationResponsePacket>(
                request,
                options: RequestOptions.Default.WithTimeout(5_000).WithRetry(0),
                predicate: null);

            Assert.Equal((ushort)4321, request.Header.SequenceId);
            Assert.Equal((ushort)4321, reply1.Header.SequenceId);

            request.Value = 44;
            CorrelationResponsePacket reply2 = await session.RequestAsync<CorrelationResponsePacket>(
                request,
                options: RequestOptions.Default.WithTimeout(5_000).WithRetry(0),
                predicate: null);

            Assert.Equal((ushort)4321, request.Header.SequenceId);
            Assert.Equal((ushort)4321, reply2.Header.SequenceId);
            Assert.Equal((byte)44, reply2.Value);
        }
        finally
        {
            await app.DeactivateAsync();
            app.Dispose();
        }
    }

    [Fact]
    public async Task RequestAsync_WithRetries_KeepsSameSequenceIdAcrossAttempts()
    {
        CorrelationTestController.Reset();
        CorrelationTestController.DropFirstAttempt = true;

        (NetworkApplication app, ushort port) = await StartServerAsync();
        try
        {
            using TcpSession session = new(new TransportOptions { Address = "127.0.0.1", Port = port });
            await session.ConnectAsync();

            CorrelationRequestPacket request = new() { Value = 55 };
            CorrelationResponsePacket reply = await session.RequestAsync<CorrelationResponsePacket>(
                request,
                options: RequestOptions.Default.WithTimeout(180).WithRetry(2),
                predicate: null);

            Assert.Equal((byte)55, reply.Value);
            Assert.Equal(2, CorrelationTestController.ObservedSequenceIds.Count);
            ushort[] observed = [.. CorrelationTestController.ObservedSequenceIds];
            Assert.Equal(observed[0], observed[1]);
            Assert.Equal(request.Header.SequenceId, observed[1]);
            Assert.NotEqual((ushort)0, observed[0]);
        }
        finally
        {
            await app.DeactivateAsync();
            app.Dispose();
        }
    }

    private static async Task<(NetworkApplication App, ushort Port)> StartServerAsync()
    {
        int port = TestEnvironment.GetFreePort();
        NetworkApplicationBuilder builder = NetworkApplication.CreateBuilder();
        builder.MapTcp<IntegrationTestProtocol>().OnPort((ushort)port);
        builder.MapHandlers(typeof(CorrelationTestController));

        NetworkApplication app = builder.Build();
        await app.ActivateAsync();
        return (app, (ushort)port);
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class CorrelationRequestPacket :
        PacketBase<CorrelationRequestPacket>,
        IFixedSizeSerializable,
        IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 0x7B20;

        [SerializeOrder(0)]
        public byte Value { get; set; }
    }

    [Packet]
    [GenerateFormatter]
    [SerializePackable(SerializeLayout.Explicit)]
    public sealed partial class CorrelationResponsePacket :
        PacketBase<CorrelationResponsePacket>,
        IFixedSizeSerializable,
        IPacketStaticOpcode
    {
        public static ushort StaticOpCode => 0x7B21;

        [SerializeOrder(0)]
        public byte Value { get; set; }
    }

    [PacketHandler("Tests.CorrelationReuse")]
    public static class CorrelationTestController
    {
        public static bool ImmediateEcho { get; set; }
        public static bool DropFirstAttempt { get; set; }
        public static ConcurrentQueue<ushort> ObservedSequenceIds { get; } = new();

        public static TaskCompletionSource? RequestAReceived { get; set; }
        public static TaskCompletionSource? ReleaseResponseA { get; set; }
        public static TaskCompletionSource? ResponseASent { get; set; }
        public static TaskCompletionSource? RequestBReceived { get; set; }
        public static TaskCompletionSource? ReleaseResponseB { get; set; }

        private static int s_attemptCount;

        public static void Reset()
        {
            ImmediateEcho = false;
            DropFirstAttempt = false;
            s_attemptCount = 0;
            while (ObservedSequenceIds.TryDequeue(out _))
            {
            }

            RequestAReceived = null;
            ReleaseResponseA = null;
            ResponseASent = null;
            RequestBReceived = null;
            ReleaseResponseB = null;
        }

        [PacketPermission(PermissionLevel.NONE)]
        [PacketOpcode(0x7B20)]
        public static async ValueTask HandleAsync(IPacketContext<CorrelationRequestPacket> context)
        {
            ObservedSequenceIds.Enqueue(context.Packet.Header.SequenceId);

            if (DropFirstAttempt && Interlocked.Increment(ref s_attemptCount) == 1)
            {
                return;
            }

            byte val = context.Packet.Value;

            if (!ImmediateEcho)
            {
                if (val == 11)
                {
                    RequestAReceived?.TrySetResult();
                    if (ReleaseResponseA is not null)
                    {
                        await ReleaseResponseA.Task.ConfigureAwait(false);
                    }
                }
                else if (val == 22)
                {
                    RequestBReceived?.TrySetResult();
                    if (ReleaseResponseB is not null)
                    {
                        await ReleaseResponseB.Task.ConfigureAwait(false);
                    }
                }
            }

            CorrelationResponsePacket reply = new() { Value = val };
            await context.Sender.ReplyAsync(reply).ConfigureAwait(false);

            if (!ImmediateEcho && val == 11)
            {
                ResponseASent?.TrySetResult();
            }
        }
    }
}
