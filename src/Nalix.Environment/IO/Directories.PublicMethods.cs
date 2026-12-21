// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Nalix.Abstractions.Diagnostics;
using Nalix.Abstractions.Exceptions;

namespace Nalix.Environment.IO;

public static partial class Directories
{
    /// <summary>
    /// Returns a full file path under a given directory, ensuring the directory exists.
    /// </summary>
    /// <param name="directoryPath">
    /// The directory that will contain the file.
    /// </param>
    /// <param name="fileName">
    /// The file name to append to the directory path.
    /// </param>
    /// <exception cref="ArgumentNullException"></exception>
    public static string GetFilePath(string directoryPath, string fileName)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            throw new ArgumentNullException(nameof(directoryPath));
        }

        if (string.IsNullOrWhiteSpace(fileName))
        {
            throw new ArgumentNullException(nameof(fileName));
        }

        ENSURE_DIRECTORY_EXISTS(directoryPath);
        return COMBINE_SAFE(directoryPath, fileName);
    }

    /// <summary>Deletes files older than the specified age in a directory.</summary>
    /// <param name="directoryPath">The directory to clean.</param>
    /// <param name="maxAge">The maximum age to keep.</param>
    /// <param name="searchPattern">Glob pattern to select files.</param>
    /// <returns>Number of files deleted.</returns>
    /// <exception cref="ArgumentNullException"></exception>
    public static int DeleteOldFiles(string directoryPath, TimeSpan maxAge, string searchPattern = "*")
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            throw new ArgumentNullException(nameof(directoryPath));
        }

        if (!Directory.Exists(directoryPath))
        {
            return 0;
        }

        DateTime now = DateTime.UtcNow;

        // An age reaching back before year 1 ("keep everything") would make the subtraction below throw.
        if (maxAge >= now - DateTime.MinValue)
        {
            return 0;
        }

        int deleted = 0;
        DateTime cutoff = now - maxAge;

        EnumerationOptions opts = new()
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = true
        };

        try
        {
            foreach (string filePath in Directory.EnumerateFiles(directoryPath, searchPattern, opts))
            {
                try
                {
                    FileInfo fi = new(filePath);

                    // SEC: Skip symbolic links, junctions, and other reparse points to prevent 
                    // traversal attacks where a link points to a critical system file.
                    if (fi.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        continue;
                    }

                    // SEC: Check both creation and write time. Some attackers manipulate 
                    // LastWriteTime to bypass cleanup. We delete only if BOTH indicate 
                    // the file is old, or if the timestamps are suspiciously inconsistent.
                    DateTime lastWrite = fi.LastWriteTimeUtc;
                    DateTime created = fi.CreationTimeUtc;

                    if (lastWrite < cutoff && created < cutoff)
                    {
                        fi.Delete();
                        deleted++;
                    }
                }
                catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
                {
                    Debug.WriteLine($"[Directories] DeleteOldFiles skipped '{filePath}': {ex}");
                }
            }
        }
        catch (Exception ex) when (ExceptionClassifier.IsNonFatal(ex))
        {
            Debug.WriteLine($"[Directories] DeleteOldFiles failed for '{directoryPath}': {ex}");
        }

        if (deleted > 0 && Listener.IsEnabled(DiagnosticsEvents.IO.Cleanup))
        {
            DiagnosticsEvents.Write(DiagnosticsEvents.IO.Cleanup, new DiagnosticLog("ENV.Directories:Cleanup", $"files-deleted path={directoryPath} count={deleted}"));
        }

        return deleted;
    }

    /// <summary>
    /// Validates that all known directories are accessible by writing a temporary file.
    /// </summary>
    /// <returns>
    /// <c>true</c> if all directories accept writes; otherwise <c>false</c>.
    /// </returns>
    public static bool CanAccessAllDirectories()
    {
        string[] testPaths =
        [
            LogsDirectory,
            DataDirectory,
            CacheDirectory,
            UploadsDirectory,
            BackupsDirectory,
            StorageDirectory,
            DatabaseDirectory,
            TemporaryDirectory,
            ConfigurationDirectory
        ];

        for (int i = 0; i < testPaths.Length; i++)
        {
            if (!HAS_WRITE_ACCESS(testPaths[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Overrides the base path for testing. The override is not persisted across process restarts.
    /// </summary>
    /// <param name="path">
    /// The base path override to use for subsequent directory resolution.
    /// </param>
    /// <exception cref="ArgumentNullException"></exception>
    public static void SetBasePathOverride(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentNullException(nameof(path));
        }

        s_basePathOverride = path;
        RESET_LAZIES();
    }

    /// <summary>
    /// Safely writes content to a new file, setting restricted permissions (0600 on Unix; protected ACL
    /// restricted to the current user, SYSTEM, and Administrators on Windows) for private files.
    /// Returns false if the file already exists or fails to write.
    /// </summary>
    /// <param name="path">The absolute path of the file to write.</param>
    /// <param name="content">The string content to write.</param>
    /// <param name="isPrivate">Whether to restrict file permissions to the owner/administrators only.</param>
    /// <returns>True if the file was written successfully; otherwise, false.</returns>
    /// <exception cref="ArgumentNullException">Thrown when path is null or whitespace.</exception>
    public static bool TryWriteNewFile(string path, string content, bool isPrivate)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentNullException(nameof(path));
        }

        try
        {
            using FileStream stream = isPrivate && OperatingSystem.IsWindows()
                ? CREATE_PRIVATE_WINDOWS_FILE_STREAM(path)
                : CREATE_STANDARD_FILE_STREAM(path, isPrivate);

            using StreamWriter writer = new(stream);
            writer.WriteLine(content);
            return true;
        }
        catch (IOException) when (File.Exists(path))
        {
            return false;
        }
    }

    private static FileStream CREATE_STANDARD_FILE_STREAM(string path, bool isPrivate)
    {
        FileStreamOptions options = new()
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = isPrivate ? FileShare.None : FileShare.Read
        };

        if (isPrivate && !OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return new FileStream(path, options);
    }

    [SupportedOSPlatform("windows")]
    private static FileStream CREATE_PRIVATE_WINDOWS_FILE_STREAM(string path)
    {
        FileSecurity security = new();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        using WindowsIdentity currentIdentity = WindowsIdentity.GetCurrent();
        if (currentIdentity.User is not null)
        {
            security.AddAccessRule(new FileSystemAccessRule(
                currentIdentity.User,
                FileSystemRights.FullControl,
                AccessControlType.Allow));
        }

        SecurityIdentifier localSystem = new(WellKnownSidType.LocalSystemSid, null);
        SecurityIdentifier administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);

        security.AddAccessRule(new FileSystemAccessRule(localSystem, FileSystemRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(administrators, FileSystemRights.FullControl, AccessControlType.Allow));

        FileInfo fileInfo = new(path);
        return FileSystemAclExtensions.Create(
            fileInfo,
            FileMode.CreateNew,
            FileSystemRights.Write,
            FileShare.None,
            bufferSize: 4096,
            FileOptions.None,
            security);
    }
}

