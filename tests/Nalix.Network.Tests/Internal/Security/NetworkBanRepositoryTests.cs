// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using FluentAssertions;
using Nalix.Environment.IO;
using Nalix.Network.Internal.Security;
using Nalix.Network.Internal.Transport;
using Nalix.Network.Options;
using Nalix.Network.RateLimiting;
using Nalix.Network.Tests.TestSupport;
using Xunit;

namespace Nalix.Network.Tests.Internal.Security;

[Collection(TestCollections.NetworkConfig)]
public sealed class NetworkBanRepositoryTests
{
    [Fact]
    public void Ctor_WithEnabledStoreConfig_LoadsOptions()
    {
        using ConfigurationOptionsScope<ConnectionBanStoreOptions> storeScope = new();
        ConnectionBanStoreOptions storeConfig = storeScope.Options;
        storeConfig.Enabled = true;
        storeConfig.StoreFileName = $"bans_test_config_{Guid.NewGuid():N}.bin";

        NetworkBanRepository repo = new();

        repo.IsEnabled.Should().BeTrue();
        repo.AutoSaveInterval.Should().Be(storeConfig.AutoSaveInterval);
    }

    [Fact]
    public void Load_AfterSave_RestoresPersistedBans()
    {
        using ConfigurationOptionsScope<ConnectionBanStoreOptions> storeScope = new();
        ConnectionBanStoreOptions storeConfig = storeScope.Options;
        storeConfig.Enabled = true;
        storeConfig.StoreFileName = $"bans_test_temp_{Guid.NewGuid():N}.bin";
        storeConfig.MaxPersistedBans = 100;

        string path = Path.Combine(Directories.DataDirectory, storeConfig.StoreFileName);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        try
        {
            NetworkBanRepository repo = new();

            // Populate some banned IPs in a map
            ConcurrentDictionary<SocketEndpoint, ConnectionGuard.ConnectionLimitEntry> map = new();
            IPEndPoint ep1 = new(IPAddress.Parse("192.168.10.1"), 80);
            IPEndPoint ep2 = new(IPAddress.Parse("192.168.10.2"), 80);

            SocketEndpoint sep1 = SocketEndpoint.FromIpAddress(ep1.Address);
            SocketEndpoint sep2 = SocketEndpoint.FromIpAddress(ep2.Address);

            long futureTime = DateTime.UtcNow.AddMinutes(10).Ticks;

            ConnectionGuard.ConnectionLimitEntry entry1 = new()
            {
                BannedUntilTicks = futureTime,
                BanCount = 3,
                LastBanTimeTicks = DateTime.UtcNow.Ticks,
                LastSeenAtTicks = DateTime.UtcNow.Ticks
            };

            ConnectionGuard.ConnectionLimitEntry entry2 = new()
            {
                BannedUntilTicks = futureTime,
                BanCount = 1,
                LastBanTimeTicks = DateTime.UtcNow.Ticks,
                LastSeenAtTicks = DateTime.UtcNow.Ticks
            };

            map.TryAdd(sep1, entry1);
            map.TryAdd(sep2, entry2);

            // Mark dirty and Save
            repo.MarkDirty();
            repo.Save(map);

            File.Exists(path).Should().BeTrue();

            // Now read it back using a new map
            ConcurrentDictionary<SocketEndpoint, ConnectionGuard.ConnectionLimitEntry> loadedMap = new();
            repo.Load(loadedMap);

            loadedMap.Count.Should().Be(2);
            loadedMap.TryGetValue(sep1, out ConnectionGuard.ConnectionLimitEntry? loadedEntry1).Should().BeTrue();
            loadedEntry1!.BanCount.Should().Be(3);
            loadedEntry1.BannedUntilTicks.Should().Be(entry1.BannedUntilTicks);

            loadedMap.TryGetValue(sep2, out ConnectionGuard.ConnectionLimitEntry? loadedEntry2).Should().BeTrue();
            loadedEntry2!.BanCount.Should().Be(1);
            loadedEntry2.BannedUntilTicks.Should().Be(entry2.BannedUntilTicks);
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    /// <summary>
    /// A corrupted/truncated ban file (bad magic number) must not crash <see cref="NetworkBanRepository.Load"/>
    /// — it is renamed to a `.corrupt.*` sibling and the repository proceeds with an empty in-memory map,
    /// force-saving a fresh file in its place.
    /// </summary>
    [Fact]
    public void Load_WithCorruptedFile_RenamesFileAndDoesNotThrow()
    {
        using ConfigurationOptionsScope<ConnectionBanStoreOptions> storeScope = new();
        ConnectionBanStoreOptions storeConfig = storeScope.Options;
        storeConfig.Enabled = true;
        storeConfig.StoreFileName = $"bans_test_corrupt_{Guid.NewGuid():N}.bin";

        string path = Path.Combine(Directories.DataDirectory, storeConfig.StoreFileName);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        try
        {
            File.WriteAllBytes(path, [0x00, 0x01, 0x02, 0x03]); // garbage, too short for a valid header

            NetworkBanRepository repo = new();
            ConcurrentDictionary<SocketEndpoint, ConnectionGuard.ConnectionLimitEntry> map = new();

            Action load = () => repo.Load(map);
            load.Should().NotThrow("a corrupted ban file must be handled defensively, never crash startup");

            map.Should().BeEmpty("a corrupted file yields no recoverable ban records");

            bool anyCorruptSibling = Directory.GetFiles(Directories.DataDirectory, storeConfig.StoreFileName + ".corrupt.*").Length > 0;
            anyCorruptSibling.Should().BeTrue("the corrupted file must be renamed aside rather than silently deleted or left to be re-read as valid");
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
            foreach (string corrupt in Directory.GetFiles(Directories.DataDirectory, storeConfig.StoreFileName + ".corrupt.*"))
            {
                File.Delete(corrupt);
            }
        }
    }

    /// <summary>
    /// A ban record whose <c>BannedUntilTicks</c> is in the past and whose <c>BanCount</c> has fully
    /// decayed to zero must be dropped on load (not resurrected as a live ban).
    /// </summary>
    [Fact]
    public void Load_WhenExpiredBanFullyDecayed_DropsEntry()
    {
        using ConfigurationOptionsScope<ConnectionBanStoreOptions> storeScope = new();
        ConnectionBanStoreOptions storeConfig = storeScope.Options;
        storeConfig.Enabled = true;
        storeConfig.StoreFileName = $"bans_test_expired_{Guid.NewGuid():N}.bin";
        storeConfig.MaxPersistedBans = 100;
        storeConfig.BanCountDecayWindow = TimeSpan.FromHours(1);

        string path = Path.Combine(Directories.DataDirectory, storeConfig.StoreFileName);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        try
        {
            NetworkBanRepository repo = new();
            ConcurrentDictionary<SocketEndpoint, ConnectionGuard.ConnectionLimitEntry> map = new();

            IPEndPoint ep = new(IPAddress.Parse("10.0.0.50"), 80);
            SocketEndpoint sep = SocketEndpoint.FromIpAddress(ep.Address);

            // Ban expired 1 day ago, ban count 1, last ban 10 decay-windows ago -> fully decays to 0.
            ConnectionGuard.ConnectionLimitEntry entry = new()
            {
                BannedUntilTicks = DateTime.UtcNow.AddDays(-1).Ticks,
                BanCount = 1,
                LastBanTimeTicks = DateTime.UtcNow.AddHours(-10).Ticks,
                LastSeenAtTicks = DateTime.UtcNow.AddHours(-10).Ticks
            };
            map.TryAdd(sep, entry);

            repo.MarkDirty();
            repo.Save(map);
            File.Exists(path).Should().BeTrue();

            ConcurrentDictionary<SocketEndpoint, ConnectionGuard.ConnectionLimitEntry> loadedMap = new();
            repo.Load(loadedMap);

            loadedMap.Should().BeEmpty("an expired ban whose count has fully decayed must not be resurrected on load");
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void Load_WhenBanCountPartlyDecayed_AdvancesLastBanTimeByConsumedWindows()
    {
        using ConfigurationOptionsScope<ConnectionBanStoreOptions> storeScope = new();
        ConnectionBanStoreOptions storeConfig = storeScope.Options;
        storeConfig.Enabled = true;
        storeConfig.StoreFileName = $"bans_test_partial_decay_{Guid.NewGuid():N}.bin";
        storeConfig.MaxPersistedBans = 100;
        storeConfig.BanCountDecayWindow = TimeSpan.FromHours(1);

        string path = Path.Combine(Directories.DataDirectory, storeConfig.StoreFileName);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        try
        {
            NetworkBanRepository repo = new();
            ConcurrentDictionary<SocketEndpoint, ConnectionGuard.ConnectionLimitEntry> map = new();
            SocketEndpoint sep = SocketEndpoint.FromIpAddress(IPAddress.Parse("10.40.0.1"));

            // Three bans, the last one two and a half decay windows ago: two windows have been consumed.
            long lastBanTime = DateTime.UtcNow.AddMinutes(-150).Ticks;
            map.TryAdd(sep, new ConnectionGuard.ConnectionLimitEntry
            {
                BannedUntilTicks = DateTime.UtcNow.AddMinutes(-60).Ticks,
                BanCount = 3,
                LastBanTimeTicks = lastBanTime,
                LastSeenAtTicks = lastBanTime
            });

            repo.MarkDirty();
            repo.Save(map);
            File.Exists(path).Should().BeTrue();

            ConcurrentDictionary<SocketEndpoint, ConnectionGuard.ConnectionLimitEntry> loadedMap = new();
            repo.Load(loadedMap);

            loadedMap.TryGetValue(sep, out ConnectionGuard.ConnectionLimitEntry? loaded).Should().BeTrue();
            loaded!.BanCount.Should().Be(1);
            loaded.LastBanTimeTicks.Should().Be(
                lastBanTime + (2 * TimeSpan.FromHours(1).Ticks),
                "the two decayed windows must not be counted again by the connection guard after loading");
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void Load_WhenFileHoldsMoreBansThanMaxPersistedBans_LoadsUpToTheLimit()
    {
        using ConfigurationOptionsScope<ConnectionBanStoreOptions> storeScope = new();
        ConnectionBanStoreOptions storeConfig = storeScope.Options;
        storeConfig.Enabled = true;
        storeConfig.StoreFileName = $"bans_test_over_limit_{Guid.NewGuid():N}.bin";
        storeConfig.MaxPersistedBans = 10;

        string path = Path.Combine(Directories.DataDirectory, storeConfig.StoreFileName);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        try
        {
            NetworkBanRepository repo = new();
            ConcurrentDictionary<SocketEndpoint, ConnectionGuard.ConnectionLimitEntry> map = new();
            long futureTime = DateTime.UtcNow.AddMinutes(10).Ticks;
            for (int i = 1; i <= 15; i++)
            {
                SocketEndpoint sep = SocketEndpoint.FromIpAddress(IPAddress.Parse($"10.20.0.{i}"));
                map.TryAdd(sep, new ConnectionGuard.ConnectionLimitEntry
                {
                    BannedUntilTicks = futureTime,
                    BanCount = 1,
                    LastBanTimeTicks = DateTime.UtcNow.Ticks,
                    LastSeenAtTicks = DateTime.UtcNow.Ticks
                });
            }

            repo.MarkDirty();
            repo.Save(map);
            File.Exists(path).Should().BeTrue();

            ConcurrentDictionary<SocketEndpoint, ConnectionGuard.ConnectionLimitEntry> loadedMap = new();
            repo.Load(loadedMap);

            loadedMap.Count.Should().Be(10, "a ban file with more records than the load limit is valid and loads up to the limit");
            Directory.GetFiles(Directories.DataDirectory, storeConfig.StoreFileName + ".corrupt.*")
                .Should().BeEmpty("a ban file with more records than the load limit is not corrupt");
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
            foreach (string corrupt in Directory.GetFiles(Directories.DataDirectory, storeConfig.StoreFileName + ".corrupt.*"))
            {
                File.Delete(corrupt);
            }
        }
    }

    [Fact]
    public void Load_WhenRecordCountCannotFitInFile_TreatsFileAsCorrupt()
    {
        using ConfigurationOptionsScope<ConnectionBanStoreOptions> storeScope = new();
        ConnectionBanStoreOptions storeConfig = storeScope.Options;
        storeConfig.Enabled = true;
        storeConfig.StoreFileName = $"bans_test_bad_count_{Guid.NewGuid():N}.bin";
        storeConfig.MaxPersistedBans = 10;

        string path = Path.Combine(Directories.DataDirectory, storeConfig.StoreFileName);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        try
        {
            // Valid header (magic "NBAN", version 1) claiming 1000 records, followed by no record data.
            byte[] header = new byte[9];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(0, 4), 0x4E42414E);
            header[4] = 1;
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(5, 4), 1000);
            File.WriteAllBytes(path, header);

            NetworkBanRepository repo = new();
            ConcurrentDictionary<SocketEndpoint, ConnectionGuard.ConnectionLimitEntry> map = new();

            Action load = () => repo.Load(map);
            load.Should().NotThrow();

            map.Should().BeEmpty();
            Directory.GetFiles(Directories.DataDirectory, storeConfig.StoreFileName + ".corrupt.*")
                .Should().NotBeEmpty("a record count larger than the file can hold means the file is corrupt");
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
            foreach (string corrupt in Directory.GetFiles(Directories.DataDirectory, storeConfig.StoreFileName + ".corrupt.*"))
            {
                File.Delete(corrupt);
            }
        }
    }

    [Fact]
    public void Save_WhenNotDirtyAndNotForced_DoesNotWriteFile()
    {
        using ConfigurationOptionsScope<ConnectionBanStoreOptions> storeScope = new();
        ConnectionBanStoreOptions storeConfig = storeScope.Options;
        storeConfig.Enabled = true;
        storeConfig.StoreFileName = $"bans_test_dirty_{Guid.NewGuid():N}.bin";

        string path = Path.Combine(Directories.DataDirectory, storeConfig.StoreFileName);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        try
        {
            NetworkBanRepository repo = new();
            ConcurrentDictionary<SocketEndpoint, ConnectionGuard.ConnectionLimitEntry> map = new();
            IPEndPoint ep = new(IPAddress.Parse("1.2.3.4"), 80);
            SocketEndpoint sep = SocketEndpoint.FromIpAddress(ep.Address);

            ConnectionGuard.ConnectionLimitEntry entry = new()
            {
                BannedUntilTicks = DateTime.UtcNow.AddMinutes(5).Ticks,
                BanCount = 1
            };
            map.TryAdd(sep, entry);

            // Save without marking dirty and without forcing -> Should NOT save
            repo.Save(map, force: false);
            File.Exists(path).Should().BeFalse();

            // Save with force: true -> Should save
            repo.Save(map, force: true);
            File.Exists(path).Should().BeTrue();

            File.Delete(path);

            // Mark dirty -> Should save
            repo.MarkDirty();
            repo.Save(map, force: false);
            File.Exists(path).Should().BeTrue();
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void Save_AfterFailedSave_RetriesOnNextNonForcedSave()
    {
        using ConfigurationOptionsScope<ConnectionBanStoreOptions> storeScope = new();
        ConnectionBanStoreOptions storeConfig = storeScope.Options;
        storeConfig.Enabled = true;
        storeConfig.StoreFileName = $"bans_test_save_failure_{Guid.NewGuid():N}.bin";
        storeConfig.MaxPersistedBans = 100;

        string path = Path.Combine(Directories.DataDirectory, storeConfig.StoreFileName);

        try
        {
            NetworkBanRepository repo = new();
            ConcurrentDictionary<SocketEndpoint, ConnectionGuard.ConnectionLimitEntry> map = new();
            SocketEndpoint sep = SocketEndpoint.FromIpAddress(IPAddress.Parse("10.30.0.1"));
            map.TryAdd(sep, new ConnectionGuard.ConnectionLimitEntry
            {
                BannedUntilTicks = DateTime.UtcNow.AddMinutes(10).Ticks,
                BanCount = 2,
                LastBanTimeTicks = DateTime.UtcNow.Ticks,
                LastSeenAtTicks = DateTime.UtcNow.Ticks
            });

            // A directory at the target path makes the atomic move into place fail.
            _ = Directory.CreateDirectory(path);

            repo.MarkDirty();
            Action failingSave = () => repo.Save(map);
            failingSave.Should().NotThrow("a failed save must not crash the server");
            File.Exists(path).Should().BeFalse();

            // Remove the obstacle: the pending changes must still be saved by the next non-forced save.
            Directory.Delete(path, recursive: true);
            repo.Save(map);

            File.Exists(path).Should().BeTrue("a failed save must leave the repository dirty so the next save retries");

            ConcurrentDictionary<SocketEndpoint, ConnectionGuard.ConnectionLimitEntry> loadedMap = new();
            repo.Load(loadedMap);
            loadedMap.TryGetValue(sep, out ConnectionGuard.ConnectionLimitEntry? loaded).Should().BeTrue();
            loaded!.BanCount.Should().Be(2);
        }
        finally
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
            if (File.Exists(path))
            {
                File.Delete(path);
            }
            if (File.Exists(path + ".tmp"))
            {
                File.Delete(path + ".tmp");
            }
        }
    }

    [Fact]
    public void Save_WhenLastBanIsLiftedAfterEarlierSave_DoesNotRestoreBanOnLoad()
    {
        using ConfigurationOptionsScope<ConnectionBanStoreOptions> storeScope = new();
        ConnectionBanStoreOptions storeConfig = storeScope.Options;
        storeConfig.Enabled = true;
        storeConfig.StoreFileName = $"bans_test_lifted_{Guid.NewGuid():N}.bin";
        storeConfig.MaxPersistedBans = 100;

        string path = Path.Combine(Directories.DataDirectory, storeConfig.StoreFileName);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        try
        {
            NetworkBanRepository repo = new();
            ConcurrentDictionary<SocketEndpoint, ConnectionGuard.ConnectionLimitEntry> map = new();
            SocketEndpoint sep = SocketEndpoint.FromIpAddress(IPAddress.Parse("10.30.0.1"));
            ConnectionGuard.ConnectionLimitEntry entry = new()
            {
                BannedUntilTicks = DateTime.UtcNow.AddHours(24).Ticks,
                LastBanTimeTicks = DateTime.UtcNow.Ticks,
                LastSeenAtTicks = DateTime.UtcNow.Ticks
            };
            map.TryAdd(sep, entry);

            repo.MarkDirty();
            repo.Save(map);
            File.Exists(path).Should().BeTrue();

            // Lift the only ban while it is still within its duration, then persist the change.
            entry.BannedUntilTicks = DateTime.UtcNow.AddMinutes(-1).Ticks;
            repo.MarkDirty();
            repo.Save(map);

            ConcurrentDictionary<SocketEndpoint, ConnectionGuard.ConnectionLimitEntry> loadedMap = new();
            new NetworkBanRepository().Load(loadedMap);

            loadedMap.Should().BeEmpty("a ban lifted and saved must not come back from the earlier ban file");
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }
}
