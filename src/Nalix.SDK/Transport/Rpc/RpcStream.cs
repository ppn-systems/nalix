// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Packets;
using Nalix.SDK.Options;
using Nalix.SDK.Transport.Extensions;

#pragma warning disable CA1711 // Conceptually an RPC stream, not an IO stream
#pragma warning disable NALIX076 // Acceptable in synchronous builder pattern before await

namespace Nalix.SDK.Transport.Rpc;

/// <summary>
/// Represents an awaitable RPC call that expects a stream of response packets.
/// </summary>
/// <remarks>
/// The stream is <c>StreamAsync</c>'s: a refusal by the server ends it with
/// <see cref="RequestRejectedException"/>, whatever <see cref="RequestOptions.FailOnDirective"/> says.
/// </remarks>
/// <typeparam name="TResponse">The expected response packet type.</typeparam>
public readonly struct RpcStream<TResponse> where TResponse : class, IPacket, IPacketStaticOpcode, IPacketStreamable
{
    private readonly ITransportSession _session;
    private readonly IPacket _request;
    private readonly RequestOptions? _options;
    private readonly Func<TResponse, bool>? _predicate;
    private readonly CancellationToken _ct;

#pragma warning disable RS0027 // Preserve the shipped 3-arg optional parameter while offering a 5-arg overload.
    /// <inheritdoc/>
    public RpcStream(ITransportSession session, IPacket request, RequestOptions? options = null)
        : this(session, request, options, predicate: null, ct: default)
    {
    }
#pragma warning restore RS0027

    /// <summary>
    /// Initializes a new instance of the <see cref="RpcStream{TResponse}"/> struct with a chunk predicate and cancellation token.
    /// </summary>
    public RpcStream(
        ITransportSession session,
        IPacket request,
        RequestOptions? options,
        Func<TResponse, bool>? predicate,
        CancellationToken ct)
    {
        _session = session;
        _request = request;
        _options = options;
        _predicate = predicate;
        _ct = ct;
    }

    /// <summary>
    /// Executes the RPC call and returns an asynchronous stream of responses.
    /// </summary>
    public IAsyncEnumerable<TResponse> GetStreamAsync()
        => this.GetStreamAsync(_ct);

    /// <summary>
    /// Executes the RPC call and returns an asynchronous stream of responses, observing <paramref name="ct"/>.
    /// </summary>
    public IAsyncEnumerable<TResponse> GetStreamAsync(CancellationToken ct)
    {
        CancellationToken effectiveCt = ct.CanBeCanceled ? ct : _ct;
        if (_predicate is null && (!(_ct.CanBeCanceled && ct.CanBeCanceled) || _ct == ct))
        {
            return _session.StreamAsync<TResponse>(_request, _options, effectiveCt);
        }

        return FilteredStreamAsync(_session, _request, _options, _predicate, _ct, ct);

        static async IAsyncEnumerable<TResponse> FilteredStreamAsync(
            ITransportSession session,
            IPacket request,
            RequestOptions? options,
            Func<TResponse, bool>? predicate,
            CancellationToken primary,
            [EnumeratorCancellation] CancellationToken secondary)
        {
            using CancellationTokenSource? linked = primary.CanBeCanceled && secondary.CanBeCanceled && primary != secondary
                ? CancellationTokenSource.CreateLinkedTokenSource(primary, secondary)
                : null;
            CancellationToken token = linked?.Token ?? (secondary.CanBeCanceled ? secondary : primary);

            await foreach (TResponse item in session.StreamAsync<TResponse>(request, options, token).ConfigureAwait(false))
            {
                bool keep;
                try
                {
                    keep = predicate is null || predicate(item);
                }
                catch
                {
                    // The chunk never reaches the caller, so nobody else can return it to the pool.
                    (item as IDisposable)?.Dispose();
                    throw;
                }

                if (keep)
                {
                    yield return item;
                }
                else
                {
                    // A rejected chunk is dropped here; release it instead of leaking the pooled packet.
                    (item as IDisposable)?.Dispose();
                }
            }
        }
    }

    /// <summary>
    /// Gets an enumerator used to iterate this RPC stream.
    /// </summary>
    public IAsyncEnumerator<TResponse> GetAsyncEnumerator() => this.GetStreamAsync().GetAsyncEnumerator();

    /// <summary>
    /// Gets an enumerator used to iterate this RPC stream, observing <paramref name="cancellationToken"/>.
    /// </summary>
    public IAsyncEnumerator<TResponse> GetAsyncEnumerator(CancellationToken cancellationToken)
        => this.GetStreamAsync(cancellationToken).GetAsyncEnumerator(cancellationToken);
}
