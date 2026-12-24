// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.Abstractions.Security;
using Nalix.Codec.Pooling;
using Nalix.Environment.Memory;
using Nalix.Observability.Contracts;
using Nalix.Observability.Internal;
using Nalix.Observability.Internal.History;

namespace Nalix.Observability;

/// <summary>
/// Serves runtime observation snapshots (every requested subsystem sampled into one JSON payload) and
/// recorded-history queries.
/// </summary>
[PacketHandler("Nalix.RuntimeObservation")]
public sealed class RuntimeObservationHandlers
{
    /// <summary>
    /// Samples the requested subsystems and streams them back in chunks that each fit the payload budget.
    /// </summary>
    /// <remarks>
    /// Every chunk carries the request's sequence id and the sections it holds in
    /// <see cref="RuntimeObservation.Targets"/>; the runtime flags the last one with
    /// <see cref="RuntimeObservation.IsEndOfStream"/>. A snapshot that fits the budget is a single chunk, and history
    /// queries are always one chunk, so <c>RequestAsync</c> callers keep working.
    /// </remarks>
    /// <param name="context">The packet context.</param>
    /// <returns>The response chunks.</returns>
    [PacketEncryption(true)]
    [ReservedOpcodePermitted]
    [PacketOpcode(ProtocolOpCode.RUNTIME_OBSERVATION)]
    [PacketPermission(PermissionLevel.OBSERVER, PermissionEvaluation.StrictMatch)]
    public static async IAsyncEnumerable<RuntimeObservation> HandleAsync(IPacketContext<RuntimeObservation> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // Read the request before the first yield: the iterator body runs lazily.
        RuntimeObservation request = context.Packet;
        ushort sequenceId = request.SequenceId;
        RuntimeObservationStage stage = request.Stage;
        RuntimeObservationTargets targets = request.Targets;
        bool valid = request.Validate(out _);

        if (stage == RuntimeObservationStage.HISTORY_REQUEST)
        {
            HistoryRecorder? recorder = HistoryRecorder.Current;
            if (recorder is null)
            {
                yield return STAMP(HISTORY_REPLY(ProtocolReason.OPERATION_UNSUPPORTED), sequenceId);
                yield break;
            }

            if (!valid ||
                !HistoryQuery.TryParse(request.ObservationData.Span, out long from, out long to, out int points, out List<string> metrics))
            {
                yield return STAMP(HISTORY_REPLY(ProtocolReason.MALFORMED_PACKET), sequenceId);
                yield break;
            }

            // In line before leaving the dispatch worker, so that the questions of a connection keep their order.
            CancellationToken cancellationToken = context.CancellationToken;
            Task<HistoryTurn.Holder>? turn = HistoryTurn.TryTake(context.Connection, cancellationToken);
            if (turn is null)
            {
                yield return STAMP(HISTORY_REPLY(ProtocolReason.RATE_LIMITED), sequenceId);
                yield break;
            }

            // Reading files takes long: leave the dispatch worker, also when the turn is free.
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

            RuntimeObservation answer;
            using (await turn.ConfigureAwait(false))
            {
                // Nobody is left to read the answer.
                if (context.Connection.IsDisposed)
                {
                    yield break;
                }

                answer = ANSWER(recorder, from, to, points, metrics, cancellationToken);
            }

            yield return STAMP(answer, sequenceId);
            yield break;
        }

        if (stage != RuntimeObservationStage.REQUEST || !valid)
        {
            RuntimeObservation rejected = PacketFactory<RuntimeObservation>.Acquire().Value;
            rejected.Initialize(RuntimeObservationStage.RESPONSE, targets, ProtocolReason.MALFORMED_PACKET);
            yield return STAMP(rejected, sequenceId);
            yield break;
        }

        long sampledAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        List<(BufferLease Payload, RuntimeObservationTargets Written)> chunks = ObservationWriter.WriteChunks(targets, ObservabilityLimits.PayloadBudget);

        int consumedCount = 0;
        try
        {
            for (int i = 0; i < chunks.Count; i++)
            {
                (BufferLease payload, RuntimeObservationTargets written) = chunks[i];
                RuntimeObservation response = PacketFactory<RuntimeObservation>.Acquire().Value;
                if (written == RuntimeObservationTargets.NONE)
                {
                    payload.Dispose();
                    response.Initialize(RuntimeObservationStage.RESPONSE, targets, ProtocolReason.NOT_FOUND, sampledAt);
                }
                else
                {
                    response.Initialize(RuntimeObservationStage.RESPONSE, written, ProtocolReason.NONE, sampledAt);
                    response.AssociateLease(payload);
                }

                consumedCount = i + 1;
                yield return STAMP(response, sequenceId);
            }
        }
        finally
        {
            for (int j = consumedCount; j < chunks.Count; j++)
            {
                chunks[j].Payload.Dispose();
            }
        }

        await Task.CompletedTask.ConfigureAwait(false);
    }

    private static RuntimeObservation STAMP(RuntimeObservation response, ushort sequenceId)
    {
        response.SequenceId = sequenceId;
        return response;
    }

    // A history response without data.
    private static RuntimeObservation HISTORY_REPLY(ProtocolReason reason)
    {
        RuntimeObservation response = PacketFactory<RuntimeObservation>.Acquire().Value;
        response.Initialize(
            RuntimeObservationStage.HISTORY_RESPONSE, RuntimeObservationTargets.NONE, reason, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        return response;
    }

    // Recorded history: an empty metric list returns the catalog, otherwise the bucketed series.
    private static RuntimeObservation ANSWER(
        HistoryRecorder recorder, long from, long to, int points, List<string> metrics, CancellationToken cancellationToken)
    {
        BufferLease payload = metrics.Count == 0
            ? HistoryQuery.Catalog(recorder, from, to, ObservabilityLimits.PayloadBudget, cancellationToken)
            : HistoryQuery.Series(
                recorder, from, to, HistoryQuery.FitPoints(points, metrics, ObservabilityLimits.PayloadBudget), metrics, cancellationToken);

        RuntimeObservation response = HISTORY_REPLY(ProtocolReason.NONE);
        response.AssociateLease(payload);
        return response;
    }
}
