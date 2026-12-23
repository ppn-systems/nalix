// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Codec.LZ4;
using Nalix.Codec.Options;
using Nalix.Codec.Transforms;
using Nalix.Environment.Configuration;
using Nalix.Environment.Memory;
using Nalix.Runtime.Dispatching;
using Nalix.Runtime.Internal.Pipelines;
using Nalix.Runtime.Options;

namespace Nalix.Runtime.Extensions;

/// <summary>
/// Provides extension methods for <see cref="IConnectionHub"/> to support packet-based broadcast and multicast.
/// </summary>
public static partial class ConnectionExtensions
{
    /// <summary>
    /// Broadcasts a packet to all active connections.
    /// The packet is serialized once, and the compression/encryption pipeline is applied per-connection.
    /// </summary>
    /// <param name="hub">The connection hub.</param>
    /// <param name="packet">The packet to broadcast.</param>
    /// <param name="enableEncrypt">Whether to encrypt the packet (defaults to true).</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task representing the asynchronous broadcast operation.</returns>
    /// <remarks>
    /// The task completes when the packet was queued for every receiver, which does not mean that it was written to
    /// the network or received. Packets keep their order per connection. A connection that does not read fast enough to
    /// keep its queue below <see cref="BroadcastOptions.MaxPendingPackets"/> is disconnected after
    /// <see cref="BroadcastOptions.SlowConsumerGraceMs"/>, so that it cannot hold up the others.
    /// </remarks>
    public static async Task BroadcastAsync(
        this IConnectionBroadcaster hub, IPacket packet,
        bool enableEncrypt = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hub);
        ArgumentNullException.ThrowIfNull(packet);

        // [SECURITY] An encrypted broadcast serializes plaintext: scrub it when the lease is released.
        BufferLease rawLease = PacketPipeline.Serialize(packet, zeroOnDispose: enableEncrypt);
        try
        {
            bool enableCompress = s_options.Enabled;
            int minSizeToCompress = s_options.MinSizeToCompress;

            // PRE-COMPRESSION (O(1) C)
            int payloadSize = rawLease.Length - PacketConstants.HeaderSize;
            // A receiver refuses a compressed frame that inflates past MaxDecompressedSize (or LZ4's MaxBlockSize), so
            // larger payloads are sent uncompressed, as FramePipeline.ProcessOutbound does for a unicast send.
            if (enableCompress && payloadSize >= minSizeToCompress && payloadSize <= MaxPreCompressPayloadSize)
            {
                PreCompress(ref rawLease, payloadSize, enableEncrypt);
                enableCompress = false;
            }

            BroadcastState state = new(
                rawLease,
                enableEncrypt,
                enableCompress,
                minSizeToCompress);

            PacketSenderAction sender = new();

            await hub.BroadcastAsync(state, sender, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            rawLease.Dispose();
        }
    }

    /// <summary>
    /// Multicasts a packet to a specific connection group.
    /// The packet is serialized once, and the compression/encryption pipeline is applied per-connection.
    /// </summary>
    /// <param name="hub">The connection hub.</param>
    /// <param name="groupProvider">The connection group provider to use for resolving group members.</param>
    /// <param name="groupName">The name of the group to receive the message.</param>
    /// <param name="packet">The packet to multicast.</param>
    /// <param name="enableEncrypt">Whether to encrypt the packet (defaults to true).</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task representing the asynchronous multicast operation.</returns>
    /// <remarks>
    /// The task completes when the packet was queued for every receiver, which does not mean that it was written to
    /// the network or received. Packets keep their order per connection. A connection that does not read fast enough to
    /// keep its queue below <see cref="BroadcastOptions.MaxPendingPackets"/> is disconnected after
    /// <see cref="BroadcastOptions.SlowConsumerGraceMs"/>, so that it cannot hold up the others.
    /// </remarks>
    public static async Task MulticastAsync(
        this IConnectionBroadcaster hub,
        IConnectionGroupRegistry groupProvider,
        string groupName,
        IPacket packet,
        bool enableEncrypt = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hub);
        ArgumentNullException.ThrowIfNull(groupProvider);
        ArgumentException.ThrowIfNullOrEmpty(groupName);
        ArgumentNullException.ThrowIfNull(packet);

