// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Security;
using Nalix.Codec.Pooling;
using Nalix.Environment.Memory;
using Nalix.Harness.Contracts.Streaming;
using Nalix.Harness.Contracts.Wire;

namespace Nalix.Harness.Host.Handlers;

/// <summary>
/// Handles plaintext and AEAD-encrypted server-to-client burst streaming workloads.
/// </summary>
[PacketHandler("Harness.Burst")]
internal sealed class BurstHandlers
{
    [PacketOpcode(HarnessOpCodes.BurstStreamRequest)]
    [PacketPermission(PermissionLevel.NONE)]
    [PacketEncryption(false)]
    [PacketTimeout(60_000)]
    public static ValueTask HandleBurstPlainAsync(IPacketContext<BurstStreamRequest> context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return SendBurstAsync(context.Sender, context.Packet.FrameCount, context.Packet.PayloadSize, context.CancellationToken);
    }

    [PacketOpcode(HarnessOpCodes.BurstStreamEncryptedRequest)]
    [PacketPermission(PermissionLevel.ESTABLISHED)]
    [PacketEncryption(true)]
    [PacketTimeout(60_000)]
    public static ValueTask HandleBurstEncryptedAsync(IPacketContext<BurstStreamEncryptedRequest> context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return SendBurstAsync(context.Sender, context.Packet.FrameCount, context.Packet.PayloadSize, context.CancellationToken);
    }

    private static async ValueTask SendBurstAsync(
        IPacketSender sender,
        int frameCount,
        int payloadSize,
        CancellationToken ct)
    {
        if (frameCount <= 0)
        {
            using PacketScope<BurstStreamFrame> terminator = PacketFactory<BurstStreamFrame>.Acquire();
            terminator.Value.Index = 0;
            terminator.Value.IsEndOfStream = true;
            terminator.Value.IsTerminatorFlag = true;
            await sender.ReplyAsync(terminator.Value, ct).ConfigureAwait(false);
            return;
        }

        byte[] template = payloadSize > 0 ? CreateTemplate(payloadSize) : [];
        for (int i = 0; i < frameCount; i++)
        {
            ct.ThrowIfCancellationRequested();

            using PacketScope<BurstStreamFrame> lease = PacketFactory<BurstStreamFrame>.Acquire();
            BurstStreamFrame frame = lease.Value;
            frame.Index = i;
            frame.IsEndOfStream = i == frameCount - 1;
            frame.IsTerminatorFlag = false;
            frame.Data = payloadSize > 0 ? BufferLease.CopyFrom(template) : null;

            await sender.ReplyAsync(frame, ct).ConfigureAwait(false);
        }
    }

    private static byte[] CreateTemplate(int payloadSize)
    {
        byte[] buffer = new byte[payloadSize];
        for (int i = 0; i < buffer.Length; i++)
        {
            buffer[i] = (byte)(i & 0xFF);
        }

        return buffer;
    }
}
