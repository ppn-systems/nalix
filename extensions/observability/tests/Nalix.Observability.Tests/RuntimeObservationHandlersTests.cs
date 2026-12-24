// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Nalix.Abstractions;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Security;
using Nalix.Codec.DataFrames;
using Nalix.Framework;
using Nalix.Observability.Contracts;
using Nalix.Observability.Internal;
using Nalix.Observability.Internal.History;
using Nalix.Observability.Tests.TestSupport;
using NSubstitute;

namespace Nalix.Observability.Tests;

/// <summary>
/// Verifies the chunks and payloads returned by <see cref="RuntimeObservationHandlers"/>.
/// </summary>
[Collection(TestCollections.ObservabilityState)]
public sealed class RuntimeObservationHandlersTests
{
    [Fact]
    public async Task HandleAsync_WhenNoTargetsRequested_ReturnsMalformedPacket()
    {
        using RuntimeObservation request = PacketBase<RuntimeObservation>.Create();
        request.Initialize(RuntimeObservationStage.REQUEST, RuntimeObservationTargets.NONE);

        List<RuntimeObservation> chunks = await ObservationChunks.CollectAsync(RuntimeObservationHandlers.HandleAsync(CreateContext(request)));
        try
        {
            RuntimeObservation response = Assert.Single(chunks);
            Assert.Equal(RuntimeObservationStage.RESPONSE, response.Stage);
            Assert.Equal(ProtocolReason.MALFORMED_PACKET, response.Reason);
            Assert.True(response.ObservationData.IsEmpty);
        }
        finally
        {
            ObservationChunks.DisposeAll(chunks);
        }
    }

    [Fact]
    public async Task HandleAsync_WhenOnlyUnregisteredTargetsRequested_ReturnsNotFound()
    {
        _ = ReportRegistry.Instance.Unregister<IReportable>(CoreTelemetryTarget.TokenBucketLimiter);
        using RuntimeObservation request = PacketBase<RuntimeObservation>.Create();
        request.Initialize(RuntimeObservationStage.REQUEST, RuntimeObservationTargets.TOKEN_BUCKET_LIMITER);

        List<RuntimeObservation> chunks = await ObservationChunks.CollectAsync(RuntimeObservationHandlers.HandleAsync(CreateContext(request)));
        try
        {
            RuntimeObservation response = Assert.Single(chunks);
            Assert.Equal(RuntimeObservationStage.RESPONSE, response.Stage);
            Assert.Equal(ProtocolReason.NOT_FOUND, response.Reason);
            Assert.True(response.SampledAt > 0);
            Assert.True(response.ObservationData.IsEmpty);
        }
        finally
        {
            ObservationChunks.DisposeAll(chunks);
        }
    }

    [Fact]
    public async Task HandleAsync_WhenProcessRequested_ReturnsSampledPayload()
    {
        using RuntimeObservation request = PacketBase<RuntimeObservation>.Create();
        request.Initialize(RuntimeObservationStage.REQUEST, RuntimeObservationTargets.PROCESS);

        List<RuntimeObservation> chunks = await ObservationChunks.CollectAsync(RuntimeObservationHandlers.HandleAsync(CreateContext(request)));
        try
        {
            RuntimeObservation response = Assert.Single(chunks);
            Assert.Equal(ProtocolReason.NONE, response.Reason);
            Assert.Equal(RuntimeObservationTargets.PROCESS, response.Targets);
            Assert.True(response.SampledAt > 0);
            Assert.False(response.ObservationData.IsEmpty);

            using JsonDocument document = JsonDocument.Parse(response.ObservationData);
            Assert.Equal(JsonValueKind.Object, document.RootElement.GetProperty(RuntimeObservationSections.Process).ValueKind);
        }
        finally
        {
            ObservationChunks.DisposeAll(chunks);
        }
    }