        // [SECURITY] An encrypted broadcast serializes plaintext: scrub it when the lease is released.
        BufferLease rawLease = PacketPipeline.Serialize(packet, zeroOnDispose: enableEncrypt);
        try
        {
            bool enableCompress = s_options.Enabled;
            int minSizeToCompress = s_options.MinSizeToCompress;

            // PRE-COMPRESSION (O(1) C)
            int payloadSize = rawLease.Length - PacketConstants.HeaderSize;
            // A receiver refuses a compressed frame that inflates past MaxDecompressedSize (or LZ4's MaxBlockSize), so
            // larger payloads are sent uncompressed, as FramePipeline.ProcessOutbound does for a unicast send.
            if (enableCompress && payloadSize >= minSizeToCompress && payloadSize <= MaxPreCompressPayloadSize)
            {
                PreCompress(ref rawLease, payloadSize, enableEncrypt);
                enableCompress = false;
            }

            BroadcastState state = new(
                rawLease,
                enableEncrypt,
                enableCompress,
                minSizeToCompress);

            PacketSenderAction sender = new();

            await hub.MulticastAsync(groupProvider, groupName, state, sender, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            rawLease.Dispose();
        }
    }

    /// <summary>
    /// Multicasts a packet to a specific connection group, excluding a specific connection.
    /// The packet payload is automatically compressed (if enabled and large enough) and encrypted per connection.
    /// </summary>
    /// <param name="hub">The connection broadcaster.</param>
    /// <param name="groupProvider">The connection group provider to use for resolving group members.</param>
    /// <param name="groupName">The name of the group to receive the message.</param>
    /// <param name="excludedConnection">The connection to exclude from the broadcast.</param>
    /// <param name="packet">The packet to multicast.</param>
    /// <param name="enableEncrypt">Whether to encrypt the packet (defaults to true).</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task representing the asynchronous multicast operation.</returns>
    /// <remarks>
    /// The task completes when the packet was queued for every receiver, which does not mean that it was written to
    /// the network or received. Packets keep their order per connection. A connection that does not read fast enough to
    /// keep its queue below <see cref="BroadcastOptions.MaxPendingPackets"/> is disconnected after
    /// <see cref="BroadcastOptions.SlowConsumerGraceMs"/>, so that it cannot hold up the others.
    /// </remarks>
    public static async Task MulticastExceptAsync(
        this IConnectionBroadcaster hub,
        IConnectionGroupRegistry groupProvider,
        string groupName,
        IConnection excludedConnection,
        IPacket packet,
        bool enableEncrypt = true, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hub);
        ArgumentNullException.ThrowIfNull(groupProvider);
        ArgumentException.ThrowIfNullOrEmpty(groupName);
        ArgumentNullException.ThrowIfNull(excludedConnection);
        ArgumentNullException.ThrowIfNull(packet);

        // [SECURITY] An encrypted broadcast serializes plaintext: scrub it when the lease is released.
        BufferLease rawLease = PacketPipeline.Serialize(packet, zeroOnDispose: enableEncrypt);
        try
        {
            bool enableCompress = s_options.Enabled;
            int minSizeToCompress = s_options.MinSizeToCompress;

            // PRE-COMPRESSION (O(1) C)
            int payloadSize = rawLease.Length - PacketConstants.HeaderSize;
            // A receiver refuses a compressed frame that inflates past MaxDecompressedSize (or LZ4's MaxBlockSize), so
            // larger payloads are sent uncompressed, as FramePipeline.ProcessOutbound does for a unicast send.
            if (enableCompress && payloadSize >= minSizeToCompress && payloadSize <= MaxPreCompressPayloadSize)
            {
                PreCompress(ref rawLease, payloadSize, enableEncrypt);
                enableCompress = false;
            }

            BroadcastState state = new(
                rawLease,
                enableEncrypt,
                enableCompress,
                minSizeToCompress);

            PacketSenderAction sender = new();

            await hub.MulticastExceptAsync(groupProvider, groupName, excludedConnection, state, sender, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            rawLease.Dispose();
        }
    }

