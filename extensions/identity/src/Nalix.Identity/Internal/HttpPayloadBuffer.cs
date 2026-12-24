// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers;
using System.Security.Cryptography;

namespace Nalix.Identity.Internal;

internal readonly struct PooledPayload : IDisposable
{
    private readonly byte[]? _buffer;
    private readonly bool _zeroOnDispose;

    public PooledPayload(byte[]? buffer, int length, bool zeroOnDispose)
    {
        _buffer = buffer;
        this.Length = length;
        _zeroOnDispose = zeroOnDispose;
    }

    public int Length { get; }

    public bool IsValid => _buffer is not null;

    public ReadOnlySpan<byte> Span => _buffer is null ? ReadOnlySpan<byte>.Empty : _buffer.AsSpan(0, this.Length);

    public void Dispose()
    {
        if (_buffer is null)
        {
            return;
        }

        if (_zeroOnDispose && this.Length > 0)
        {
            CryptographicOperations.ZeroMemory(_buffer.AsSpan(0, this.Length));
        }

        ArrayPool<byte>.Shared.Return(_buffer);
    }
}

internal static class HttpPayloadBuffer
{
    public static async ValueTask<PooledPayload> ReadBoundedAsync(
        HttpContent content,
        int maxBytes,
        bool zeroOnDispose,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);

        if (content.Headers.ContentLength is long contentLength && contentLength > maxBytes)
        {
            return default;
        }

        int initialCapacity = content.Headers.ContentLength is long cl && cl > 0
            ? Math.Min((int)cl, maxBytes)
            : Math.Min(4096, maxBytes);

        byte[] buffer = ArrayPool<byte>.Shared.Rent(initialCapacity);
        int totalRead = 0;

        try
        {
            Stream stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using (stream.ConfigureAwait(false))
            {
                while (true)
                {
                    if (totalRead == buffer.Length)
                    {
                        if (buffer.Length >= maxBytes)
                        {
                            // Probe one more byte to detect payloads exceeding maxBytes without allocating above maxBytes.
                            byte[] probe = new byte[1];
                            int extra = await stream.ReadAsync(probe, cancellationToken).ConfigureAwait(false);
                            if (extra > 0)
                            {
                                SCRUB_AND_RETURN(buffer, totalRead, zeroOnDispose);
                                buffer = null!;
                                return default;
                            }

                            break;
                        }

                        int nextSize = Math.Min(buffer.Length * 2, maxBytes);
                        byte[] grown = ArrayPool<byte>.Shared.Rent(nextSize);
                        buffer.AsSpan(0, totalRead).CopyTo(grown);
                        SCRUB_AND_RETURN(buffer, totalRead, zeroOnDispose);
                        buffer = grown;
                    }

                    int bytesToRead = Math.Min(buffer.Length - totalRead, maxBytes - totalRead);
                    int read = await stream.ReadAsync(buffer.AsMemory(totalRead, bytesToRead), cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    totalRead += read;
                }
            }

            byte[] completed = buffer;
            buffer = null!;
            return new PooledPayload(completed, totalRead, zeroOnDispose);
        }
        finally
        {
            if (buffer is not null)
            {
                SCRUB_AND_RETURN(buffer, totalRead, zeroOnDispose);
            }
        }
    }

    private static void SCRUB_AND_RETURN(byte[] buffer, int length, bool zeroOnDispose)
    {
        if (zeroOnDispose && length > 0)
        {
            CryptographicOperations.ZeroMemory(buffer.AsSpan(0, length));
        }

        ArrayPool<byte>.Shared.Return(buffer);
    }
}
