// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Security;
using Nalix.Codec.Serialization;
using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Contracts.Messages;
using Nalix.Database.Contracts.Replication;
using Nalix.Database.Hosting.Execution;
using Nalix.Database.Hosting.Handlers;
using Nalix.Database.Hosting.Partitions;
using Nalix.Database.Hosting.Replication;
using NSubstitute;

namespace Nalix.Database.Hosting.Tests.Replication;

[Table("e2e_wallets", IsPublic = true)]
public partial struct E2EWallet
{
    [Key]
    public ulong AccountId;
    public long Balance;
}

public sealed class EndToEndReplicationTests
{
    [Fact]
    public async Task ReplicationPipeline_SnapshotLiveDeltaAndCatchupResume_SynchronizesReplicaStore()
    {
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .RegisterTable<ulong, E2EWallet>()
            .Build();

        _ = db.ExecuteTransaction(tx =>
        {
            _ = tx.Table<ulong, E2EWallet>().Insert(new E2EWallet { AccountId = 1UL, Balance = 100L });
        });

        ReplicaStore replica = new ReplicaStore().RegisterTable<ulong, E2EWallet>();
        TaskCompletionSource liveReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource catchupReceived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool useCatchupSignal = false;

        await using PartitionWorker worker = new(db);
        WalCatchupBuffer catchup = new();
        using ReplicationSlotManager slotManager = new(
            db,
            catchup,
            (_, push, _) =>
            {
                byte[] copy = LiteSerializer.Serialize(push);
                ReplicationChangeSet? cloned = LiteSerializer.Deserialize<ReplicationChangeSet>(copy, out int _);
                if (cloned is not null)
                {
                    replica.ApplyChangeSet(cloned);
                    if (Volatile.Read(ref useCatchupSignal))
                    {
                        _ = catchupReceived.TrySetResult();
                    }
                    else
                    {
                        _ = liveReceived.TrySetResult();
                    }
                }

                return ValueTask.CompletedTask;
            });

        CommandRegistry registry = new();
        registry.RegisterCommand("Deposit", static (tx, args) =>
        {
            ulong accountId = BinaryPrimitives.ReadUInt64LittleEndian(args.Span[..8]);
            long delta = BinaryPrimitives.ReadInt64LittleEndian(args.Span.Slice(8, 8));
            TableSet<ulong, E2EWallet> wallets = tx.Table<ulong, E2EWallet>();
            _ = wallets.TryFindByKey(accountId, out E2EWallet wallet);
            wallet.Balance += delta;
            _ = wallets.Update(in wallet);
            return ReadOnlyMemory<byte>.Empty;
        });

        DatabaseCommandHandlers cmdHandler = new(worker, registry);
        DatabaseReplicationHandlers repHandler = new(slotManager);

        // Prepare mock client connection
        IConnection clientConn = Substitute.For<IConnection>();
        clientConn.ConnectionId.Returns(1001UL);
        clientConn.Level.Returns(PermissionLevel.USER);
        clientConn.IsClosing.Returns(false);

        // 1. Subscribe -> receive initial snapshot stream
        IPacketContext<ReplicationSubscribe> subCtx = Substitute.For<IPacketContext<ReplicationSubscribe>>();
        subCtx.Connection.Returns(clientConn);
        subCtx.CancellationToken.Returns(CancellationToken.None);
        subCtx.Packet.Returns(new ReplicationSubscribe
        {
            SubscriptionId = 1U,
            TableId = E2EWallet.Schema.Id.Value,
            ResumeFromLsn = 0UL
        });

        await foreach (ReplicationSnapshotChunk chunk in repHandler.SubscribeAsync(subCtx))
        {
            using (chunk)
            {
                replica.ApplySnapshotChunk(chunk);
            }
        }

        Assert.Equal(1UL, replica.AppliedLsn.Value);
        Assert.True(replica.Table<ulong, E2EWallet>().TryFindByKey(1UL, out E2EWallet initialWallet));
        Assert.Equal(100L, initialWallet.Balance);

        // 2. Invoke command -> live ReplicationChangeSet pushed to clientConn
        byte[] depositArgs = new byte[16];
        BinaryPrimitives.WriteUInt64LittleEndian(depositArgs.AsSpan(0, 8), 1UL);
        BinaryPrimitives.WriteInt64LittleEndian(depositArgs.AsSpan(8, 8), 250L);

        IPacketContext<CommandBatch> cmdCtx = Substitute.For<IPacketContext<CommandBatch>>();
        cmdCtx.Connection.Returns(clientConn);
        cmdCtx.CancellationToken.Returns(CancellationToken.None);
        cmdCtx.Packet.Returns(new CommandBatch
        {
            CommandName = "Deposit",
            ArgumentsPayload = depositArgs
        });

        using CommandComplete reply = await cmdHandler.HandleAsync(cmdCtx);
        Assert.True(reply.Succeeded);
        Assert.Equal(2UL, reply.CommittedLsn);

        await liveReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2UL, replica.AppliedLsn.Value);
        Assert.True(replica.Table<ulong, E2EWallet>().TryFindByKey(1UL, out E2EWallet liveWallet));
        Assert.Equal(350L, liveWallet.Balance);