    /// <summary>
    /// Compresses the broadcast frame once for every receiver, keeping the raw frame when LZ4 does not save
    /// at least 1/8 of the payload, the same rule <c>FramePipeline.ProcessOutbound</c> applies to a unicast send.
    /// Either way the per-connection pipeline does not try again: the result would be the same for every connection.
    /// </summary>
    private static void PreCompress(ref BufferLease rawLease, int payloadSize, bool enableEncrypt)
    {
        IBufferLease compressed = FrameCompression.CompressFrame(rawLease.AsRef());
        int compressedPayloadSize = compressed.Length - PacketConstants.HeaderSize;
        if (compressedPayloadSize > payloadSize - (payloadSize >> MinGainShift))
        {
            // Incompressible payload: send it raw. The receiver skips decompression too.
            // [SECURITY] The discarded frame still holds the (mostly literal) plaintext: scrub it like the frame it replaces.
            if (compressed is BufferLease discarded)
            {
                discarded.ZeroOnDispose = enableEncrypt;
            }

            compressed.Dispose();
            return;
        }

        rawLease.Dispose();
        rawLease = (BufferLease)compressed;
        rawLease.ZeroOnDispose = enableEncrypt; // [SECURITY] compressed plaintext
    }

    #region Options

    private static readonly CompressionOptions s_options = ConfigurationManager.Instance.Get<CompressionOptions>();

    /// <summary>A compressed broadcast must be at least 1/2^3 (12.5 %) smaller than the raw payload, as for a unicast send.</summary>
    private const int MinGainShift = 3;

    /// <summary>
    /// Gets the largest payload a broadcast may pre-compress: the largest one a receiver with the same options will
    /// decompress, i.e. <see cref="CompressionOptions.MaxDecompressedSize"/> capped by the LZ4 block limit.
    /// </summary>
    private static int MaxPreCompressPayloadSize => Math.Min(s_options.MaxDecompressedSize, LZ4CompressionConstants.MaxBlockSize);

    #endregion Options

    #region Nested Types

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1815:Override equals and operator equals on value types")]
    private readonly struct BroadcastState
    {
        public readonly IBufferLease RawLease;
        public readonly bool EnableEncrypt;
        public readonly bool EnableCompress;
        public readonly int MinSizeToCompress;

        public BroadcastState(
            IBufferLease rawLease,
            bool enableEncrypt,
            bool enableCompress,
            int minSizeToCompress)
        {
            RawLease = rawLease;
            EnableEncrypt = enableEncrypt;
            EnableCompress = enableCompress;
            MinSizeToCompress = minSizeToCompress;
        }
    }

    private readonly struct PacketSenderAction : IConnectionSender<BroadcastState>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ValueTask SendAsync(IConnection connection, ref BroadcastState state, CancellationToken ct)
        {
            bool needEncrypt = PacketSender.NeedsEncryption(connection, state.EnableEncrypt);

            // [SECURITY] The hub also holds connections that have not finished the handshake: they have no session
            // key yet, so an encrypted broadcast skips them instead of sending them a frame they cannot decrypt.
            if (needEncrypt && connection.Secret.IsZero)
            {
                return default;
            }

            if (connection.IsDatagramSession())
            {
                // A datagram send only hands the message to the engine, which has its own bounded queue: it never waits.
                return PacketPipeline.ProcessAndSendAsync(
                    connection,
                    connection.Transport,
                    state.RawLease,
                    needEncrypt,
                    state.EnableCompress,
                    state.MinSizeToCompress,
                    ct);
            }

            return BroadcastOutbox.For(connection).EnqueueAsync(
                state.RawLease,
                needEncrypt,
                state.EnableCompress,
                state.MinSizeToCompress,
                ct);
        }
    }

    #endregion Nested Types
}
