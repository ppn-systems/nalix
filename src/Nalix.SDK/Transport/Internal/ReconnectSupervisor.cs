// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.Abstractions.Networking.Protocols;
using Nalix.SDK.Transport.Extensions;

namespace Nalix.SDK.Transport.Internal;

/// <summary>
/// Drives automatic reconnection for a <see cref="TransportSession"/> when
/// <see cref="Options.TransportOptions.AutoReconnectEnabled"/> is set. Reconnects
/// with exponential backoff + jitter, reuses <see cref="ResumeExtensions.ConnectWithResumeDetailedAsync"/>
/// for the resume/handshake flow, and invokes the session's re-auth hook after a
/// fresh handshake (not a resume) before signalling readiness.
/// </summary>
internal sealed class ReconnectSupervisor
{
    private readonly TransportSession _session;
    private readonly Random _jitter = new();

    private volatile TaskCompletionSource<bool>? _readyTcs;
    private CancellationTokenSource? _loopCts;
    private Exception? _handledError;

    // Set when a disconnect is swallowed because a reconnect loop is already in flight, so the loop
    // knows the connection it just established (or is still re-authenticating) has been lost again.
    private int _disconnectDuringAttempt;

    // Serializes "record a drop" (OnDisconnected) against "publish ready" (ReconnectLoopAsync), so a drop
    // cannot be recorded in the gap between the loop's final connectivity check and the ready publish.
    private readonly Lock _gate = new();
    private readonly Lock _ctsLock = new();

    public ReconnectSupervisor(TransportSession session)
    {
        _session = session;
        if (_session.SupportsAutoReconnect)
        {
            _session.OnDisconnected += this.OnDisconnected;
        }
    }

