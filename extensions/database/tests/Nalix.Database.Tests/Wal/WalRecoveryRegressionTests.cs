// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Buffers.Binary;
using Nalix.Abstractions.Primitives;
using Nalix.Database.Abstractions.Exceptions;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Storage;
using Nalix.Database.Tests.TestSupport;

namespace Nalix.Database.Tests.Wal;

/// <summary>
/// Regression tests for WAL and snapshot recovery (#1216, #1217, #1219).
/// </summary>
public sealed class WalRecoveryRegressionTests
{
    private const string NewSegmentName = "wal_00000000000000000006.seg";

    private static Bytes32 CreateKey()
    {
        Span<byte> raw = stackalloc byte[Bytes32.Size];
        for (int i = 0; i < raw.Length; i++)
        {
            raw[i] = unchecked((byte)(0x42 + (i * 17) + 1));
        }

        return new Bytes32(raw);
    }

    private static DatabaseDataSourceBuilder CreateBuilder(string dir, bool encrypted, long segmentBytes, int schemaVersion)
    {
        DatabaseDataSourceBuilder builder = new DatabaseDataSourceBuilder()
            .UseDirectory(dir)
            .UseSchemaVersion(schemaVersion);

        if (segmentBytes > 0L)
        {
            _ = builder.Configure(o => o.MaxWalSegmentBytes = segmentBytes);
        }

        if (encrypted)
        {
            _ = builder.UseEncryption(CreateKey());
        }

        return builder;
    }

    private static DatabaseDataSource Open(string dir, bool encrypted, long segmentBytes = 4096L, int schemaVersion = 0)
        => CreateBuilder(dir, encrypted, segmentBytes, schemaVersion)
            .RegisterTable<IssueMsg>()
            .RegisterTable<IssueCold>()
            .RegisterTable<IssueExtra>()
            .Build();

    private static void Insert(DatabaseDataSource db, ulong id, int bodyLength)
    {
        _ = db.ExecuteTransaction(id, (tx, key) =>
        {
            _ = tx.Insert(new IssueMsg { Id = key, Body = new string('x', bodyLength) });
        });
    }

    private static int CountRows(string dir, bool encrypted, long segmentBytes = 4096L, int schemaVersion = 0)
    {
        using DatabaseDataSource db = Open(dir, encrypted, segmentBytes, schemaVersion);
        int count = 0;
        db.Read(snap => count = snap.Count<ulong, IssueMsg>());
        return count;
    }

    private static string CopyDirectory(string source, string destination)
    {
        _ = Directory.CreateDirectory(destination);
        foreach (string file in Directory.GetFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }

        return destination;
    }

    private static string FirstSegment(string dir) => Directory.GetFiles(dir, "wal_*.seg").Order().First();

