// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Networking.Packets;
using Nalix.SDK.Options;
using Nalix.SDK.Transport.Extensions;

#pragma warning disable CA2012 // ValueTask is properly awaited by the caller
#pragma warning disable NALIX076 // Acceptable in synchronous builder pattern before await

namespace Nalix.SDK.Transport.Rpc;

/// <summary>
/// Represents an awaitable RPC call that expects a single response packet.
/// </summary>
/// <typeparam name="TResponse">The expected response packet type.</typeparam>
public readonly struct RpcCall<TResponse> where TResponse : class, IPacket, IPacketStaticOpcode
{
    private readonly ITransportSession _session;
    private readonly IPacket _request;
    private readonly RequestOptions? _options;
    private readonly Func<TResponse, bool>? _predicate;
    private readonly CancellationToken _ct;

#pragma warning disable RS0027 // Preserve the shipped 3-arg optional parameter while offering a 5-arg overload.
    /// <inheritdoc/>
    public RpcCall(ITransportSession session, IPacket request, RequestOptions? options = null)
        : this(session, request, options, predicate: null, ct: default)
    {
    }
#pragma warning restore RS0027

    /// <summary>
    /// Initializes a new instance of the <see cref="RpcCall{TResponse}"/> struct with a response predicate and cancellation token.
    /// </summary>
    public RpcCall(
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
    /// Executes the RPC call and returns the response.
    /// </summary>
    public ValueTask<TResponse> GetResponseAsync()
        => _session.RequestAsync<TResponse>(_request, _options, _predicate, _ct);

    /// <summary>
    /// Executes the RPC call and returns the response, observing <paramref name="ct"/>.
    /// </summary>
    public ValueTask<TResponse> GetResponseAsync(CancellationToken ct)
    {
        if (!ct.CanBeCanceled)
        {
            return this.GetResponseAsync();
        }

        if (!_ct.CanBeCanceled)
        {
            return _session.RequestAsync<TResponse>(_request, _options, _predicate, ct);
        }

        return AwaitWithLinkedTokenAsync(_session, _request, _options, _predicate, _ct, ct);

        static async ValueTask<TResponse> AwaitWithLinkedTokenAsync(
            ITransportSession session,
            IPacket request,
            RequestOptions? options,
            Func<TResponse, bool>? predicate,
            CancellationToken primary,
            CancellationToken secondary)
        {
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(primary, secondary);
            return await session.RequestAsync<TResponse>(request, options, predicate, linked.Token).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Gets an awaiter used to await this RPC call.
    /// </summary>
    public ValueTaskAwaiter<TResponse> GetAwaiter() => this.GetResponseAsync().GetAwaiter();
}
