// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Net.Sockets;
using Nalix.Abstractions.Exceptions;
using Nalix.Environment.Memory;
using Nalix.Tunneling.Internal;

namespace Nalix.Tunneling;

/// <summary>
/// Provides high-performance bi-directional socket piping for tunneling.
/// </summary>
public static class TunnelPipe
{
    /// <summary>
    /// Pipes data bi-directionally between two raw sockets until one or both are closed.
    /// </summary>
    /// <param name="client">The client socket.</param>
    /// <param name="backend">The backend server socket.</param>
    /// <param name="options">The tunnel options, containing bandwidth and buffer settings.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>A task representing the completed piping operation.</returns>
    public static Task StartAsync(
        Socket client, Socket backend,
        TunnelOptions options,
        CancellationToken cancellationToken = default)
        => StartAsync(client, backend, options, Task.CompletedTask, Task.CompletedTask, cancellationToken);

    /// <summary>
    /// Pipes data bi-directionally like <see cref="StartAsync(Socket, Socket, TunnelOptions, CancellationToken)"/>, but
    /// reads from each socket only once its own <paramref name="clientReady"/> or <paramref name="backendReady"/> task
    /// has completed. Each direction starts on its own, so a side that has not spoken yet never holds up the other.
    /// </summary>
    internal static async Task StartAsync(
        Socket client, Socket backend,
        TunnelOptions options,
        Task clientReady, Task backendReady,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(options);

        using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        long bandwidth = options.MaxBytesPerSecond;
        int bufferSize = options.BufferSize <= 0 ? 8192 : options.BufferSize;

        // MaxBytesPerSecond caps the whole session, so both directions draw from one bucket.
        TokenBucket? bucket = bandwidth > 0 ? new TokenBucket(bandwidth, bandwidth) : null;

        Task<bool> toBackend = PumpWhenReadyAsync(clientReady, client, backend, bucket, bandwidth, bufferSize, cts.Token);
        Task<bool> toClient = PumpWhenReadyAsync(backendReady, backend, client, bucket, bandwidth, bufferSize, cts.Token);

        try
        {
            Task<bool> first = await Task.WhenAny(toBackend, toClient).ConfigureAwait(false);

            // A side that finished sending (end of stream) may still be waiting for the reply, as with a client that
            // half-closes after its request. Its EOF has been passed on, so let the other direction drain instead of
            // tearing the tunnel down. An error or cancellation still ends both directions at once.
            if (await first.ConfigureAwait(false))
            {
                _ = await (first == toBackend ? toClient : toBackend).ConfigureAwait(false);
            }
        }
        finally
        {
            await cts.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(toBackend, toClient).ConfigureAwait(false);

            CloseSocketSafe(client);
            CloseSocketSafe(backend);
        }
    }

    // Returns true when the source reached end of stream (passed on to the destination as a send shutdown), and
    // false when the pump stopped because of cancellation, a socket error or a disposed socket.
    private static async Task<bool> PumpAsync(
        Socket source,
        Socket destination,
        TokenBucket? bucket,
        long maxBytesPerSecond,
        int bufferSize,
        CancellationToken cancellationToken)
    {
        byte[] buffer = BufferLease.ByteArrayPool.Rent(bufferSize);

        // The bucket can charge at most its capacity per call, so never read more than that at once
        // or a large buffer would let each read exceed the bandwidth cap.
        int readSize = bucket != null
            ? (int)Math.Min(bufferSize, maxBytesPerSecond)
            : bufferSize;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                if (bucket != null)
                {
                    await bucket.ConsumeOrWaitAsync(1, cancellationToken).ConfigureAwait(false);
                }

                int received = await source.ReceiveAsync(
                    buffer.AsMemory(0, readSize),
                    SocketFlags.None,
                    cancellationToken).ConfigureAwait(false);

                if (received <= 0)
                {
                    ShutdownSendSafe(destination);
                    return true;
                }

                if (bucket != null)
                {
                    // Since we already consumed 1 token above to block, we consume the rest
                    int remainingToConsume = received - 1;
                    if (remainingToConsume > 0)
                    {
                        await bucket.ConsumeOrWaitAsync(remainingToConsume, cancellationToken).ConfigureAwait(false);
                    }
                }

                int sent = await SendAsync(
                    destination,
                    buffer.AsMemory(0, received),
                    cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (SocketException) { }
        // A socket closed by its owner while the pump waits between calls (for example for bandwidth tokens)
        // stops the pump like a socket error. Left uncaught, it faults StartAsync before the other socket is closed.
        catch (ObjectDisposedException) { }
        finally
        {
            BufferLease.ByteArrayPool.Return(buffer);
        }

        return false;
    }

    private static void ShutdownSendSafe(Socket socket)
    {
        try
        {
            socket.Shutdown(SocketShutdown.Send);
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex)) { }
    }

    private static async ValueTask<int> SendAsync(
        Socket socket,
        ReadOnlyMemory<byte> buffer,
        CancellationToken cancellationToken)
    {
        int totalSent = 0;

        while (totalSent < buffer.Length)
        {
            int sent = await socket.SendAsync(
                buffer[totalSent..],
                SocketFlags.None,
                cancellationToken).ConfigureAwait(false);

            if (sent <= 0)
            {
                throw new SocketException((int)SocketError.ConnectionReset);
            }

            totalSent += sent;
        }

        return totalSent;
    }

    private static void CloseSocketSafe(Socket socket)
    {
        try
        {
            if (socket.Connected)
            {
                socket.Shutdown(SocketShutdown.Both);
            }
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex)) { }
        finally
        {
            try { socket.Close(); }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex)) { }
        }
    }

    // Waits until nothing else reads from the source any more, then pumps it. Gives up like a cancelled pump when the
    // tunnel ends first.
    private static async Task<bool> PumpWhenReadyAsync(
        Task sourceReady,
        Socket source,
        Socket destination,
        TokenBucket? bucket,
        long maxBytesPerSecond,
        int bufferSize,
        CancellationToken cancellationToken)
    {
        if (!sourceReady.IsCompletedSuccessfully)
        {
            try
            {
                await sourceReady.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
            {
                return false;
            }
        }

        return await PumpAsync(source, destination, bucket, maxBytesPerSecond, bufferSize, cancellationToken).ConfigureAwait(false);
    }
}