    [Fact]
    public async Task HandleAsync_WhenSnapshotExceedsBudget_StreamsChunksWithRequestSequenceId()
    {
        const ushort SequenceId = 7;
        RuntimeObservationTargets requested = RuntimeObservationTargets.CONCURRENCY_GATE | RuntimeObservationTargets.TOKEN_BUCKET_LIMITER;
        int originalBudget = ObservabilityLimits.PayloadBudget;
        ReportRegistry.Instance.Register<IReportable>(CoreTelemetryTarget.ConcurrencyGate, new ArrayReportable(items: 40, itemChars: 100));
        ReportRegistry.Instance.Register<IReportable>(CoreTelemetryTarget.TokenBucketLimiter, new ArrayReportable(items: 40, itemChars: 100));
        try
        {
            ObservabilityLimits.PayloadBudget = ObservabilityLimits.MinPayloadBytes;
            using RuntimeObservation request = PacketBase<RuntimeObservation>.Create();
            request.Initialize(RuntimeObservationStage.REQUEST, requested);
            request.SequenceId = SequenceId;

            List<RuntimeObservation> chunks = await ObservationChunks.CollectAsync(RuntimeObservationHandlers.HandleAsync(CreateContext(request)));
            try
            {
                Assert.True(chunks.Count > 1, $"expected several chunks, got {chunks.Count}");
                RuntimeObservationTargets union = RuntimeObservationTargets.NONE;
                foreach (RuntimeObservation chunk in chunks)
                {
                    Assert.Equal(RuntimeObservationStage.RESPONSE, chunk.Stage);
                    Assert.Equal(SequenceId, chunk.SequenceId);
                    Assert.True(chunk.ObservationData.Length <= ObservabilityLimits.MinPayloadBytes);
                    union |= chunk.Targets;
                }

                Assert.Equal(requested, union);
            }
            finally
            {
                ObservationChunks.DisposeAll(chunks);
            }
        }
        finally
        {
            ObservabilityLimits.PayloadBudget = originalBudget;
            _ = ReportRegistry.Instance.Unregister<IReportable>(CoreTelemetryTarget.ConcurrencyGate);
            _ = ReportRegistry.Instance.Unregister<IReportable>(CoreTelemetryTarget.TokenBucketLimiter);
        }
    }

    [Fact]
    public async Task HandleAsync_WhenHistoryDisabled_ReturnsOperationUnsupported()
    {
        HistoryRecorder.Current?.Dispose();
        using RuntimeObservation request = HistoryRequest("""{"from":1,"to":2}""");

        List<RuntimeObservation> chunks = await ObservationChunks.CollectAsync(RuntimeObservationHandlers.HandleAsync(CreateContext(request)));
        try
        {
            RuntimeObservation response = Assert.Single(chunks);
            Assert.Equal(RuntimeObservationStage.HISTORY_RESPONSE, response.Stage);
            Assert.Equal(ProtocolReason.OPERATION_UNSUPPORTED, response.Reason);
        }
        finally
        {
            ObservationChunks.DisposeAll(chunks);
        }
    }

