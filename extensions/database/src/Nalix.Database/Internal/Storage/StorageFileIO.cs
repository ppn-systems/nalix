// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Storage;
using Nalix.Environment.Memory;

namespace Nalix.Database.Internal.Storage;

/// <summary>
/// Shared positional read helpers for <see cref="IStorageFile"/> used by WAL, encryption, and recovery code.
/// </summary>
internal static class StorageFileIO
{
    private const int ScanChunkSize = 4096;

    /// <summary>
    /// Deletes a file that is not needed any more, when nothing depends on it being gone. On Windows another program, such as
    /// a virus scanner, can hold it for a while. Whoever calls this must try again later.
    /// </summary>
    /// <returns><see langword="true"/> when the file is gone.</returns>
    public static bool TryDeleteFile(IStorageDevice device, string fileName)
    {
        try
        {
            device.DeleteFile(fileName);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads exactly <paramref name="destination"/>.Length bytes starting at <paramref name="offset"/>.
    /// </summary>
    /// <returns><see langword="true"/> when the full span was filled; <see langword="false"/> on a short read.</returns>
    public static bool TryReadExactly(IStorageFile file, long offset, Span<byte> destination)
    {
        int totalRead = 0;
        while (totalRead < destination.Length)
        {
            int read = file.ReadAt(offset + totalRead, destination[totalRead..]);
            if (read == 0)
            {
                return false;
            }

            totalRead += read;
        }

        return true;
    }

    /// <summary>
    /// Finds the first occurrence of <paramref name="pattern"/> that starts at or after <paramref name="start"/>
    /// and lies completely before <paramref name="end"/>.
    /// </summary>
    /// <returns>The offset of the occurrence, or <c>-1</c> when there is none.</returns>
    public static long IndexOf(IStorageFile file, long start, long end, ReadOnlySpan<byte> pattern)
    {
        byte[] window = BufferLease.ByteArrayPool.Rent(ScanChunkSize);
        try
        {
            long cursor = start;
            while (end - cursor >= pattern.Length)
            {
                int length = (int)Math.Min(ScanChunkSize, end - cursor);
                if (!TryReadExactly(file, cursor, window.AsSpan(0, length)))
                {
                    return -1L;
                }

                int found = window.AsSpan(0, length).IndexOf(pattern);
                if (found >= 0)
                {
                    return cursor + found;
                }

                cursor += length - pattern.Length + 1;
            }

            return -1L;
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(window);
        }
    }

    /// <summary>
    /// Determines whether every byte of <paramref name="file"/> is zero (an empty file counts as all-zero).
    /// </summary>
    public static bool IsAllZero(IStorageFile file)
    {
        long total = file.Length;
        if (total == 0L)
        {
            return true;
        }

        byte[] buf = BufferLease.ByteArrayPool.Rent(ScanChunkSize);
        try
        {
            long offset = 0L;
            while (offset < total)
            {
                int toRead = (int)Math.Min(ScanChunkSize, total - offset);
                int read = file.ReadAt(offset, buf.AsSpan(0, toRead));
                if (read == 0)
                {
                    break;
                }

                if (buf.AsSpan(0, read).IndexOfAnyExcept((byte)0) >= 0)
                {
                    return false;
                }

                offset += read;
            }

            return true;
        }
        finally
        {
            BufferLease.ByteArrayPool.Return(buf);
        }
    }
}
