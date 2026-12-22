// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Concurrency;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking;
using Nalix.Environment.Configuration;
using Nalix.Framework.Injection;
using Nalix.Framework.Memory.Objects;
using Nalix.Network.Internal.Initialization;
using Nalix.Network.Internal.Protocol;
using Nalix.Network.Internal.Tcp;
using Nalix.Network.Internal.Time;
using Nalix.Network.Options;

#pragma warning disable IDE0079 // Remove unnecessary suppression
#pragma warning disable CA2213 // Disposable fields should be disposed

namespace Nalix.Network.Listeners.Tcp;

[SkipLocalsInit]
[DebuggerNonUserCode]
public abstract partial class TcpListenerBase : IListener
{
    #region Fields

    private protected readonly ushort _port;

    private protected readonly SemaphoreSlim _lock;
    private protected readonly IConnectionHub _hub;
    private protected readonly IProtocol _protocol;

    private protected readonly NetworkSocketOptions _config;
    private protected readonly ProxyProtocolOptions _proxyConfig;
    private protected readonly TimingWheel _timing;
    private protected readonly ObjectPoolManager _pool;
    private protected readonly IConnectionGuard _limiter;

    private int _state;
    private int _isDisposed;
    private int _stopInitiated;

    /// <summary>1 while this listener holds an activation of the shared <see cref="TimingWheel"/>.</summary>
    private int _timingActivated;

    private Socket? _listener;
    private CancellationTokenSource? _cts;
    private IWorkerHandle[]? _acceptWorkers;
    private CancellationToken _cancellationToken;
    private CancellationTokenRegistration _cancelReg;

    /// <summary>
    /// Gets the connection guard used to limit the number of concurrent connections.
    /// </summary>
    protected internal IConnectionGuard Limiter => _limiter;

    #endregion Fields

    #region Properties

    /// <summary>
    /// Gets the current state of the listener.
    /// </summary>
    private ListenerState State => (ListenerState)Volatile.Read(ref _state);

    /// <summary>
    /// Gets the current number of connections queued in the accept processing channel.
    /// </summary>
    public int ProcessChannelCount => _processQueue.Count;

    #endregion Properties

    #region Enums

    // STOPPED -> STARTING -> RUNNING -> STOPPING -> STOPPED
    private enum ListenerState
    {
        STOPPED = 0,
        STARTING = 1,
        RUNNING = 2,
        STOPPING = 3
    }

    #endregion Enums

    #region Constructors

