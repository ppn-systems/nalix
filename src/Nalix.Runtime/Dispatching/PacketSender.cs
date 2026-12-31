// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking;
using Nalix.Abstractions.Networking.Datagrams;
using Nalix.Abstractions.Networking.Packets;
using Nalix.Abstractions.Primitives;
using Nalix.Codec.Options;
using Nalix.Environment.Configuration;
using Nalix.Environment.Memory;
using Nalix.Runtime.Extensions;
using Nalix.Runtime.Internal.Pipelines;

#if DEBUG
using Nalix.Abstractions.Diagnostics;
#endif

namespace Nalix.Runtime.Dispatching;

/// <summary>
/// Default packet sender that serializes a packet, optionally compresses it,
/// optionally encrypts it, and then forwards the final buffer to the connection.
/// </summary>
public sealed class PacketSender : IPacketSender
{
    #region Fields

    private CancellationToken _token;
    private IConnection? _connection;
    private PacketMetadata _attributes;
    private ushort _requestSequenceId;

    private static readonly CompressionOptions s_options = ConfigurationManager.Instance.Get<CompressionOptions>();

    #endregion Fields

    #region Properties

    /// <summary>Gets whether a packet with the sequence id of the request was handed to the transport.</summary>
    internal bool HasAnswered { get; private set; }

    #endregion Properties

    #region Constructor

    /// <summary>
    /// Initializes a new instance of the <see cref="PacketSender"/> class.
    /// </summary>
    internal PacketSender()
    {
    }

    #endregion Constructor

    #region APIs

    /// <inheritdoc/>
    public void Initialize<TPacket>(IPacketContext<TPacket> context) where TPacket : IPacket
    {
        ArgumentNullException.ThrowIfNull(context);
        _connection = context.Connection;
        _attributes = context.Attributes;
        _token = context.CancellationToken;
        _requestSequenceId = context.Packet.Header.SequenceId;
        this.HasAnswered = false;
    }

    /// <inheritdoc/>
    public void ResetForPool()
    {
        _token = default;
        _connection = null;
        _attributes = default;
        _requestSequenceId = 0;
        this.HasAnswered = false;
    }

    /// <inheritdoc/>
    public ValueTask SendAsync(IPacket packet, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(packet);

        IConnection connection = this.GET_CONNECTION_OR_THROW();
        IConnection.ITransport transport = GetTransport(connection, _attributes);

        bool needEncrypt = NeedsEncryption(connection, _attributes.Encryption?.IsEncrypted ?? false);
        CancellationToken safeToken = ct == default ? _token : ct;

        return this.SEND_AND_NOTE_ASYNC(connection, transport, packet, needEncrypt, safeToken);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// On a datagram session the frame is never encrypted again: the session already protects every datagram with its
    /// own AEAD, as for the other send paths.
    /// </remarks>
    public ValueTask SendAsync(IPacket packet, bool forceEncrypt, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(packet);

        IConnection connection = this.GET_CONNECTION_OR_THROW();
        IConnection.ITransport transport = GetTransport(connection, _attributes);

        CancellationToken safeToken = ct == default ? _token : ct;

        return this.SEND_AND_NOTE_ASYNC(connection, transport, packet, NeedsEncryption(connection, forceEncrypt), safeToken);
    }

    /// <inheritdoc/>
    public ValueTask ReplyAsync(IPacket response, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(response);

        PacketHeader header = response.Header;
        header.SequenceId = _requestSequenceId;
        response.Header = header;

        return this.SendAsync(response, ct);
    }

    /// <inheritdoc/>
    public ValueTask SendAsync<TPacket>(ReadOnlySpan<TPacket> packets, CancellationToken ct = default) where TPacket : IPacket
    {
        IConnection connection = this.GET_CONNECTION_OR_THROW();
        IConnection.ITransport transport = GetTransport(connection, _attributes);

        bool needEncrypt = NeedsEncryption(connection, _attributes.Encryption?.IsEncrypted ?? false);
        CancellationToken safeToken = ct == default ? _token : ct;

        bool answers = false;
        foreach (TPacket packet in packets)
        {
            answers |= packet is not null && packet.Header.SequenceId == _requestSequenceId;
        }

        ValueTask sending = SEND_BATCH_CORE_ASYNC(connection, transport, packets, needEncrypt, safeToken);
        this.HasAnswered |= answers;
        return sending;
    }

    /// <inheritdoc/>
    public ValueTask ReplyAsync<TPacket>(ReadOnlySpan<TPacket> responses, CancellationToken ct = default) where TPacket : IPacket
    {
        for (int i = 0; i < responses.Length; i++)
        {
            TPacket response = responses[i];
            ArgumentNullException.ThrowIfNull(response);

            PacketHeader header = response.Header;
            header.SequenceId = _requestSequenceId;
            response.Header = header;
        }

        return this.SendAsync(responses, ct);
    }

    #endregion APIs

    #region Private Methods

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ValueTask SEND_AND_NOTE_ASYNC(IConnection connection, IConnection.ITransport transport, IPacket packet, bool needEncrypt, CancellationToken ct)
    {
        bool answers = packet.Header.SequenceId == _requestSequenceId;
        ValueTask sending = SEND_CORE_ASYNC(connection, transport, packet, needEncrypt, ct);

        // Not when the call above throws: then nothing was handed to the transport.
        this.HasAnswered |= answers;
        return sending;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ValueTask SEND_CORE_ASYNC(IConnection connection, IConnection.ITransport transport, IPacket packet, bool needEncrypt, CancellationToken ct)
    {
#if DEBUG
        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Debug))
        {
            DiagnosticsEvents.Write(
                DiagnosticsEvents.Internal.Debug,
                new DiagnosticLog(
                    "RT.PacketSender:SendCoreAsync",
                    $"send-core-async packet={packet.GetType().Name} length={packet.Length} encrypt={needEncrypt}"));
        }
#endif

        // Serialize into a pooled buffer first so the subsequent compression/encryption
        // branches can reuse the same payload without reserializing the packet.
        BufferLease rawLease = PacketPipeline.Serialize(packet, zeroOnDispose: needEncrypt);

        ValueTask sendVt;
        try
        {
            sendVt = PacketPipeline.ProcessAndSendAsync(
                connection,
                transport,
                rawLease,
                needEncrypt,
                s_options.Enabled,
                s_options.MinSizeToCompress,
                ct,
                cloneLease: false);
        }
        catch
        {
            rawLease.Dispose();
            throw;
        }

        if (sendVt.IsCompletedSuccessfully)
        {
            rawLease.Dispose();
            return default;
        }

        return AWAIT_SEND_CORE_ASYNC(sendVt, rawLease);

        static async ValueTask AWAIT_SEND_CORE_ASYNC(ValueTask vt, BufferLease lease)
        {
            try
            {
                await vt.ConfigureAwait(false);
            }
            finally
            {
                lease.Dispose();
            }
        }
    }