    private sealed class TailFixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "nalix_walrecovery_" + Guid.NewGuid().ToString("N"));

        public TailFixture(bool encrypted, int schemaVersionOfNewSegment = 0)
        {
            this.Encrypted = encrypted;

            // Five commits in segment 1.
            this.Five = Path.Combine(_root, "five");
            using (DatabaseDataSource db = Open(this.Five, encrypted))
            {
                for (ulong i = 1UL; i <= 5UL; i++)
                {
                    Insert(db, i, 20);
                }
            }

            this.OldSegment = Path.GetFileName(FirstSegment(this.Five));

            // Commit 6 does not fit into segment 1, so the engine creates segment 2. Keep only its preamble:
            // these are exactly the bytes written and flushed before the commit itself is written.
            string roll = CopyDirectory(this.Five, Path.Combine(_root, "roll"));
            using (DatabaseDataSource db = Open(roll, encrypted, schemaVersion: schemaVersionOfNewSegment))
            {
                Insert(db, 6UL, 5000);
            }

            string newSegmentPath = Path.Combine(roll, NewSegmentName);
            this.RolledSegment = File.ReadAllBytes(newSegmentPath);
            this.Preamble = encrypted
                ? this.RolledSegment[..EncryptedPreambleEnd(this.RolledSegment)]
                : this.RolledSegment[..(16 + 12 + BinaryPrimitives.ReadInt32LittleEndian(this.RolledSegment.AsSpan(16)))];
        }

        public bool Encrypted { get; }

        public string Five { get; }

        public string OldSegment { get; }

        public byte[] RolledSegment { get; }

        public byte[] Preamble { get; }

        public string Copy(string name) => CopyDirectory(this.Five, Path.Combine(_root, name));

        public void Dispose()
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }

        private static int EncryptedPreambleEnd(byte[] segment)
        {
            // Two copies of the 96-byte file header, then one sealed record per write: the preamble is the first record.
            int next = segment.AsSpan(192 + 4).IndexOf("NLXR"u8);
            Assert.True(next >= 0);
            return 192 + 4 + next;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_DamagedSegmentKeptOnlyForOlderSnapshot_OpensWithAllRows(bool encrypted)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_issue1216_{encrypted}_{Guid.NewGuid():N}");
        try
        {
            using (DatabaseDataSource db = Open(dir, encrypted, segmentBytes: 0L))
            {
                for (ulong i = 1UL; i <= 65UL; i++)
                {
                    Insert(db, i, 8);
                    if (i is 20UL or 40UL or 60UL)
                    {
                        _ = db.CreateSnapshot();
                    }
                }
            }

            // The oldest retained segment holds LSN 41-60, all of them inside the snapshot at LSN 60.
            string oldSegment = FirstSegment(dir);
            byte[] bytes = File.ReadAllBytes(oldSegment);
            bytes[bytes.Length / 2] ^= 1;
            File.WriteAllBytes(oldSegment, bytes);

            Assert.Equal(65, CountRows(dir, encrypted, segmentBytes: 0L));
            Assert.Equal(65, CountRows(dir, encrypted, segmentBytes: 0L));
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
    public void Open_DamagedSegmentNeededWithoutSnapshot_ThrowsCorruption()
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_issue1216_needed_{Guid.NewGuid():N}");
        try
        {
            using (DatabaseDataSource db = Open(dir, encrypted: false))
            {
                for (ulong i = 1UL; i <= 40UL; i++)
                {
                    Insert(db, i, 200);
                }
            }

            Assert.True(Directory.GetFiles(dir, "wal_*.seg").Length > 1);
            string oldSegment = FirstSegment(dir);
            byte[] bytes = File.ReadAllBytes(oldSegment);
            bytes[bytes.Length / 2] ^= 1;
            File.WriteAllBytes(oldSegment, bytes);

            _ = Assert.Throws<DatabaseCorruptionException>(() => CountRows(dir, encrypted: false));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Open_PartlyWrittenPreambleInTrailingSegment_OpensWithAllCommits(int pattern)
    {
        using TailFixture fixture = new(encrypted: false);
        string dir = fixture.Copy("a");
        int half = fixture.Preamble.Length / 2;
        byte[] torn = new byte[fixture.Preamble.Length];
        for (int i = 0; i < torn.Length; i++)
        {
            bool onDisk = pattern switch
            {
                0 => false,
                1 => i < half,
                _ => i >= half,
            };

            torn[i] = onDisk ? fixture.Preamble[i] : (byte)0;
        }

        File.WriteAllBytes(Path.Combine(dir, NewSegmentName), torn);

        Assert.Equal(5, CountRows(dir, encrypted: false));
        Assert.False(File.Exists(Path.Combine(dir, NewSegmentName)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_EmptyTrailingSegmentAfterTornCommit_OpensWithAllAcknowledgedCommits(bool encrypted)
    {
        using TailFixture fixture = new(encrypted);

        // Cut 1 happens right after the preamble flush: open deletes the empty segment 2, commit 6 goes to segment 1.
        string cut1 = fixture.Copy("b");
        File.WriteAllBytes(Path.Combine(cut1, NewSegmentName), fixture.Preamble);
        using (DatabaseDataSource db = Open(cut1, encrypted))
        {
            Insert(db, 6UL, 20);
        }

        Assert.False(File.Exists(Path.Combine(cut1, NewSegmentName)));

        // Cut 2 tears commit 6; the deletion of segment 2 may or may not have reached the disk.
        string segmentPath = Path.Combine(cut1, fixture.OldSegment);
        byte[] segment = File.ReadAllBytes(segmentPath);
        File.WriteAllBytes(segmentPath, segment[..^10]);
        string deletionLost = CopyDirectory(cut1, cut1 + "_lost");
        File.WriteAllBytes(Path.Combine(deletionLost, NewSegmentName), fixture.Preamble);

        Assert.Equal(5, CountRows(cut1, encrypted));
        Assert.Equal(5, CountRows(deletionLost, encrypted));
    }

    [Fact]
    public void Open_EmptyTrailingSegmentLeftAsZeroLengthFile_IsIgnored()
    {
        using TailFixture fixture = new(encrypted: false);
        string dir = fixture.Copy("zero");
        File.WriteAllBytes(Path.Combine(dir, NewSegmentName), []);

        Assert.Equal(5, CountRows(dir, encrypted: false));
        Assert.False(File.Exists(Path.Combine(dir, NewSegmentName)));
    }

    [Fact]
    public void Open_EmptyTrailingSegmentWithMissingPreviousSegment_ThrowsCorruption()
    {
        using TailFixture fixture = new(encrypted: false);
        string dir = fixture.Copy("missing");
        File.WriteAllBytes(Path.Combine(dir, NewSegmentName), fixture.Preamble);
        File.Delete(Path.Combine(dir, fixture.OldSegment));

        _ = Assert.Throws<DatabaseCorruptionException>(() => CountRows(dir, encrypted: false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_EmptyTrailingSegmentWithTornAcknowledgedCommit_ThrowsCorruption(bool encrypted)
    {
        using TailFixture fixture = new(encrypted);
        string dir = fixture.Copy("torn");
        File.WriteAllBytes(Path.Combine(dir, NewSegmentName), fixture.Preamble);
        string segmentPath = Path.Combine(dir, fixture.OldSegment);
        byte[] segment = File.ReadAllBytes(segmentPath);
        File.WriteAllBytes(segmentPath, segment[..^10]);

        _ = Assert.Throws<DatabaseCorruptionException>(() => CountRows(dir, encrypted));
    }

    [Fact]
    public void Open_EmptyTrailingSegmentFromNewerSchema_ThrowsSchemaMismatch()
    {
        using TailFixture fixture = new(encrypted: false, schemaVersionOfNewSegment: 1);
        string dir = fixture.Copy("newer");
        File.WriteAllBytes(Path.Combine(dir, NewSegmentName), fixture.Preamble);

        _ = Assert.Throws<DatabaseSchemaMismatchException>(() => CountRows(dir, encrypted: false));
    }

    [Fact]
    public void Open_DamagedPreambleFollowedByCommit_ThrowsCorruption()
    {
        using TailFixture fixture = new(encrypted: false);
        string dir = fixture.Copy("damaged");
        byte[] segment = (byte[])fixture.RolledSegment.Clone();
        segment[16 + 8] ^= 1; // schema directory checksum
        File.WriteAllBytes(Path.Combine(dir, NewSegmentName), segment);

        _ = Assert.Throws<DatabaseCorruptionException>(() => CountRows(dir, encrypted: false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Open_ExistingLog_FlushesRecoveredSegmentBeforeNewCommits(bool schemaChanged)
    {
        string dir = Path.Combine(Path.GetTempPath(), $"nalix_issue1219_{schemaChanged}_{Guid.NewGuid():N}");
        try
        {
            using (DatabaseDataSource db = Open(dir, encrypted: false, segmentBytes: 0L))
            {
                for (ulong i = 1UL; i <= 5UL; i++)
                {
                    Insert(db, i, 20);
                }
            }

            FlushCountingDevice device = new(new FileSystemStorageDevice(dir));
            DatabaseDataSourceBuilder builder = new DatabaseDataSourceBuilder()
                .UseDirectory(dir)
                .UseStorageDevice(device)
                .UseSchemaVersion(schemaChanged ? 1 : 0)
                .RegisterTable<IssueMsg>()
                .RegisterTable<IssueCold>();

            if (schemaChanged)
            {
                // A different table set seals the last segment instead of reopening it for appends.
                _ = builder.RegisterTable<IssueExtra>();
            }

            using DatabaseDataSource reopened = builder.Build();
            Assert.True(device.SegmentFlushes > 0, "Recovery must flush the segment it replayed.");
            int count = 0;
            reopened.Read(snap => count = snap.Count<ulong, IssueMsg>());
            Assert.Equal(5, count);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    private sealed class FlushCountingDevice(IStorageDevice inner) : IStorageDevice
    {
        public int SegmentFlushes { get; private set; }

        public bool FileExists(string relativePath) => inner.FileExists(relativePath);

        public IReadOnlyList<string> ListFiles() => inner.ListFiles();

        public void DeleteFile(string relativePath) => inner.DeleteFile(relativePath);

        public void MoveFile(string sourceRelativePath, string destinationRelativePath, bool overwrite)
            => inner.MoveFile(sourceRelativePath, destinationRelativePath, overwrite);

        public IStorageFile OpenFile(string relativePath, bool writable, bool truncate = false)
            => new CountingFile(this, relativePath.EndsWith(".seg", StringComparison.Ordinal), inner.OpenFile(relativePath, writable, truncate));

        public void Dispose() => inner.Dispose();

        private sealed class CountingFile(FlushCountingDevice owner, bool isSegment, IStorageFile file) : IStorageFile
        {
            public long Length => file.Length;

            public int ReadAt(long offset, Span<byte> destination) => file.ReadAt(offset, destination);

            public void WriteAt(long offset, ReadOnlySpan<byte> source) => file.WriteAt(offset, source);

            public void SetLength(long length) => file.SetLength(length);

            public void Flush(bool flushToDisk)
            {
                if (isSegment && flushToDisk)
                {
                    owner.SegmentFlushes++;
                }

                file.Flush(flushToDisk);
            }

            public void Dispose() => file.Dispose();
        }
    }
}
