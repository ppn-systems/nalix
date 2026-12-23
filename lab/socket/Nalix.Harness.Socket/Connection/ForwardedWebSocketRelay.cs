// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Nalix.Harness.Socket.Connection;

/// <summary>
/// Lightweight local loopback TCP relay that injects <c>X-Forwarded-For</c> into the
/// WebSocket HTTP upgrade request before forwarding bytes to the target Nalix server.
/// </summary>
internal sealed class ForwardedWebSocketRelay : IAsyncDisposable
{
    private readonly string _targetHost;
    private readonly ushort _targetPort;
    private readonly bool _useTls;
    private readonly string _forwardedIp;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptTask;
    private bool _disposed;

    public ForwardedWebSocketRelay(string targetHost, ushort targetPort, bool useTls, string forwardedIp)
    {
        _targetHost = targetHost;
        _targetPort = targetPort;
        _useTls = useTls;
        _forwardedIp = forwardedIp;

        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start(backlog: 4);
        this.LocalPort = checked((ushort)((IPEndPoint)_listener.LocalEndpoint).Port);
        _acceptTask = Task.Run(() => this.RunAcceptLoopAsync(_cts.Token));
    }

    public ushort LocalPort { get; }

    [SuppressMessage("Design", "CA1031", Justification = "Relay background loop terminates on socket close or disposal.")]
    private async Task RunAcceptLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                using TcpClient downstream = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                using TcpClient upstream = new();
                await upstream.ConnectAsync(_targetHost, _targetPort, ct).ConfigureAwait(false);

                downstream.NoDelay = true;
                upstream.NoDelay = true;

                NetworkStream downStream = downstream.GetStream();
                await using (downStream.ConfigureAwait(false))
                {
                    NetworkStream rawUpStream = upstream.GetStream();
                    await using (rawUpStream.ConfigureAwait(false))
                    {
                        Stream upStream = rawUpStream;
                        if (_useTls)
                        {
                            SslStream ssl = new(rawUpStream, leaveInnerStreamOpen: false);
                            await ssl.AuthenticateAsClientAsync(_targetHost).ConfigureAwait(false);
                            upStream = ssl;
                        }

                        await using (upStream.ConfigureAwait(false))
                        {
                            await ForwardUpgradeWithHeaderAsync(downStream, upStream, _forwardedIp, ct).ConfigureAwait(false);

                            Task d2u = downStream.CopyToAsync(upStream, ct);
                            Task u2d = upStream.CopyToAsync(downStream, ct);
                            _ = await Task.WhenAny(d2u, u2d).ConfigureAwait(false);
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch
        {
        }
    }

    private static async Task ForwardUpgradeWithHeaderAsync(
        Stream downstream,
        Stream upstream,
        string forwardedIp,
        CancellationToken ct)
    {
        byte[] buffer = new byte[8192];
        int filled = 0;
        int headerEnd = -1;

        while (filled < buffer.Length)
        {
            int read = await downstream.ReadAsync(buffer.AsMemory(filled), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            filled += read;
            headerEnd = IndexOfHeaderTerminator(buffer.AsSpan(0, filled));
            if (headerEnd >= 0)
            {
                break;
            }
        }

        if (headerEnd < 0)
        {
            if (filled > 0)
            {
                await upstream.WriteAsync(buffer.AsMemory(0, filled), ct).ConfigureAwait(false);
            }

            return;
        }

        byte[] headerLine = Encoding.ASCII.GetBytes($"\r\nX-Forwarded-For: {forwardedIp}");
        await upstream.WriteAsync(buffer.AsMemory(0, headerEnd), ct).ConfigureAwait(false);
        await upstream.WriteAsync(headerLine, ct).ConfigureAwait(false);
        await upstream.WriteAsync(buffer.AsMemory(headerEnd, filled - headerEnd), ct).ConfigureAwait(false);
        await upstream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static int IndexOfHeaderTerminator(ReadOnlySpan<byte> span)
    {
        ReadOnlySpan<byte> marker = "\r\n\r\n"u8;
        return span.IndexOf(marker);
    }

    [SuppressMessage("Design", "CA1031", Justification = "Best-effort relay teardown.")]
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _cts.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        _listener.Dispose();

        try
        {
            await _acceptTask.ConfigureAwait(false);
        }
        catch
        {
        }
        finally
        {
            _cts.Dispose();
        }
    }
}
