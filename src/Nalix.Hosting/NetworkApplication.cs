// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Nalix.Abstractions;
using Nalix.Abstractions.Concurrency;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking;
using Nalix.Environment.Configuration;
using Nalix.Framework;
using Nalix.Framework.Injection;
using Nalix.Framework.Tasks;
using Nalix.Hosting.Internal;
using Nalix.Hosting.Options;
using Nalix.Hosting.Protocols;
using Nalix.Network.Connections;
using Nalix.Runtime.Dispatching;

#pragma warning disable NALIX040 // NetworkApplicationBuilder should configure BufferPoolManager
#pragma warning disable NALIX041 // NetworkApplicationBuilder should configure ConnectionHub

namespace Nalix.Hosting;

/// <summary>
/// Represents a runnable host for Nalix TCP servers.
/// </summary>
/// <remarks>
/// Use <see cref="CreateBuilder"/> to configure a host instance, then call
/// <see cref="ActivateAsync(CancellationToken)"/>, <see cref="RunAsync(CancellationToken)"/>,
/// or the lifecycle methods inherited from <see cref="IActivatable"/> and
/// <see cref="IActivatableAsync"/>.
/// </remarks>
public sealed class NetworkApplication : IActivatableAsync, IAsyncDisposable
{
    #region Fields

#pragma warning disable CA2213 // Never allocates an OS WaitHandle; left undisposed so a RunAsync still finishing when the application is disposed can stop it.
    private readonly SemaphoreSlim _gate = new(1, 1);
#pragma warning restore CA2213
    private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ILogger _logger;
    private readonly Action _prepareCallbacks;
    private readonly Func<IPacketDispatch> _dispatchFactory;
    private readonly IReadOnlyList<Func<IPacketDispatch, ListenerBinding>> _serverFactories;

    private readonly List<IListener> _listeners = [];
    private readonly List<IProtocol> _protocols = [];
    private readonly List<(NetworkTransport Transport, IListener Listener, IProtocol? Protocol)> _registeredTransports = [];

    private bool _isStarted;
    private bool _isDisposed;
    private IPacketDispatch? _packetDispatch;

    #endregion Fields

    #region Constructors

