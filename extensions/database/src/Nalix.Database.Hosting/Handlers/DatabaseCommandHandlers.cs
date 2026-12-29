// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Security;
using Nalix.Codec.Pooling;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Contracts.Messages;
using Nalix.Database.Hosting.Execution;
using Nalix.Database.Hosting.Partitions;

namespace Nalix.Database.Hosting.Handlers;

/// <summary>
/// Handles <see cref="CommandBatch"/> requests by routing them to registered <c>[Command]</c> or <c>[Procedure]</c> handlers.
/// </summary>
[PacketHandler("Nalix.Database.Commands")]
public sealed class DatabaseCommandHandlers
{
    private readonly PartitionWorker _partition;
    private readonly CommandRegistry _registry;
    private readonly PermissionLevel _minimumPermissionLevel;
    private readonly bool _requireEncryption;

    internal DatabaseCommandHandlers(
        PartitionWorker partition,
        CommandRegistry registry,
        PermissionLevel minimumPermissionLevel = PermissionLevel.NONE,
        bool requireEncryption = false)
    {
        ArgumentNullException.ThrowIfNull(partition);
        ArgumentNullException.ThrowIfNull(registry);

        _partition = partition;
        _registry = registry;
        _minimumPermissionLevel = minimumPermissionLevel;
        _requireEncryption = requireEncryption;
    }

    /// <summary>
    /// Executes a named database command or procedure and returns a <see cref="CommandComplete"/> reply.
    /// </summary>
    /// <param name="context">The packet context.</param>
    /// <returns>The command completion reply packet.</returns>
    [PacketPermission(PermissionLevel.NONE)]
    [PacketEncryption(false)]
    [PacketOpcode(DatabaseOpCodes.CommandBatch)]
    public async ValueTask<CommandComplete> HandleAsync(IPacketContext<CommandBatch> context)
    {
        ArgumentNullException.ThrowIfNull(context);

        IConnection connection = context.Connection;
        CancellationToken cancellationToken = context.CancellationToken;
        string commandName = context.Packet.CommandName;
        ReadOnlyMemory<byte> argsPayload = context.Packet.ArgumentsPayload;

        if (_requireEncryption && !context.EncryptedOnWire)
        {
            return CREATE_FAILURE("Encrypted transport is required for database commands.");
        }

        if (connection.Level < _minimumPermissionLevel)
        {
            return CREATE_FAILURE("Insufficient connection permission level.");
        }

        try
        {
            if (_registry.TryGetCommand(commandName, out Func<DatabaseTransaction, ReadOnlyMemory<byte>, ReadOnlyMemory<byte>>? commandHandler) &&
                commandHandler is not null)
            {
                (LogSequenceNumber lsn, ReadOnlyMemory<byte> result) =
                    await _partition.ExecuteCommandAsync(commandHandler, argsPayload, cancellationToken).ConfigureAwait(false);
                return CREATE_SUCCESS(lsn, result);
            }

            if (_registry.TryGetProcedure(commandName, out Func<ProcedureContext, ReadOnlyMemory<byte>, ValueTask<ReadOnlyMemory<byte>>>? procHandler) &&
                procHandler is not null)
            {
                ProcedureContext procCtx = new(connection, _partition, cancellationToken);
                ReadOnlyMemory<byte> result = await procHandler(procCtx, argsPayload).ConfigureAwait(false);
                return CREATE_SUCCESS(LogSequenceNumber.Zero, result);
            }

            return CREATE_FAILURE($"Unknown database command or procedure '{commandName}'.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return CREATE_FAILURE(ex.Message);
        }
    }

    private static CommandComplete CREATE_SUCCESS(LogSequenceNumber lsn, ReadOnlyMemory<byte> payload)
    {
        CommandComplete reply = PacketFactory<CommandComplete>.Acquire().Value;
        reply.Succeeded = true;
        reply.CommittedLsn = lsn.Value;
        reply.ErrorMessage = string.Empty;
        reply.ResultPayload = payload;
        return reply;
    }

    private static CommandComplete CREATE_FAILURE(string errorMessage)
    {
        CommandComplete reply = PacketFactory<CommandComplete>.Acquire().Value;
        reply.Succeeded = false;
        reply.CommittedLsn = 0UL;
        reply.ErrorMessage = errorMessage;
        reply.ResultPayload = ReadOnlyMemory<byte>.Empty;
        return reply;
    }
}
