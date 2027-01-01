// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Internal.Storage;
using Nalix.Database.Storage;

namespace Nalix.Database.Tests.Storage;

public sealed class FileNameDurabilityTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("nalix-names-").FullName;
    private readonly List<string> _syncedNames = [];
    private bool _failSync;

    [Fact]
    public void MoveFile_Succeeded_SyncsTheDirectoryAfterTheRename()
    {
        using FileSystemStorageDevice device = this.CreateDevice();
        Write(device, "a.tmp", flush: false);

        device.MoveFile("a.tmp", "a.dat", overwrite: true);

        Assert.Equal(["a.dat"], _syncedNames);
    }

    [Fact]
    public void DeleteFile_MovedNameNotDurable_KeepsTheFileUntilTheSyncSucceeds()
    {
        using FileSystemStorageDevice device = this.CreateDevice();
        Write(device, "old.dat", flush: false);
        Write(device, "new.tmp", flush: false);
        _failSync = true;
        device.MoveFile("new.tmp", "new.dat", overwrite: true);

        _ = Assert.Throws<IOException>(() => device.DeleteFile("old.dat"));
        Assert.True(device.FileExists("old.dat"));

        _failSync = false;
        device.DeleteFile("old.dat");
        Assert.False(device.FileExists("old.dat"));
        Assert.Equal(["new.dat,old.dat"], _syncedNames);
    }

    [Fact]
    public void Flush_NewFile_SyncsItsNameOnce()
    {
        using FileSystemStorageDevice device = this.CreateDevice();
        using (IStorageFile file = device.OpenFile("a.seg", writable: true))
        {
            file.WriteAt(0L, [1]);
            file.Flush(flushToDisk: false);
            Assert.Empty(_syncedNames);
            file.Flush(flushToDisk: true);
            file.Flush(flushToDisk: true);
        }

        Write(device, "a.seg", flush: true);
        Assert.Equal(["a.seg"], _syncedNames);
    }

    [Fact]
    public void DirectorySync_ExistingOrMissingDirectory_DoesNotThrow()
    {
        DirectorySync.Flush(_root);
        DirectorySync.Flush(Path.Combine(_root, "missing"));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static void Write(FileSystemStorageDevice device, string name, bool flush)
    {
        using IStorageFile file = device.OpenFile(name, writable: true);
        file.WriteAt(0L, [1, 2, 3]);
        file.Flush(flush);
    }

    private FileSystemStorageDevice CreateDevice()
        => new(_root, restrictFilePermissions: false, path =>
        {
            Assert.Equal(_root, path);
            if (_failSync)
            {
                throw new IOException("Simulated directory flush failure.");
            }

            _syncedNames.Add(string.Join(',', Directory.GetFiles(path).Select(Path.GetFileName).Order(StringComparer.Ordinal)));
        });
}