    internal void CancelPendingReconnect()
    {
        CancellationTokenSource? cts;
        lock (_ctsLock)
        {
            cts = _loopCts;
        }

        if (cts is not null)
        {
            try
            {
#pragma warning disable CA1849 // Synchronous cancellation from MarkIntentionalDisconnect; loop catches OperationCanceledException immediately.
                cts.Cancel();
#pragma warning restore CA1849
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    internal void HandleTransportDisconnected(Exception ex)
    {
        if (!_session.SupportsAutoReconnect || !_session.Options.AutoReconnectEnabled)
        {
            return;
        }

        _ = Interlocked.Exchange(ref _handledError, ex);
        this.BeginReconnect();
    }

    /// <summary>
    /// Gets a value indicating whether an automatic reconnect loop is currently in flight.
    /// </summary>
    public bool IsReconnecting => _readyTcs is not null;

    /// <summary>
    /// Awaits until the session is connected and (if a fresh handshake occurred) re-authenticated.
    /// Completes immediately if the session is already connected and no reconnect is in flight.
    /// </summary>
    public Task ReadyAsync(CancellationToken ct)
    {
        TaskCompletionSource<bool>? tcs = _readyTcs;
        return tcs is null ? Task.CompletedTask : tcs.Task.WaitAsync(ct);
    }

    // OnDisconnected fires for both unexpected drops and explicit DisconnectAsync() calls.
    // Concrete sessions should call TransportSession.MarkIntentionalDisconnect() from DisconnectAsync()
    // so ConsumeIntentionalDisconnect() can prevent auto-reconnect for app-initiated disconnects.
    private void OnDisconnected(object? sender, Exception ex)
    {
        if (ReferenceEquals(Interlocked.CompareExchange(ref _handledError, null, ex), ex))
        {
            return;
        }

        this.BeginReconnect();
    }

    private void BeginReconnect()
    {
        if (!_session.SupportsAutoReconnect || !_session.Options.AutoReconnectEnabled)
        {
            return;
        }

        if (_session.ConsumeIntentionalDisconnect())
        {
            // Application called DisconnectAsync() itself (e.g. logout) — do not reconnect.
            return;
        }

        // Any application disconnect issued from here on must stop the loop, even though it may not raise OnDisconnected.
        long startEpoch = _session.IntentionalDisconnectEpoch;
        TaskCompletionSource<bool> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenSource loopCts = new();
        lock (_gate)
        {
            if (Interlocked.CompareExchange(ref _readyTcs, tcs, null) is not null)
            {
                // A reconnect loop is already in flight; make it re-check before publishing ready.
                Volatile.Write(ref _disconnectDuringAttempt, 1);
                loopCts.Dispose();
                return;
            }
        }

        lock (_ctsLock)
        {
            _loopCts = loopCts;
        }

        _ = this.ReconnectLoopAsync(tcs, loopCts, startEpoch);
    }

    // A DisconnectAsync() during backoff is recorded on the epoch only. A session with no live socket never
    // raises OnDisconnected for it, and DisconnectAsync() consumes the flag itself, so the loop must compare epochs.
    private bool IsStopRequested(long startEpoch) =>
        !_session.SupportsAutoReconnect || !_session.Options.AutoReconnectEnabled || _session.IntentionalDisconnectEpoch != startEpoch;

    private async Task ReconnectLoopAsync(TaskCompletionSource<bool> tcs, CancellationTokenSource loopCts, long startEpoch)
    {
        int attempt = 0;
        int maxAttempts = _session.Options.ReconnectMaxAttempts;
        int baseDelay = _session.Options.ReconnectBaseDelayMillis;
        int maxDelay = _session.Options.ReconnectMaxDelayMillis;
        CancellationToken loopCt = loopCts.Token;

        try
        {
            while (maxAttempts <= 0 || attempt < maxAttempts)
            {
                if (this.IsStopRequested(startEpoch) || loopCt.IsCancellationRequested)
                {
                    break;
                }

                attempt++;

                // Set while application code runs, so its ObjectDisposedException is not read as the session's own.
                bool inCallback = false;

                int shift = Math.Min(attempt - 1, 30);
                int delay = (int)Math.Min(maxDelay, baseDelay * (1L << shift));
                delay = (int)(delay * (0.8 + (_jitter.NextDouble() * 0.4))); // +/-20% jitter

                if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Reconnect.Scheduled))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Reconnect.Scheduled, new DiagnosticLog("SDK.ReconnectSupervisor:Run", $"reconnect-scheduled attempt={attempt} max={maxAttempts} delay-ms={delay}"));
                }

                try
                {
                    await Task.Delay(delay, loopCt).ConfigureAwait(false);

                    if (this.IsStopRequested(startEpoch) || loopCt.IsCancellationRequested)
                    {
                        break;
                    }

                    ProtocolReason reason;
                    Volatile.Write(ref _disconnectDuringAttempt, 0);
                    _session.EnterDeferReady();
                    try
                    {
                        // Dial the endpoint the session was connected to: ConnectAsync(host, port) overrides the options.
                        reason = await _session.ConnectWithResumeDetailedAsync(
                            _session.LastConnectHost, _session.LastConnectPort, loopCt).ConfigureAwait(false);

                        if (reason == ProtocolReason.NONE)
                        {
                            if (_session.OnResumedAsync is { } onResumed)
                            {
                                inCallback = true;
                                await onResumed(loopCt).ConfigureAwait(false);
                                inCallback = false;
                            }
                        }
                        else if (_session.OnReauthenticateAsync is { } reauth)
                        {
                            inCallback = true;
                            await reauth(loopCt).ConfigureAwait(false);
                            inCallback = false;
                        }
                    }
                    finally
                    {
                        _session.ExitDeferReady();
                    }

                    lock (_gate)
                    {
                        // IsConnected must be read before the flag: reading it can itself record a drop.
                        bool connected = _session.IsConnected;
                        if (Volatile.Read(ref _disconnectDuringAttempt) != 0 || !connected || _session.IntentionalDisconnectEpoch != startEpoch)
                        {
                            // The connection dropped while the resume/re-auth callbacks were running (and the
                            // drop was swallowed); publishing ready now would hand out a dead session. This counts
                            // as a failed attempt, so a server that keeps dropping right after connect is given up on.
                            SdkTelemetry.RecordReconnect(SdkTelemetry.ReconnectFailed);
                            if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Reconnect.AttemptFailed))
                            {
                                DiagnosticsEvents.Write(DiagnosticsEvents.Reconnect.AttemptFailed, new DiagnosticLog("SDK.ReconnectSupervisor:Run", $"reconnect-dropped-during-callbacks attempt={attempt}"));
                            }
                            continue;
                        }

                        _readyTcs = null;
                    }

                    SdkTelemetry.RecordReconnect(reason == ProtocolReason.NONE ? SdkTelemetry.ReconnectResumed : SdkTelemetry.ReconnectHandshake);
                    if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Reconnect.Succeeded))
                    {
                        DiagnosticsEvents.Write(DiagnosticsEvents.Reconnect.Succeeded, new DiagnosticLog("SDK.ReconnectSupervisor:Run", $"reconnected attempts={attempt} resumed={reason == ProtocolReason.NONE} reason={reason}"));
                    }
                    _ = tcs.TrySetResult(true);
                    _session.NotifyReady();
                    return;
                }
                catch (OperationCanceledException) when (loopCt.IsCancellationRequested || this.IsStopRequested(startEpoch))
                {
                    break;
                }
                catch (ObjectDisposedException ex) when (!inCallback)
                {
                    // The session was disposed while reconnecting; retrying can never succeed.
                    _readyTcs = null;
                    _ = tcs.TrySetException(ex);
                    return;
                }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                {
                    SdkTelemetry.RecordReconnect(SdkTelemetry.ReconnectFailed);
                    if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Reconnect.AttemptFailed))
                    {
                        DiagnosticsEvents.Write(DiagnosticsEvents.Reconnect.AttemptFailed, new DiagnosticLog("SDK.ReconnectSupervisor:Run", $"reconnect-attempt-failed attempt={attempt}", ex));
                    }

                    // Keep retrying until attempts are exhausted; transient connect/handshake
                    // failures are expected during an outage.
                }
            }

            _readyTcs = null;

            bool stoppedByApp = _session.IntentionalDisconnectEpoch != startEpoch;
            if (!stoppedByApp && _session.Options.AutoReconnectEnabled)
            {
                if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.Reconnect.GaveUp))
                {
                    DiagnosticsEvents.Write(DiagnosticsEvents.Reconnect.GaveUp, new DiagnosticLog("SDK.ReconnectSupervisor:Run", $"reconnect-gave-up attempts={attempt}"));
                }
            }
            _ = tcs.TrySetException(stoppedByApp
                ? new OperationCanceledException("Auto-reconnect stopped: DisconnectAsync() was called.")
                : _session.Options.AutoReconnectEnabled
                    ? new TimeoutException($"Auto-reconnect gave up after {attempt} attempt(s).")
                    : new OperationCanceledException("Auto-reconnect stopped: AutoReconnectEnabled was disabled."));
        }
        finally
        {
            lock (_ctsLock)
            {
                if (ReferenceEquals(_loopCts, loopCts))
                {
                    _loopCts = null;
                }
            }

            loopCts.Dispose();
        }
    }
}