        // 3. Disconnect & offline commit -> reconnect with ResumeFromLsn=2 catches up from WalCatchupBuffer
        IPacketContext<ReplicationUnsubscribe> unsubCtx = Substitute.For<IPacketContext<ReplicationUnsubscribe>>();
        unsubCtx.Connection.Returns(clientConn);
        unsubCtx.Packet.Returns(new ReplicationUnsubscribe { SubscriptionId = 1U });
        await repHandler.UnsubscribeAsync(unsubCtx);

        _ = await worker.ExecuteTransactionAsync(static tx =>
        {
            TableSet<ulong, E2EWallet> wallets = tx.Table<ulong, E2EWallet>();
            _ = wallets.TryFindByKey(1UL, out E2EWallet w);
            w.Balance += 50L;
            _ = wallets.Update(in w);
            return ReadOnlyMemory<byte>.Empty;
        });

        Volatile.Write(ref useCatchupSignal, true);

        IPacketContext<ReplicationSubscribe> resumeCtx = Substitute.For<IPacketContext<ReplicationSubscribe>>();
        resumeCtx.Connection.Returns(clientConn);
        resumeCtx.CancellationToken.Returns(CancellationToken.None);
        resumeCtx.Packet.Returns(new ReplicationSubscribe
        {
            SubscriptionId = 2U,
            TableId = E2EWallet.Schema.Id.Value,
            ResumeFromLsn = 2UL
        });

        await foreach (ReplicationSnapshotChunk chunk in repHandler.SubscribeAsync(resumeCtx))
        {
            using (chunk)
            {
                Assert.Equal(0U, chunk.RowCount);
                Assert.True(chunk.IsEndOfStream);
            }
        }