    private static ValueTask SEND_BATCH_CORE_ASYNC<TPacket>(
        IConnection connection, IConnection.ITransport transport, ReadOnlySpan<TPacket> packets, bool needEncrypt, CancellationToken ct)
        where TPacket : IPacket
    {
        if (packets.IsEmpty)
        {
            return default;
        }

        if (packets.Length == 1)
        {
            ArgumentNullException.ThrowIfNull(packets[0]);
            return SEND_CORE_ASYNC(connection, transport, packets[0], needEncrypt, ct);
        }

        // Serialize every packet before the first await: the span cannot outlive this call.
        IBufferLease[] frames = ArrayPool<IBufferLease>.Shared.Rent(packets.Length);
        int serialized = 0;
        try
        {
            for (; serialized < packets.Length; serialized++)
            {
                TPacket packet = packets[serialized];
                ArgumentNullException.ThrowIfNull(packet);
                frames[serialized] = PacketPipeline.Serialize(packet, zeroOnDispose: needEncrypt);
            }
        }
        catch
        {
            for (int i = 0; i < serialized; i++)
            {
                frames[i].Dispose();
            }

            ArrayPool<IBufferLease>.Shared.Return(frames, clearArray: true);
            throw;
        }

        return PacketPipeline.ProcessAndSendBatchAsync(
            connection, transport, frames, packets.Length, needEncrypt, s_options.Enabled, s_options.MinSizeToCompress, ct);
    }

    /// <summary>
    /// A datagram session protects every datagram with its own AEAD, so frames sent on it are not encrypted again.
    /// </summary>
    internal static bool NeedsEncryption(IConnection connection, bool requested)
        => requested && !connection.IsDatagramSession();

    private static IConnection.ITransport GetTransport(IConnection connection, PacketMetadata attributes)
    {
        // A datagram session sends with the handler's delivery method and channel.
        if (connection.Transport is IDatagramTransport datagram)
        {
            return attributes.GetCustomAttribute<PacketDeliveryAttribute>() is { } delivery
                ? datagram.WithDelivery(delivery.Method, delivery.Channel)
                : datagram;
        }

        return connection.Transport;
    }

    private IConnection GET_CONNECTION_OR_THROW()
        => _connection ?? throw new InternalErrorException($"{nameof(PacketSender)} must be initialized before sending.");

    #endregion Private Methods
}