    internal NetworkApplication(
        ILogger logger,
        Action prepareCallbacks,
        Func<IPacketDispatch> dispatchFactory,
        IReadOnlyList<Func<IPacketDispatch, ListenerBinding>> serverFactories)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _prepareCallbacks = prepareCallbacks ?? throw new ArgumentNullException(nameof(prepareCallbacks));
        _dispatchFactory = dispatchFactory ?? throw new ArgumentNullException(nameof(dispatchFactory));
        _serverFactories = serverFactories ?? throw new ArgumentNullException(nameof(serverFactories));
    }

    #endregion Constructors

    #region APIs

    /// <summary>
    /// Creates a minimal <see cref="NetworkApplication"/> with sensible defaults:
    /// <list type="bullet">
    ///   <item>Default logger</item>
    ///   <item>Default ConnectionHub + BufferPoolManager</item>
    ///   <item>Default TCP binding on port from configuration (or 8080)</item>
    ///   <item>Automatic handler scanning from calling assembly</item>
    /// </list>
    /// </summary>
    /// <param name="port">Optional port override. If null, uses configuration or defaults to 8080.</param>
    /// <returns>A ready-to-run minimal NetworkApplication.</returns>
    public static NetworkApplication CreateMinimal(ushort? port = null)
    {
        NetworkApplicationBuilder builder = CreateBuilder();

        // Default TCP binding with DefaultProtocol
        IProtocolBindingBuilder tcpBuilder = builder.MapTcp<DefaultProtocol>();

        if (port.HasValue)
        {
            _ = tcpBuilder.OnPort(port.Value);
        }

        _ = tcpBuilder.Bind();

        // Note: Assembly scanning has been removed for Native AOT compatibility.
        // Handlers are discovered via source-generated PacketHandlerRegistry
        // or registered explicitly via MapHandlers<T>().

        NetworkApplication application = builder.Build();
        return application;
    }

    /// <summary>
    /// Creates a new builder for <see cref="NetworkApplication"/>.
    /// </summary>
    /// <returns>A new <see cref="NetworkApplicationBuilder"/> instance.</returns>
    public static NetworkApplicationBuilder CreateBuilder() => new(new HostingBuilderContext());

    /// <summary>
    /// Runs the host until cancellation is requested.
    /// </summary>
    /// <param name="cancellationToken">A token that stops the host when canceled.</param>
    /// <returns>A task that completes when the host has stopped.</returns>
    /// <remarks>
    /// The run also ends when the application is disposed.
    /// Canceling <paramref name="cancellationToken"/> starts a graceful shutdown through
    /// <see cref="DeactivateAsync(CancellationToken)"/>, so connected WebSocket clients get a
    /// 1001 (endpoint unavailable) close frame. The token only stops the run; it is not handed to
    /// the listeners, whose own cancellation would drop every socket before shutdown could close it.
    /// </remarks>
    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // Listeners tie their lifetime to the activation token (see TcpListenerBase.Activate): passing the
        // shutdown token here would abort every socket the moment it is canceled.
        await this.ActivateAsync(CancellationToken.None).ConfigureAwait(false);

        try
        {
            // Disposing the application stops it as well, so the run ends then instead of waiting for the token.
            await _disposed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            await this.DeactivateAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public async Task ActivateAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _isDisposed), this);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _isDisposed), this);

            if (_isStarted)
            {
                return;
            }

            _prepareCallbacks();

            if (_packetDispatch is not null)
            {
                try { _packetDispatch.Deactivate(cancellationToken); }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex)) { }
                try { (_packetDispatch as IDisposable)?.Dispose(); }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex)) { }
                _packetDispatch = null;
            }

            _packetDispatch = _dispatchFactory();

            try
            {
                InstanceManager.Instance.Register<IPacketDispatch>(_packetDispatch);
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                _logger.LogDebug(ex, "IPacketDispatch registration replaced existing instance.");
            }

            try
            {
                // Inside the try: a dispatch whose Activate throws must be cleaned up like a failed listener,
                // because DeactivateAsync and Dispose skip an application that never finished starting.
                _packetDispatch.Activate(cancellationToken);

                for (int i = 0; i < _serverFactories.Count; i++)
                {
                    ListenerBinding server = _serverFactories[i](_packetDispatch);

                    if (server.Protocol is not null)
                    {
                        _protocols.Add(server.Protocol);
                    }

                    _listeners.Add(server.Listener);

                    if (server.Transport is NetworkTransport transport)
                    {
                        ReportRegistry.Instance.Register<IListener>(transport, server.Listener);

                        if (server.Protocol is not null)
                        {
                            ReportRegistry.Instance.Register<IProtocol>(transport, server.Protocol);
                        }

                        _registeredTransports.Add((transport, server.Listener, server.Protocol));
                    }

                    server.Listener.Activate(cancellationToken);
                }
            }
            catch
            {
                this.CleanupPartialActivation(cancellationToken);
                throw;
            }

            _isStarted = true;
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    private void CleanupPartialActivation(CancellationToken cancellationToken)
    {
        this.UnregisterTransportReports();

        for (int i = _listeners.Count - 1; i >= 0; i--)
        {
            try { _listeners[i].Deactivate(cancellationToken); }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex)) { }
            try { _listeners[i].Dispose(); }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex)) { }
        }
        _listeners.Clear();

        for (int i = _protocols.Count - 1; i >= 0; i--)
        {
            try { _protocols[i].Dispose(); }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex)) { }
        }
        _protocols.Clear();

        try { _packetDispatch?.Deactivate(cancellationToken); }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex)) { }
        try { (_packetDispatch as IDisposable)?.Dispose(); }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex)) { }
        _packetDispatch = null;
    }

    /// <inheritdoc />
    public async Task DeactivateAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_isStarted)
            {
                return;
            }

            HostingOptions hostingOptions = ConfigurationManager.Instance.Get<HostingOptions>();

            this.UnregisterTransportReports();

            // Drain before the listeners stop: deactivating a listener cancels the token its receive loops were
            // started with, which shuts every accepted socket down, so a reply still being processed would be lost.
            await WaitForPendingPacketsAsync(hostingOptions.GracefulDrainTimeoutMs, cancellationToken).ConfigureAwait(false);

            for (int i = _listeners.Count - 1; i >= 0; i--)
            {
                // Separate guards, as in CleanupPartialActivation: a listener whose Deactivate throws must still be disposed.
                try
                {
                    _listeners[i].Deactivate(cancellationToken);
                }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                {
                }

                try
                {
                    _listeners[i].Dispose();
                }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                {
                }
            }

            _listeners.Clear();

            CloseRemainingConnections();

            for (int i = _protocols.Count - 1; i >= 0; i--)
            {
                try
                {
                    _protocols[i].Dispose();
                }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                {
                }
            }

            _protocols.Clear();

            try
            {
                _packetDispatch?.Deactivate(cancellationToken);
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                if (_logger.IsEnabled(LogLevel.Error))
                {
                    _logger.LogError(ex, "Failed to deactivate packet dispatch.");
                }
            }

            try
            {
                (_packetDispatch as IDisposable)?.Dispose();
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                if (_logger.IsEnabled(LogLevel.Error))
                {
                    _logger.LogError(ex, "Failed to dispose packet dispatch.");
                }
            }

            _packetDispatch = null;

            _isStarted = false;

            // BUG-Fix: Ensure all background workers are fully stopped before returning.
            // Without this, "zombie" tasks from Test A might interfere with Test B's resources.
            ITaskManager? taskManager = InstanceManager.Instance.GetExistingInstance<ITaskManager>();

            if (taskManager is not null)
            {
                using CancellationTokenSource? timeoutCts = hostingOptions.ShutdownTimeoutMs > 0
                    ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                    : null;
                timeoutCts?.CancelAfter(hostingOptions.ShutdownTimeoutMs);
                CancellationToken waitToken = timeoutCts?.Token ?? cancellationToken;

                // Wait for all network and time-related workers (listeners, dispatchers, timing wheels, etc.)
                try
                {
                    TaskManager tm = InstanceManager.Instance.GetOrCreateInstance<TaskManager>();
                    await tm.WaitGroupAsync("net/*", waitToken).ConfigureAwait(false);
                    await tm.WaitGroupAsync(TaskNaming.Tags.Time, waitToken).ConfigureAwait(false);
                    await tm.WaitGroupAsync("time/*", waitToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                {
                    _logger.LogWarning(ex, "Failed to wait for background workers during shutdown.");
                }
            }
        }
        finally
        {
            _ = _gate.Release();
        }
    }

    private static async Task WaitForPendingPacketsAsync(int drainTimeoutMs, CancellationToken cancellationToken)
    {
        IConnectionHub? hub = InstanceManager.Instance.GetExistingInstance<IConnectionHub>();
        if (hub is null || hub.Count == 0)
        {
            return;
        }

        if (drainTimeoutMs > 0)
        {
            long deadlineMs = System.Environment.TickCount64 + drainTimeoutMs;
            while (System.Environment.TickCount64 < deadlineMs && !cancellationToken.IsCancellationRequested)
            {
                bool hasPending = false;
                foreach (IConnection conn in hub.ListConnections())
                {
                    if (conn is Connection { PendingPackets: > 0 } or WebSocketConnection { PendingPackets: > 0 } or DatagramConnection { PendingPackets: > 0 })
                    {
                        hasPending = true;
                        break;
                    }
                }

                if (!hasPending)
                {
                    break;
                }

                try
                {
                    await Task.Delay(25, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Cancellation only cuts the drain wait short; shutdown still closes the connections.
                    break;
                }
            }
        }
    }

    private static void CloseRemainingConnections()
    {
        IConnectionHub? hub = InstanceManager.Instance.GetExistingInstance<IConnectionHub>();
        if (hub is null || hub.Count == 0)
        {
            return;
        }

        foreach (IConnection conn in hub.ListConnections())
        {
            try
            {
                conn.Disconnect("Server is shutting down.");
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _isDisposed, true))
        {
            return;
        }

        try
        {
            await this.DeactivateAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            if (_logger.IsEnabled(LogLevel.Warning))
            {
                _logger.LogWarning(ex, "Failed to stop Nalix application during dispose.");
            }
        }

        _ = _disposed.TrySetResult();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _isDisposed, true))
        {
            return;
        }

        Task deactivateTask = this.DeactivateAsync(CancellationToken.None);

        if (deactivateTask.IsCompleted)
        {
            if (deactivateTask.Exception?.GetBaseException() is Exception ex)
            {
                if (_logger.IsEnabled(LogLevel.Warning))
                {
                    _logger.LogWarning(ex, "Failed to stop Nalix application during dispose.");
                }
            }
        }
        else
        {
            try
            {
                deactivateTask.GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                if (_logger.IsEnabled(LogLevel.Warning))
                {
                    _logger.LogWarning(ex, "Failed to stop Nalix application during dispose.");
                }
            }
        }

        _ = _disposed.TrySetResult();
    }

    private void UnregisterTransportReports()
    {
        for (int i = 0; i < _registeredTransports.Count; i++)
        {
            (NetworkTransport transport, IListener listener, IProtocol? protocol) = _registeredTransports[i];

            if (ReferenceEquals(ReportRegistry.Instance.Get<IListener>(transport), listener))
            {
                _ = ReportRegistry.Instance.Unregister<IListener>(transport);
            }

            if (protocol is not null && ReferenceEquals(ReportRegistry.Instance.Get<IProtocol>(transport), protocol))
            {
                _ = ReportRegistry.Instance.Unregister<IProtocol>(transport);
            }
        }

        _registeredTransports.Clear();
    }

    #endregion APIs
}
