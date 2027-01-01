// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Runtime.InteropServices;

namespace Nalix.Database.Internal.Storage;

/// <summary>
/// Makes the file names of a directory durable. On Unix the flush of a file covers its content, but not its name, and .NET has
/// no call for a directory. On Windows nothing is done, because NTFS journals names itself.
/// </summary>
internal static partial class DirectorySync
{
    private const int ReadOnly = 0;
    private const int InterruptedError = 4;
    private const int InputOutputError = 5;
    private const int NoSpaceError = 28;

    /// <summary>
    /// Flushes the directory at <paramref name="path"/>.
    /// </summary>
    /// <exception cref="IOException">
    /// The device failed. A directory that cannot be opened, or a file system that does not support the call, is ignored.
    /// </exception>
    public static void Flush(string path)
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsBrowser() || OperatingSystem.IsWasi())
        {
            return;
        }

        int descriptor = Open(path, ReadOnly);
        if (descriptor < 0)
        {
            return;
        }

        try
        {
            while (Fsync(descriptor) != 0)
            {
                int error = Marshal.GetLastPInvokeError();
                if (error == InterruptedError)
                {
                    continue;
                }

                if (error is InputOutputError or NoSpaceError)
                {
                    throw new IOException($"The directory '{path}' could not be flushed to disk (error {error}).");
                }

                return;
            }
        }
        finally
        {
            _ = Close(descriptor);
        }
    }

    [LibraryImport("libc", EntryPoint = "open", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int Open(string path, int flags);

    [LibraryImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static partial int Fsync(int descriptor);

    [LibraryImport("libc", EntryPoint = "close")]
    private static partial int Close(int descriptor);
}
