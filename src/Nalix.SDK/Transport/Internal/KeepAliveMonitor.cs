// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Threading;
using System.Threading.Tasks;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;
using Nalix.SDK.Options;
using Nalix.SDK.Transport.Extensions;

namespace Nalix.SDK.Transport.Internal;

/// <summary>
/// Pings the server every <see cref="TransportOptions.KeepAliveIntervalMillis"/> and faults the session after
/// <see cref="TransportOptions.KeepAliveMissThreshold"/> consecutive missed replies. At most one probe loop is current.
/// </summary>
#pragma warning disable CA1001 // The source is cancelled and disposed by Stop(), which the session calls on disconnect and dispose.
internal sealed class KeepAliveMonitor(TransportSession session)
#pragma warning restore CA1001
{
    private readonly TransportSession _session = session;
    private readonly Lock _lock = new();
    private CancellationTokenSource? _cts;

    /// <summary>
    /// Starts a probe loop, replacing the current one. Does nothing when keep-alive is off or the session is not connected.
    /// </summary>
    internal void StartIfEnabled()
    {
        if (_session.Options.KeepAliveIntervalMillis <= 0 || !_session.IsConnected)
        {
            return;
        }

        CancellationTokenSource next = new();
        CancelAndDispose(this.Swap(next));

        _ = this.RunAsync(next);
    }

    /// <summary>Stops the current probe loop, if any.</summary>
    internal void Stop() => CancelAndDispose(this.Swap(null));

    private CancellationTokenSource? Swap(CancellationTokenSource? next)
    {
        lock (_lock)
        {
            CancellationTokenSource? previous = _cts;
            _cts = next;
            return previous;
        }
    }

    private static void CancelAndDispose(CancellationTokenSource? previous)
    {
        if (previous is null)
        {
            return;
        }

        try
        {
            previous.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            previous.Dispose();
        }
    }

    private async Task RunAsync(CancellationTokenSource cts)
    {
        CancellationToken ct = cts.Token;
        int consecutiveMisses = 0;

        try
        {
            while (!ct.IsCancellationRequested && _session.IsConnected)
            {
                int intervalMs = _session.Options.KeepAliveIntervalMillis;
                if (intervalMs <= 0)
                {
                    break;
                }

                await Task.Delay(intervalMs, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested || !_session.IsConnected)
                {
                    break;
                }

                if (_session.IsNegotiating)
                {
                    continue;
                }

                try
                {
                    int timeoutMs = Math.Max(100, _session.Options.KeepAliveTimeoutMillis);
                    _ = await _session.PingAsync(timeoutMs, ct).ConfigureAwait(false);
                    consecutiveMisses = 0;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                {
                    consecutiveMisses++;
                    if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.KeepAlive.Missed))
                    {
                        DiagnosticsEvents.Write(DiagnosticsEvents.KeepAlive.Missed, new DiagnosticLog("SDK.TransportSession:KeepAlive", $"pong-missed misses={consecutiveMisses} threshold={Math.Max(1, _session.Options.KeepAliveMissThreshold)}", ex));
                    }
                    int threshold = Math.Max(1, _session.Options.KeepAliveMissThreshold);
                    if (consecutiveMisses >= threshold && !ct.IsCancellationRequested && _session.IsConnected)
                    {
                        if (DiagnosticsEvents.Source.IsEnabled(DiagnosticsEvents.KeepAlive.Failed))
                        {
                            DiagnosticsEvents.Write(DiagnosticsEvents.KeepAlive.Failed, new DiagnosticLog("SDK.TransportSession:KeepAlive", $"keepalive-failed misses={consecutiveMisses}"));
                        }
                        await _session.FaultFromKeepAliveAsync(
                            new NetworkException(
                                $"Keepalive failed after {consecutiveMisses} missed PONG response(s): {ex.Message}", ex)).ConfigureAwait(false);
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }
}