        await catchupReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(3UL, replica.AppliedLsn.Value);
        Assert.True(replica.Table<ulong, E2EWallet>().TryFindByKey(1UL, out E2EWallet resumedWallet));
        Assert.Equal(400L, resumedWallet.Balance);
    }

    [Fact]
    public async Task ConnectionClosed_WhenSubscriberDisconnects_StopsFurtherChangeSetPushes()
    {
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .RegisterTable<ulong, E2EWallet>()
            .Build();

        int pushedCount = 0;
        WalCatchupBuffer catchup = new();
        using ReplicationSlotManager slotManager = new(
            db,
            catchup,
            (_, _, _) =>
            {
                _ = Interlocked.Increment(ref pushedCount);
                return ValueTask.CompletedTask;
            });

        IConnection clientConn = Substitute.For<IConnection>();
        clientConn.ConnectionId.Returns(2002UL);
        clientConn.Level.Returns(PermissionLevel.USER);
        clientConn.IsClosing.Returns(false);

        IConnectionEventArgs closeArgs = Substitute.For<IConnectionEventArgs>();
        closeArgs.Connection.Returns(clientConn);

        await foreach (ReplicationSnapshotChunk chunk in slotManager.SubscribeAsync(
            clientConn,
            new SubscriptionId(1U),
            E2EWallet.Schema.Id,
            Nalix.Database.Abstractions.Primitives.LogSequenceNumber.Zero))
        {
            using (chunk)
            {
                Assert.True(chunk.IsEndOfStream);
            }
        }

        _ = db.ExecuteTransaction(tx =>
        {
            _ = tx.Table<ulong, E2EWallet>().Insert(new E2EWallet { AccountId = 10UL, Balance = 10L });
        });
        Assert.Equal(1, Volatile.Read(ref pushedCount));

        clientConn.ConnectionClosed += Raise.Event<EventHandler<IConnectionEventArgs>>(clientConn, closeArgs);

        _ = db.ExecuteTransaction(tx =>
        {
            _ = tx.Table<ulong, E2EWallet>().Insert(new E2EWallet { AccountId = 11UL, Balance = 20L });
        });
        Assert.Equal(1, Volatile.Read(ref pushedCount));
    }

    [Fact]
    public async Task HandleAsync_WithRegisteredProcedureAndAccessPolicy_EnforcesSecurityAndExecutesProcedure()
    {
        using DatabaseDataSource db = new DatabaseDataSourceBuilder()
            .RegisterTable<ulong, E2EWallet>()
            .Build();

        _ = db.ExecuteTransaction(tx =>
        {
            _ = tx.Table<ulong, E2EWallet>().Insert(new E2EWallet { AccountId = 7UL, Balance = 500L });
        });

        await using PartitionWorker worker = new(db);
        CommandRegistry registry = new();
        registry.RegisterProcedure("DoubleIfAbove", static async (ctx, args) =>
        {
            ulong accountId = BinaryPrimitives.ReadUInt64LittleEndian(args.Span[..8]);
            long current = ctx.Read(snap =>
            {
                _ = snap.TryFindByKey<ulong, E2EWallet>(accountId, out E2EWallet w);
                return w.Balance;
            });

            if (current > 100L)
            {
                _ = await ctx.ExecuteTransactionAsync(tx =>
                {
                    TableSet<ulong, E2EWallet> wallets = tx.Table<ulong, E2EWallet>();
                    _ = wallets.TryFindByKey(accountId, out E2EWallet w);
                    w.Balance *= 2L;
                    _ = wallets.Update(in w);
                    return ReadOnlyMemory<byte>.Empty;
                }).ConfigureAwait(false);
            }

            byte[] result = new byte[8];
            BinaryPrimitives.WriteInt64LittleEndian(result, current * 2L);
            return result;
        });

        DatabaseCommandHandlers handler = new(
            worker,
            registry,
            minimumPermissionLevel: PermissionLevel.USER,
            requireEncryption: true);

        byte[] args = new byte[8];
        BinaryPrimitives.WriteUInt64LittleEndian(args, 7UL);

        IConnection unencryptedConn = Substitute.For<IConnection>();
        unencryptedConn.Level.Returns(PermissionLevel.USER);

        IPacketContext<CommandBatch> deniedCtx = Substitute.For<IPacketContext<CommandBatch>>();
        deniedCtx.Connection.Returns(unencryptedConn);
        deniedCtx.EncryptedOnWire.Returns(false);
        deniedCtx.CancellationToken.Returns(CancellationToken.None);
        deniedCtx.Packet.Returns(new CommandBatch
        {
            CommandName = "DoubleIfAbove",
            ArgumentsPayload = args
        });

        using CommandComplete deniedReply = await handler.HandleAsync(deniedCtx);
        Assert.False(deniedReply.Succeeded);

        IPacketContext<CommandBatch> allowedCtx = Substitute.For<IPacketContext<CommandBatch>>();
        allowedCtx.Connection.Returns(unencryptedConn);
        allowedCtx.EncryptedOnWire.Returns(true);
        allowedCtx.CancellationToken.Returns(CancellationToken.None);
        allowedCtx.Packet.Returns(new CommandBatch
        {
            CommandName = "DoubleIfAbove",
            ArgumentsPayload = args
        });

        using CommandComplete allowedReply = await handler.HandleAsync(allowedCtx);
        Assert.True(allowedReply.Succeeded);
        Assert.Equal(1000L, BinaryPrimitives.ReadInt64LittleEndian(allowedReply.ResultPayload.Span));

        long updatedBalance = worker.Read(static snap =>
        {
            _ = snap.TryFindByKey<ulong, E2EWallet>(7UL, out E2EWallet w);
            return w.Balance;
        });
        Assert.Equal(1000L, updatedBalance);
    }
}
