// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking;

namespace Nalix.Tunneling;

/// <summary>
/// Manages the lifecycle of a tunneled connection, handling transition from Nalix to raw socket piping.
/// </summary>
public sealed class TunnelSession : IAsyncDisposable
{
    private readonly ILogger? _logger;
    private readonly ulong _connectionId;
    private readonly TunnelOptions _options;
    private readonly CancellationTokenSource _cts;

    // Read once here: a DisposeAsync that runs while StartTunnel is unwrapping disposes _cts, and reading its Token
    // then would throw before the pipe could close the unwrapped sockets. The token stays usable (and cancelled).
    private readonly CancellationToken _cancellationToken;
    private readonly IConnection _consumerConnection;
    private readonly TunnelSessionRegistry? _registry;

    private int _disposed;
    private Task? _pipeTask;

    public TunnelSession(IConnection consumerConnection, TunnelOptions options, TunnelSessionRegistry? registry = null, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(consumerConnection);

        _options = options ?? throw new ArgumentNullException(nameof(options));
        _cts = new();
        _cancellationToken = _cts.Token;
        _consumerConnection = consumerConnection;
        _connectionId = consumerConnection.ConnectionId;
        _registry = registry;
        _logger = logger;
    }

    /// <summary>
    /// Transitions the connection to the provider data connection.
    /// Unwraps both sockets and spawns the bi-directional raw socket bridge.
    /// </summary>
    public void StartTunnel(IConnection providerDataConnection)
    {
        ArgumentNullException.ThrowIfNull(providerDataConnection);

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        // Detach raw socket from Nalix engine
        _consumerConnection.ExcludeFromIdleTimeout = true;
        providerDataConnection.ExcludeFromIdleTimeout = true;

        if (_consumerConnection.Transport is not IConnection.ISocketTransport consumerSocketTransport)
        {
            throw new NotSupportedException("Consumer connection does not support socket unwrapping.");
        }

        if (providerDataConnection.Transport is not IConnection.ISocketTransport providerSocketTransport)
        {
            throw new NotSupportedException("Provider connection does not support socket unwrapping.");
        }

        Socket consumerSocket = consumerSocketTransport.Unwrap();
        Socket providerSocket;

        try
        {
            providerSocket = providerSocketTransport.Unwrap();
        }
        catch
        {
            // The consumer socket is detached from its connection now, so disposing the connection would not close it.
            consumerSocket.Dispose();
            throw;
        }

        // Start bi-directional piping and recover stolen data
        _pipeTask = this.StartTunnelAndCleanupAsync(consumerSocket, providerSocket, providerDataConnection);
    }

    private static async Task RecoverStolenDataAsync(IConnection sourceConnection, Socket destinationSocket)
    {
        if (sourceConnection.Transport is IConnection.ISocketTransport transport)
        {
            try
            {
                if (transport.ReceiveLoopTask is not null)
                {
                    await transport.ReceiveLoopTask.ConfigureAwait(false);
                }

                byte[]? stolen = transport.StolenData;
                if (stolen != null && stolen.Length > 0)
                {
                    _ = await destinationSocket.SendAsync(stolen, SocketFlags.None).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                // Ignore exceptions during recovery
            }
            finally
            {
                sourceConnection.Dispose();
            }
        }
    }

    public ValueTask DisposeAsync() => this.CleanupAsync(waitForPipe: true);

    private async ValueTask CleanupAsync(bool waitForPipe)
    {
        bool firstDispose = Interlocked.Exchange(ref _disposed, 1) == 0;

        if (firstDispose)
        {
            try
            {
                await _cts.CancelAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex)) { }
        }

        if (waitForPipe && _pipeTask is not null)
        {
            try
            {
                await _pipeTask.ConfigureAwait(false);
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex)) { }
        }

        if (!firstDispose)
        {
            return;
        }

        if (_registry is not null)
        {
            // Only remove our own entry: a session that lost a register race must not drop the live one.
            _ = _registry.TryRemove(_connectionId, this);
        }

        _cts.Dispose();
        _consumerConnection.Dispose();
    }

    private async Task StartTunnelAndCleanupAsync(Socket consumerSocket, Socket providerSocket, IConnection providerDataConnection)
    {
        // Each receive loop ends only when its peer sends or closes, so a side may never finish before the other has
        // had its reply. Each direction therefore starts as soon as its own source has been recovered: the stolen bytes
        // go out first, then the pump reads the socket.
        Task recoverConsumer = RecoverStolenDataAsync(_consumerConnection, providerSocket);
        Task recoverProvider = RecoverStolenDataAsync(providerDataConnection, consumerSocket);

        try
        {
            await TunnelPipe.StartAsync(consumerSocket, providerSocket, _options, recoverConsumer, recoverProvider, _cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            if (_logger != null && _logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "[Tunneling.TunnelSession] ended connection={ConnectionId} reason=socket-exception", _connectionId);
            }
        }
        finally
        {
            // The pipe closed both sockets, which ends any receive loop still waiting on them.
            await Task.WhenAll(recoverConsumer, recoverProvider).ConfigureAwait(false);
            await this.CleanupAsync(waitForPipe: false).ConfigureAwait(false);
        }
    }
}