    /// <summary>
    /// Initializes a new instance of the <see cref="TcpListenerBase"/> class using the port defined in the configuration,
    /// and the specified protocol, buffer pool, and logger.
    /// </summary>
    /// <param name="port">Gets or sets the port number for the network connection.</param>
    /// <param name="protocol">The protocol to handle the connections.</param>
    /// <param name="hub">The connection hub for managing active connections.</param>
    /// <param name="guard">The connection guard.</param>
    [DebuggerStepThrough]
    protected TcpListenerBase(ushort port, IProtocol protocol, IConnectionHub hub, IConnectionGuard guard)
    {
        ArgumentNullException.ThrowIfNull(hub, nameof(hub));
        ArgumentNullException.ThrowIfNull(guard, nameof(guard));
        ArgumentNullException.ThrowIfNull(protocol, nameof(protocol));

        _isDisposed = 0;

        _hub = hub;
        _port = port;
        _protocol = protocol;
        _state = (int)ListenerState.STOPPED;

        // Fetch infrastructure instances via InstanceManager for proper test isolation

        _config = ConfigurationManager.Instance.Get<NetworkSocketOptions>();
        _proxyConfig = ConfigurationManager.Instance.Get<ProxyProtocolOptions>();

        _timing = InstanceManager.Instance.GetOrCreateInstance<TimingWheel>();
        _pool = ObjectPoolManager.Shared;
        _limiter = guard;

        _config.Validate();

        // The accept path trusts PROXY headers only when RequireTrustedProxy is set, so options changed in code
        // (not loaded from the INI file, which validates them) must not enable the protocol without it.
        _proxyConfig.Validate();

        _lock = new SemaphoreSlim(1, 1);

        _processQueue = new ConnectionProcessQueue(port, _config, this.Metrics, this.ProcessConnection);
        _proxyReader = new ProxyHeaderReader(port, _proxyConfig, _pool, this.Metrics, this.AcceptProxiedSocket, _processQueue.Enqueue);

        _ = nameof(NetworkPoolInitializer);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="TcpListenerBase"/> class using the port defined in the configuration,
    /// and the specified protocol, buffer pool, and logger.
    /// </summary>
    /// <param name="protocol">The protocol to handle the connections.</param>
    /// <param name="hub">The connection hub for managing active connections.</param>
    /// <param name="guard">The connection guard.</param>
    [DebuggerStepThrough]
    protected TcpListenerBase(IProtocol protocol, IConnectionHub hub, IConnectionGuard guard)
        : this(ConfigurationManager.Instance.Get<NetworkSocketOptions>().Port, protocol, hub, guard)
    {
    }

    #endregion Constructors

    #region Private Methods

    [DebuggerStepThrough]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void SCHEDULE_STOP()
    {
        if (Interlocked.Exchange(ref _stopInitiated, 1) != 0)
        {
            return;
        }

        _ = Task.Factory.StartNew(
            static state =>
            {
                if (state is TcpListenerBase self && Volatile.Read(ref self._isDisposed) == 0)
                {
                    try
                    {
                        self.Deactivate(CancellationToken.None);
                    }
                    catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                    {
                        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.LoopFaulted))
                        {
                            DiagnosticsEvents.Write(DiagnosticsEvents.Internal.LoopFaulted, new DiagnosticLog("NW.using:cb", $"stop-error port={self._port}", ex));
                        }
                    }
                }
            },
            this,
            CancellationToken.None,
            TaskCreationOptions.DenyChildAttach,
            TaskScheduler.Default);
    }

    #endregion Private Methods

    #region IDispose

    /// <summary>
    /// Disposes the resources used by the listener.
    /// </summary>
    [DebuggerStepThrough]
    public void Dispose()
    {
        this.Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Disposes the resources used by the listener.
    /// </summary>
    /// <param name="disposing">
    /// true to release both managed and unmanaged resources; false to release only unmanaged resources.
    /// </param>
    [DebuggerStepThrough]
    protected virtual void Dispose(bool disposing)
    {
        // Atomic check-and-set: 0 -> 1
        if (Interlocked.CompareExchange(ref _isDisposed, 1, 0) != 0)
        {
            return;
        }

        if (disposing)
        {
            this.Deactivate();

            try
            {
                try
                {
                    _cancelReg.Dispose();
                }
                catch (ObjectDisposedException ex)
                {
                    if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Debug))
                    {
                        DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Debug, new DiagnosticLog("NW.using:Dispose", $"cancel-reg-dispose-ignored port={_port} exception-type={ex.GetType().Name}", ex));
                    }
                }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                {
                    if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Warning))
                    {
                        DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Warning, new DiagnosticLog("NW.using:Dispose", $"cancel-reg-dispose-failed port={_port}", ex));
                    }
                }

                try
                {
                    _cts?.Cancel();
                }
                catch (ObjectDisposedException ex)
                {
                    if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Debug))
                    {
                        DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Debug, new DiagnosticLog("NW.using:Dispose", $"cts-cancel-ignored port={_port} exception-type={ex.GetType().Name}", ex));
                    }
                }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                {
                    if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Warning))
                    {
                        DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Warning, new DiagnosticLog("NW.using:Dispose", $"cts-cancel-failed port={_port}", ex));
                    }
                }

                try
                {
                    _cts?.Dispose();
                }
                catch (ObjectDisposedException ex)
                {
                    if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Debug))
                    {
                        DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Debug, new DiagnosticLog("NW.using:Dispose", $"cts-dispose-ignored port={_port} exception-type={ex.GetType().Name}", ex));
                    }
                }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                {
                    if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Warning))
                    {
                        DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Warning, new DiagnosticLog("NW.using:Dispose", $"cts-dispose-failed port={_port}", ex));
                    }
                }

                _ = Interlocked.Exchange(ref _state, (int)ListenerState.STOPPING);

                try
                {
                    _listener?.Close();
                    _listener?.Dispose();
                }
                catch (ObjectDisposedException ex)
                {
                    if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Debug))
                    {
                        DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Debug, new DiagnosticLog("NW.using:Dispose", $"listener-dispose-ignored port={_port} exception-type={ex.GetType().Name}", ex));
                    }
                }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                {
                    if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Warning))
                    {
                        DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Warning, new DiagnosticLog("NW.using:Dispose", $"listener-dispose-failed port={_port}", ex));
                    }
                }
                finally
                {
                    _listener = null;
                }
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.LoopFaulted))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Internal.LoopFaulted, new DiagnosticLog("NW.using:Dispose", $"dispose-failed port={_port}", ex));
                }
            }

            _ = Interlocked.Exchange(ref _state, (int)ListenerState.STOPPED);

            IWorkerHandle[]? acceptWorkers = Interlocked.Exchange(ref _acceptWorkers, null);
            if (acceptWorkers != null)
            {
                foreach (IWorkerHandle? worker in acceptWorkers)
                {
                    worker?.Dispose();
                }
            }

            this.STOP_PROCESS_CHANNEL();
            _processQueue.Close();

            _lock.Dispose();
        }

        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Internal.Debug))
        {
            DiagnosticsEvents.Write(DiagnosticsEvents.Internal.Debug, new DiagnosticLog("NW.using:Dispose", $"TcpListenerBase disposed port={_port}"));
        }
    }

    #endregion IDispose
}
