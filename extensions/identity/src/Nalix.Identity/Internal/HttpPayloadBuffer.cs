// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Codec.Security.Primitives;
using Nalix.Environment.Memory;

namespace Nalix.Identity.Internal;

internal static class HttpPayloadBuffer
{
    public static async ValueTask<BufferLease?> ReadBoundedAsync(
        HttpContent content,
        int maxBytes,
        bool zeroOnDispose,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(content);

        if (content.Headers.ContentLength is long contentLength && contentLength > maxBytes)
        {
            return null;
        }

        int cap = maxBytes + 1;
        int initialCapacity = content.Headers.ContentLength is long cl && cl > 0
            ? Math.Min((int)cl, cap)
            : Math.Min(4096, cap);

        byte[] buffer = BufferLease.ByteArrayPool.Rent(initialCapacity);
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
                        int nextSize = Math.Min(buffer.Length * 2, cap);
                        byte[] grown = BufferLease.ByteArrayPool.Rent(nextSize);
                        buffer.AsSpan(0, totalRead).CopyTo(grown);
                        SCRUB_AND_RETURN(buffer, totalRead, zeroOnDispose);
                        buffer = grown;
                    }

                    int bytesToRead = buffer.Length - totalRead;
                    int read = await stream.ReadAsync(buffer.AsMemory(totalRead, bytesToRead), cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    totalRead += read;
                    if (totalRead > maxBytes)
                    {
                        SCRUB_AND_RETURN(buffer, totalRead, zeroOnDispose);
                        buffer = null!;
                        return null;
                    }
                }
            }

            byte[] completed = buffer;
            buffer = null!;
            return BufferLease.FromRented(completed, totalRead, zeroOnDispose);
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
            MemorySecurity.ZeroMemory(buffer.AsSpan(0, length));
        }

        BufferLease.ByteArrayPool.Return(buffer);
    }
}
