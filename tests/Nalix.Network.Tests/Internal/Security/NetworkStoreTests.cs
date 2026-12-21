// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using FluentAssertions;
using Nalix.Network.Internal.Security;
using Xunit;

namespace Nalix.Network.Tests.Internal.Security;

public sealed class NetworkStoreTests
{
    [Fact]
    public void Load_WhenGeneratedExampleLinesAreUncommented_LoadsEveryExample()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_networkstore_test_{Guid.NewGuid():N}");
        string path = Path.Combine(dir, "list.txt");

        try
        {
            NetworkStore.Save(path, Array.Empty<IPNetwork>(), "Test List");

            // Uncomment the header's own example entries ("#    10.0.0.0/8          # Matches ..."),
            // keeping their trailing comments, as an operator editing the generated file would.
            string[] lines = File.ReadAllLines(path)
                .Select(static line => line.StartsWith("#    ", StringComparison.Ordinal) ? line[1..] : line)
                .ToArray();
            File.WriteAllLines(path, lines);

            List<IPNetwork> loaded = NetworkStore.Load(path, maxRecords: 100);

            loaded.Should().Equal(
                IPNetwork.Parse("192.168.1.15/32"),
                IPNetwork.Parse("192.168.1.0/24"),
                IPNetwork.Parse("172.16.0.0/16"),
                IPNetwork.Parse("10.0.0.0/8"),
                IPNetwork.Parse("2001:db8::1/128"),
                IPNetwork.Parse("2001:db8::/32"));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public void Load_WhenIPv4EntryIsNotFourDecimalOctets_SkipsItInsteadOfReadingItAsOctal()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_networkstore_test_{Guid.NewGuid():N}");
        string path = Path.Combine(dir, "list.txt");
        Directory.CreateDirectory(dir);

        try
        {
            File.WriteAllLines(path, ["192.168.001.010", "010.0.0.0/8", "127.1", "0x7f.0.0.1", "203.0.113.0/24", "10.0.0.1"]);

            List<IPNetwork> loaded = NetworkStore.Load(path, maxRecords: 100);

            // IPAddress.TryParse reads these as 192.168.1.8, 8.0.0.0/8, 127.0.0.1 and 127.0.0.1: unrelated addresses.
            loaded.Should().Equal(
                IPNetwork.Parse("203.0.113.0/24"),
                IPNetwork.Parse("10.0.0.1/32"));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
