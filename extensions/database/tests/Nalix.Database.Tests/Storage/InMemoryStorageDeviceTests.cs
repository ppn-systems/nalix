// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Storage;

namespace Nalix.Database.Tests.Storage;

public sealed class InMemoryStorageDeviceTests
{
    [Fact]
    public void OpenFile_WhenPathIsWhitespace_ThrowsArgumentException()
    {
        using InMemoryStorageDevice device = new();

        _ = Assert.Throws<ArgumentException>(() =>
        {
            using IStorageFile _ = device.OpenFile("   ", writable: true);
        });
    }

    [Fact]
    public void Dispose_AfterWritingFile_ClearsSimulatedFiles()
    {
        InMemoryStorageDevice device = new();
        using (IStorageFile file = device.OpenFile("wal_0.seg", writable: true, truncate: true))
        {
            file.WriteAt(0L, "data"u8);
        }

        Assert.Single(device.ListFiles());
        device.Dispose();

        Assert.Empty(device.ListFiles());
        _ = Assert.Throws<FileNotFoundException>(() => _ = device.OpenFile("wal_0.seg", writable: false));
    }
}
