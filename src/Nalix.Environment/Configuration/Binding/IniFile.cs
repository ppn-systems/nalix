// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using Nalix.Abstractions.Exceptions;

namespace Nalix.Environment.Configuration.Binding;

/// <summary>
/// One INI file on disk: reads it, replaces it atomically, and reports when it last changed. Holds no parsed state and
/// takes no locks; <see cref="IniConfig"/> serializes the calls.
/// </summary>
/// <param name="path">The absolute path of the file.</param>
internal sealed class IniFile(string path)
{
    // Standard buffer sizes
    private const int DefaultBufferSize = 4096;

    private readonly string _path = path;

    /// <summary>Gets the absolute path of the file.</summary>
    internal string FilePath => _path;

    /// <summary>Gets a value indicating whether the file exists.</summary>
    internal bool Exists => File.Exists(_path);

    /// <summary>Gets the time the file was last written, in UTC.</summary>
    internal DateTime LastWriteTimeUtc => File.GetLastWriteTimeUtc(_path);

    /// <summary>
    /// Reads and parses the file.
    /// </summary>
    /// <param name="lastWriteTimeUtc">The file's last write time, for change detection.</param>
    /// <returns>The parsed content.</returns>
    /// <exception cref="IOException">Thrown when the file cannot be read or parsed.</exception>
    /// <exception cref="UnauthorizedAccessException">Thrown when file access is denied.</exception>
    internal IniDocument Read(out DateTime lastWriteTimeUtc)
    {
        try
        {
            // Use a buffered reader for better performance
            using StreamReader reader = new(
                _path, Encoding.UTF8, true, DefaultBufferSize);

            IniDocument document = IniFormat.Read(reader);
            lastWriteTimeUtc = File.GetLastWriteTimeUtc(_path);
            return document;
        }
        catch (FileNotFoundException ex)
        {
            throw new IOException($"Configuration file not found: {_path}", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new UnauthorizedAccessException($"Access denied to configuration file: {_path}", ex);
        }
        catch (IOException)
        {
            // Re-throw IO exceptions as-is
            throw;
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            throw new IOException($"Error reading configuration file: {_path}", ex);
        }
    }

    /// <summary>
    /// Writes the content to a temporary file and swaps it in, so a failed write never leaves a damaged file behind.
    /// </summary>
    /// <param name="sections">The key-value pairs of each section.</param>
    /// <param name="comments">The comments; see <see cref="IniFormat.Write"/>.</param>
    /// <returns>The file's last write time in UTC after the write.</returns>
    /// <exception cref="IOException">Thrown when file writing fails.</exception>
    /// <exception cref="UnauthorizedAccessException">Thrown when file access is denied.</exception>
    internal DateTime Write(Dictionary<string, Dictionary<string, string>> sections, Dictionary<string, string> comments)
    {
        string? tempFileName = null;
        bool committed = false;

        try
        {
            // Ensure directory exists with validation
            string? directory = Path.GetDirectoryName(_path);
            if (string.IsNullOrWhiteSpace(directory))
            {
                throw new InvalidOperationException(
                    "Cannot write configuration file: invalid directory path.");
            }

            if (!Directory.Exists(directory))
            {
                try
                {
                    _ = Directory.CreateDirectory(directory);
                }
                catch (UnauthorizedAccessException ex)
                {
                    throw new UnauthorizedAccessException(
                        $"Access denied when creating directory: {directory}", ex);
                }
            }

            // Write to a temporary file first to prevent corruption.
            // Use a unique name to avoid collisions between multiple processes
            // attempting to write to the same logical configuration file.
            tempFileName = $"{_path}.{Guid.NewGuid():N}.tmp";

            using (StreamWriter writer = new(
                tempFileName, false, Encoding.UTF8, DefaultBufferSize))
            {
                IniFormat.Write(writer, sections, comments);

                // Ensure all data is written to disk
                writer.Flush();
            }

            // Atomic file replacement with retry for cross-process synchronization
            int retries = 5;
            int delayMs = 15;
            while (true)
            {
                try
                {
                    if (File.Exists(_path))
                    {
                        try
                        {
                            File.Replace(tempFileName, _path, null);
                        }
                        catch (FileNotFoundException)
                        {
                            // Race condition: destination file was deleted between File.Exists and File.Replace.
                            // Fall back to Move.
                            File.Move(tempFileName, _path);
                        }
                    }
                    else
                    {
                        File.Move(tempFileName, _path);
                    }
                    break;
                }
                catch (IOException) when (retries > 0)
                {
                    retries--;
                    Thread.Sleep(delayMs);
                    delayMs *= 2;
                }
            }

            DateTime lastWriteTime = File.GetLastWriteTimeUtc(_path);
            committed = true;
            return lastWriteTime;
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new UnauthorizedAccessException($"Access denied when writing configuration file: {_path}", ex);
        }
        catch (PathTooLongException ex)
        {
            throw new IOException($"Configuration file path is too long: {_path}", ex);
        }
        catch (IOException ex) when (ex is not IOException { InnerException: not null })
        {
            throw new IOException($"I/O error writing configuration file: {_path}", ex);
        }
        finally
        {
            // Clean up temp file only if write was not successfully committed
            if (!committed && tempFileName != null && File.Exists(tempFileName))
            {
                try
                {
                    File.Delete(tempFileName);
                }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                {
                    // Ignore cleanup errors
                }
            }
        }
    }
}