    [Fact]
    public async Task HandleAsync_WhenHistoryQueried_ReturnsCatalogThenSeries()
    {
        string directory = Path.Combine(Path.GetTempPath(), "nxh-" + Path.GetRandomFileName());
        HistoryRecorder.Start(new ObservabilityOptions { HistoryDirectory = directory, HistoryTargets = RuntimeObservationTargets.PROCESS });
        try
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            HistoryRecorder.Current!.Sample(now);

            using RuntimeObservation malformed = HistoryRequest("""{"from":5,"to":1}""");
            List<RuntimeObservation> rejectedChunks = await ObservationChunks.CollectAsync(RuntimeObservationHandlers.HandleAsync(CreateContext(malformed)));
            try
            {
                Assert.Equal(ProtocolReason.MALFORMED_PACKET, Assert.Single(rejectedChunks).Reason);
            }
            finally
            {
                ObservationChunks.DisposeAll(rejectedChunks);
            }

            using RuntimeObservation catalogRequest = HistoryRequest($$"""{"from":{{now - 1000}},"to":{{now + 1000}}}""");
            List<RuntimeObservation> catalogChunks = await ObservationChunks.CollectAsync(RuntimeObservationHandlers.HandleAsync(CreateContext(catalogRequest)));
            try
            {
                RuntimeObservation catalog = Assert.Single(catalogChunks);
                using JsonDocument json = JsonDocument.Parse(catalog.ObservationData);
                Assert.Equal(ProtocolReason.NONE, catalog.Reason);
                Assert.Single(json.RootElement.GetProperty(RuntimeObservationHistory.Days).EnumerateArray());
            }
            finally
            {
                ObservationChunks.DisposeAll(catalogChunks);
            }

            using RuntimeObservation seriesRequest = HistoryRequest($$"""{"from":{{now - 1000}},"to":{{now + 1000}},"points":4,"metrics":["Process.WorkingSetBytes"]}""");
            List<RuntimeObservation> seriesChunks = await ObservationChunks.CollectAsync(RuntimeObservationHandlers.HandleAsync(CreateContext(seriesRequest)));
            try
            {
                RuntimeObservation series = Assert.Single(seriesChunks);
                using JsonDocument json = JsonDocument.Parse(series.ObservationData);
                JsonElement avg = json.RootElement.GetProperty(RuntimeObservationHistory.Series).GetProperty("Process.WorkingSetBytes").GetProperty(RuntimeObservationHistory.Average);
                Assert.Contains(avg.EnumerateArray(), v => v.ValueKind == JsonValueKind.Number && v.GetDouble() > 0);
            }
            finally
            {
                ObservationChunks.DisposeAll(seriesChunks);
            }
        }
        finally
        {
            HistoryRecorder.Current?.Dispose();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("""{"from":-9223372036854775808,"to":9223372036854775807}""")]
    [InlineData("""{"from":-9223372036854775808,"to":9223372036854775807,"metrics":["Process.WorkingSetBytes"]}""")]
    [InlineData("""{"from":0,"to":9223372036854775807,"metrics":["Process.WorkingSetBytes"]}""")]
    [InlineData("""{"from":1,"to":253402300800000}""")]
    [InlineData("""{"from":1,"to":253402300800000,"metrics":["Process.WorkingSetBytes"]}""")]
    public async Task HandleAsync_WhenHistoryRangeIsExtreme_ReturnsMalformedWithoutThrowing(string json)
    {
        string directory = Path.Combine(Path.GetTempPath(), "nxh-" + Path.GetRandomFileName());
        HistoryRecorder.Start(new ObservabilityOptions { HistoryDirectory = directory, HistoryTargets = RuntimeObservationTargets.PROCESS });
        try
        {
            HistoryRecorder.Current!.Sample(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

            using RuntimeObservation request = HistoryRequest(json);
            List<RuntimeObservation> chunks = await ObservationChunks.CollectAsync(RuntimeObservationHandlers.HandleAsync(CreateContext(request)));
            try
            {
                RuntimeObservation response = Assert.Single(chunks);
                Assert.Equal(ProtocolReason.MALFORMED_PACKET, response.Reason);
            }
            finally
            {
                ObservationChunks.DisposeAll(chunks);
            }
        }
        finally
        {
            HistoryRecorder.Current?.Dispose();
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task HandleAsync_WhenSeriesMetricNamesEncodeLong_KeepsResponseWithinPayloadBudget()
    {
        string directory = Path.Combine(Path.GetTempPath(), "nxh-" + Path.GetRandomFileName());
        long day = HistoryTestSupport.Day;
        long to = day + 86_399_999;

        // 32 recordable names of 254 bytes whose '+' characters the JSON writer escapes to six bytes each.
        List<string> metrics = [.. Enumerable.Range(0, HistoryQuery.MaxMetrics).Select(i => "S." + new string('+', 249) + i.ToString("D3", System.Globalization.CultureInfo.InvariantCulture))];
        int points = HistoryQuery.MaxPoints;
        long step = Math.Max(1, (to - day + points - 1) / points);
        double[] longest = [-1.021258444374908E-22, -1.0212586337015253E-22];
        using (HistoryWriter writer = new(directory))
        {
            for (int b = 0; b < points; b++)
            {
                double value = longest[b % 2];
                HistoryTestSupport.WriteSample(writer, day + (b * step), [.. metrics.Select(m => (m, value))]);
            }
        }

        HistoryRecorder.Start(new ObservabilityOptions { HistoryDirectory = directory, HistoryTargets = RuntimeObservationTargets.PROCESS, HistoryRetentionDays = 100_000 });
        try
        {
            string query = JsonSerializer.Serialize(new { from = day, to, points, metrics });
            using RuntimeObservation request = HistoryRequest(query);
            List<RuntimeObservation> chunks = await ObservationChunks.CollectAsync(RuntimeObservationHandlers.HandleAsync(CreateContext(request)));
            try
            {
                RuntimeObservation response = Assert.Single(chunks);
                Assert.Equal(ProtocolReason.NONE, response.Reason);
                Assert.True(response.ObservationData.Length <= ObservabilityLimits.PayloadBudget,
                    $"series response is {response.ObservationData.Length} bytes, budget {ObservabilityLimits.PayloadBudget}");
            }
            finally
            {
                ObservationChunks.DisposeAll(chunks);
            }
        }
        finally
        {
            HistoryRecorder.Current?.Dispose();
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task HandleAsync_WhenSeriesMetricNameIsLongerThanAnyRecordable_ReturnsMalformed()
    {
        string directory = Path.Combine(Path.GetTempPath(), "nxh-" + Path.GetRandomFileName());
        HistoryRecorder.Start(new ObservabilityOptions { HistoryDirectory = directory, HistoryTargets = RuntimeObservationTargets.PROCESS });
        try
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string name = new('x', 3_000);
            using RuntimeObservation request = HistoryRequest($$"""{"from":{{now - 1000}},"to":{{now + 1000}},"metrics":["{{name}}"]}""");
            List<RuntimeObservation> chunks = await ObservationChunks.CollectAsync(RuntimeObservationHandlers.HandleAsync(CreateContext(request)));
            try
            {
                Assert.Equal(ProtocolReason.MALFORMED_PACKET, Assert.Single(chunks).Reason);
            }
            finally
            {
                ObservationChunks.DisposeAll(chunks);
            }
        }
        finally
        {
            HistoryRecorder.Current?.Dispose();
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task HandleAsync_WhileAnotherHistoryQuestionHasTheTurn_AnswersAfterItIsPassedOn()
    {
        using TempHistoryDirectory directory = StartHistory();
        try
        {
            using RuntimeObservation request = HistoryRequest(Series);
            await using IAsyncEnumerator<RuntimeObservation> answers =
                RuntimeObservationHandlers.HandleAsync(CreateContext(request)).GetAsyncEnumerator();
            Task<bool> answer;
            using (await TakeTurn())
            {
                answer = answers.MoveNextAsync().AsTask();

                Assert.False(answer.IsCompleted);
            }

            Assert.True(await answer.WaitAsync(Patience));
            using RuntimeObservation response = answers.Current;
            Assert.Equal(ProtocolReason.NONE, response.Reason);
            Assert.False(response.ObservationData.IsEmpty);
        }
        finally
        {
            HistoryRecorder.Current?.Dispose();
        }
    }

    [Fact]
    public async Task HandleAsync_WhenAWaitingHistoryQuestionIsCancelled_RunsNothingAndPassesTheTurnOn()
    {
        using TempHistoryDirectory directory = StartHistory();
        try
        {
            using CancellationTokenSource cancellation = new();
            using RuntimeObservation request = HistoryRequest(Series);
            using (HoldDayFile(directory))
            using (await TakeTurn())
            {
                Task<List<RuntimeObservation>> cancelled = ObservationChunks.CollectAsync(
                    RuntimeObservationHandlers.HandleAsync(CreateContext(request, cancellation.Token)));
                await cancellation.CancelAsync();

                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(Patience));
            }

            await AssertAnswered(request);
        }
        finally
        {
            HistoryRecorder.Current?.Dispose();
        }
    }

    [Fact]
    public async Task HandleAsync_WhenTheConnectionOfAHistoryQuestionIsGone_RunsNothing()
    {
        using TempHistoryDirectory directory = StartHistory();
        try
        {
            using RuntimeObservation request = HistoryRequest(Series);
            IPacketContext<RuntimeObservation> context = CreateContext(request);
            context.Connection.IsDisposed.Returns(true);

            // A query that ran would fail on the held file.
            using (HoldDayFile(directory))
            {
                Assert.Empty(await ObservationChunks.CollectAsync(RuntimeObservationHandlers.HandleAsync(context)).WaitAsync(Patience));
            }

            await AssertAnswered(request);
        }
        finally
        {
            HistoryRecorder.Current?.Dispose();
        }
    }

    [Fact]
    public async Task HandleAsync_WhenAHistoryQuestionFails_PassesTheTurnOn()
    {
        using TempHistoryDirectory directory = StartHistory();
        try
        {
            using RuntimeObservation request = HistoryRequest(Series);
            using (HoldDayFile(directory))
            {
                await Assert.ThrowsAsync<IOException>(() => ObservationChunks.CollectAsync(
                    RuntimeObservationHandlers.HandleAsync(CreateContext(request))).WaitAsync(Patience));
            }

            await AssertAnswered(request);
        }
        finally
        {
            HistoryRecorder.Current?.Dispose();
        }
    }

    // Fails instead of hanging when an earlier question kept the turn.
    private static Task<HistoryTurn.Holder> TakeTurn()
        => HistoryTurn.TryTake(Substitute.For<IConnection>(), CancellationToken.None)!.WaitAsync(Patience);

    // While this is held, a query that reads the day throws an IOException.
    private static FileStream HoldDayFile(TempHistoryDirectory directory)
        => new(directory.DayFile(HistoryTestSupport.Day), FileMode.Open, FileAccess.ReadWrite, FileShare.None);

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static readonly string Series =
        $$"""{"from":{{HistoryTestSupport.Day}},"to":{{HistoryTestSupport.Day + 60_000}},"metrics":["A.Value"]}""";

    // A current recorder whose directory holds one sample.
    private static TempHistoryDirectory StartHistory()
    {
        TempHistoryDirectory directory = new();
        using (HistoryWriter writer = new(directory.FullPath))
        {
            HistoryTestSupport.WriteSample(writer, HistoryTestSupport.Day, ("A.Value", 1));
        }

        HistoryRecorder.Start(new ObservabilityOptions
        {
            HistoryDirectory = directory.FullPath,
            HistoryTargets = RuntimeObservationTargets.PROCESS,
            HistoryRetentionDays = 100_000,
        });
        return directory;
    }

    private static async Task AssertAnswered(RuntimeObservation request)
    {
        List<RuntimeObservation> chunks = await ObservationChunks
            .CollectAsync(RuntimeObservationHandlers.HandleAsync(CreateContext(request))).WaitAsync(Patience);
        try
        {
            Assert.Equal(ProtocolReason.NONE, Assert.Single(chunks).Reason);
        }
        finally
        {
            ObservationChunks.DisposeAll(chunks);
        }
    }

    [Fact]
    public async Task HandleAsync_WhenTheTurnIsFree_LeavesTheCallingThread()
    {
        using TempHistoryDirectory directory = StartHistory();
        try
        {
            using RuntimeObservation request = HistoryRequest(Series);
            using ManualResetEventSlim returned = new();
            IPacketContext<RuntimeObservation> context = CreateContext(request);
            context.Connection.IsDisposed.Returns(call =>
            {
                _ = returned.Wait(Patience);
                return false;
            });
            await using IAsyncEnumerator<RuntimeObservation> answers =
                RuntimeObservationHandlers.HandleAsync(context).GetAsyncEnumerator();

            Task<bool> answer = answers.MoveNextAsync().AsTask();
            bool pending = !answer.IsCompleted;
            returned.Set();

            Assert.True(await answer.WaitAsync(Patience));
            using RuntimeObservation response = answers.Current;
            Assert.True(pending);
        }
        finally
        {
            HistoryRecorder.Current?.Dispose();
        }
    }

    [Fact]
    public async Task HandleAsync_WhenOneConnectionHasManyQuestionsWaiting_AnswersAnotherAfterAtMostTwo()
    {
        using TempHistoryDirectory directory = StartHistory();
        try
        {
            using RuntimeObservation request = HistoryRequest(Series);
            ConcurrentQueue<string> turns = new();
            IPacketContext<RuntimeObservation> many = CreateContext(request);
            IPacketContext<RuntimeObservation> other = CreateContext(request);
            NoteTurns(many.Connection, turns);
            NoteTurns(other.Connection, turns);
            List<Task> answers = [];
            using (await TakeTurn())
            {
                answers.AddRange(Enumerable.Range(0, 200).Select(_ => Answer(many, "A")));
                answers.Add(Answer(other, "B"));
            }

            await Task.WhenAll(answers).WaitAsync(Patience);

            Assert.Equal(HistoryTurn.MaxWaitingPerConnection + 2, turns.Count);
            Assert.InRange(turns.ToList().IndexOf("B"), 0, 2);
        }
        finally
        {
            HistoryRecorder.Current?.Dispose();
        }
    }

    [Fact]
    public async Task HandleAsync_WhenTooManyQuestionsOfAConnectionWait_RefusesTheNextAndAnswersTheRestInOrder()
    {
        using TempHistoryDirectory directory = StartHistory();
        try
        {
            using RuntimeObservation request = HistoryRequest(Series);
            IPacketContext<RuntimeObservation> context = CreateContext(request);
            ConcurrentQueue<string> turns = new();
            NoteTurns(context.Connection, turns);
            List<Task<ProtocolReason>> accepted = [];
            using (await TakeTurn())
            {
                for (int i = 0; i <= HistoryTurn.MaxWaitingPerConnection; i++)
                {
                    accepted.Add(Answer(context, i.ToString(CultureInfo.InvariantCulture)));
                }

                Task<ProtocolReason> refused = Answer(context, "refused");

                Assert.True(refused.IsCompleted, "the refusal was to be answered at once");
                Assert.Equal(ProtocolReason.RATE_LIMITED, await refused);
                Assert.All(accepted, answer => Assert.False(answer.IsCompleted));
            }

            Assert.All(await Task.WhenAll(accepted).WaitAsync(Patience), reason => Assert.Equal(ProtocolReason.NONE, reason));
            Assert.Equal(Enumerable.Range(0, accepted.Count).Select(i => i.ToString(CultureInfo.InvariantCulture)), turns);
        }
        finally
        {
            HistoryRecorder.Current?.Dispose();
        }
    }

    [Theory]
    [InlineData("cancelled")]
    [InlineData("failing")]
    [InlineData("closed")]
    public async Task HandleAsync_AfterQuestionsThatWereNotAnswered_HasTheWholeLineAgain(string how)
    {
        using TempHistoryDirectory directory = StartHistory();
        try
        {
            using CancellationTokenSource cancellation = new();
            using RuntimeObservation request = HistoryRequest(Series);
            IPacketContext<RuntimeObservation> context = CreateContext(request, cancellation.Token);
            IConnection connection = context.Connection;
            connection.IsDisposed.Returns(how == "closed");
            int line = HistoryTurn.MaxWaitingPerConnection + 1;

            // Fill the line, with waits that end without an answer.
            using (how == "failing" ? HoldDayFile(directory) : null)
            {
                Task<ProtocolReason>[] questions;
                using (await TakeTurn())
                {
                    questions = [.. Enumerable.Range(0, line).Select(_ => Answer(context))];
                    if (how == "cancelled")
                    {
                        await cancellation.CancelAsync();
                    }
                }

                Exception? thrown = await Record.ExceptionAsync(() => Task.WhenAll(questions).WaitAsync(Patience));
                Assert.Equal(how == "closed", thrown is null);
            }

            connection.IsDisposed.Returns(false);
            IPacketContext<RuntimeObservation> later = CreateContext(request);
            later.Connection.Returns(connection);
            Task<ProtocolReason>[] again;
            using (await TakeTurn())
            {
                again = [.. Enumerable.Range(0, line).Select(_ => Answer(later))];
            }

            Assert.All(await Task.WhenAll(again).WaitAsync(Patience), reason => Assert.Equal(ProtocolReason.NONE, reason));
        }
        finally
        {
            HistoryRecorder.Current?.Dispose();
        }
    }

    // Runs one question to its end; the reason of its answer, NONE also when there is no answer.
    private static async Task<ProtocolReason> Answer(IPacketContext<RuntimeObservation> context)
    {
        List<RuntimeObservation> chunks = await ObservationChunks.CollectAsync(RuntimeObservationHandlers.HandleAsync(context));
        ProtocolReason reason = chunks.Count == 0 ? ProtocolReason.NONE : chunks[0].Reason;
        ObservationChunks.DisposeAll(chunks);
        return reason;
    }

    // The question a flow of execution belongs to.
    private static readonly AsyncLocal<string> s_question = new();

    // The handler asks whether the connection is gone when a question has the turn: notes the order of those asks.
    private static void NoteTurns(IConnection connection, ConcurrentQueue<string> turns)
        => connection.IsDisposed.Returns(_ =>
        {
            turns.Enqueue(s_question.Value!);
            return false;
        });

    private static async Task<ProtocolReason> Answer(IPacketContext<RuntimeObservation> context, string question)
    {
        s_question.Value = question;
        return await Answer(context);
    }

    private static RuntimeObservation HistoryRequest(string json)
    {
        RuntimeObservation request = PacketBase<RuntimeObservation>.Create();
        request.Initialize(RuntimeObservationStage.HISTORY_REQUEST, RuntimeObservationTargets.NONE, observationData: System.Text.Encoding.UTF8.GetBytes(json));
        return request;
    }

    [Fact]
    public async Task HandleAsync_WhenConnectionIsObserver_ReadsObservation()
    {
        using RuntimeObservation request = PacketBase<RuntimeObservation>.Create();
        request.Initialize(RuntimeObservationStage.REQUEST, RuntimeObservationTargets.PROCESS);

        List<RuntimeObservation> chunks = await ObservationChunks.CollectAsync(
            RuntimeObservationHandlers.HandleAsync(CreateContext(request)));
        try
        {
            RuntimeObservation response = Assert.Single(chunks);
            Assert.Equal(ProtocolReason.NONE, response.Reason);
            Assert.False(response.ObservationData.IsEmpty);
        }
        finally
        {
            ObservationChunks.DisposeAll(chunks);
        }
    }

    [Fact]
    public async Task HandleAsync_WhenConsumerStopsAfterFirstChunk_DisposesRemainingUnconsumedChunkLeases()
    {
        int originalBudget = ObservabilityLimits.PayloadBudget;
        ReportRegistry.Instance.Register<IReportable>(CoreTelemetryTarget.ConcurrencyGate, new ArrayReportable(items: 40, itemChars: 100));
        ReportRegistry.Instance.Register<IReportable>(CoreTelemetryTarget.TokenBucketLimiter, new ArrayReportable(items: 40, itemChars: 100));

        TrackingBufferPoolManager tracker = new TrackingBufferPoolManager();
        System.Reflection.FieldInfo prevPoolField = typeof(Nalix.Environment.Memory.BufferLease.ByteArrayPool).GetField("s_rentFunc", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        System.Reflection.FieldInfo prevRetField = typeof(Nalix.Environment.Memory.BufferLease.ByteArrayPool).GetField("s_returnFunc", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        Func<int, byte[]> origRent = (Func<int, byte[]>) prevPoolField.GetValue(null)!;
        Action<byte[], bool> origReturn = (Action<byte[], bool>) prevRetField.GetValue(null)!;

        try
        {
            ObservabilityLimits.PayloadBudget = ObservabilityLimits.MinPayloadBytes;
            Nalix.Environment.Memory.BufferLease.ByteArrayPool.Configure(tracker);

            using RuntimeObservation request = PacketBase<RuntimeObservation>.Create();
            request.Initialize(RuntimeObservationStage.REQUEST, RuntimeObservationTargets.CONCURRENCY_GATE | RuntimeObservationTargets.TOKEN_BUCKET_LIMITER);

            await using IAsyncEnumerator<RuntimeObservation> enumerator =
                RuntimeObservationHandlers.HandleAsync(CreateContext(request)).GetAsyncEnumerator();

            Assert.True(await enumerator.MoveNextAsync());
            // The test is the only owner of the first chunk. ResetForPool releases its lease even while no pool
            // manager is configured, where Dispose does nothing; with one, Dispose returns the packet and must run once.
            RuntimeObservation first = enumerator.Current;
            first.ResetForPool();
            first.Dispose();

            // Cancel/abandon stream early; remaining un-yielded chunks must still be disposed.
            await enumerator.DisposeAsync();
            Assert.Equal(0, tracker.ActiveRentCount);
        }
        finally
        {
            prevPoolField.SetValue(null, origRent);
            prevRetField.SetValue(null, origReturn);
            ObservabilityLimits.PayloadBudget = originalBudget;
            _ = ReportRegistry.Instance.Unregister<IReportable>(CoreTelemetryTarget.ConcurrencyGate);
            _ = ReportRegistry.Instance.Unregister<IReportable>(CoreTelemetryTarget.TokenBucketLimiter);
        }
    }

    private sealed class TrackingBufferPoolManager : Nalix.Abstractions.IBufferPoolManager
    {
        private int _active;
        public int ActiveRentCount => Volatile.Read(ref _active);

        public byte[] Rent(int minimumLength)
        {
            _ = Interlocked.Increment(ref _active);
            return System.Buffers.ArrayPool<byte>.Shared.Rent(minimumLength);
        }

        public void Return(byte[]? buffer, bool clearArray = false)
        {
            if (buffer is not null)
            {
                _ = Interlocked.Decrement(ref _active);
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray);
            }
        }

        public string GenerateReport() => string.Empty;

        public void WriteReportData(Utf8JsonWriter writer)
        {
        }
    }

    private static IPacketContext<RuntimeObservation> CreateContext(RuntimeObservation packet, CancellationToken cancellationToken = default)
    {
        IConnection connection = Substitute.For<IConnection>();
        connection.Level.Returns(PermissionLevel.OBSERVER);

        IPacketContext<RuntimeObservation> context = Substitute.For<IPacketContext<RuntimeObservation>>();
        context.Packet.Returns(packet);
        context.Connection.Returns(connection);
        context.CancellationToken.Returns(cancellationToken);
        return context;
    }
}
