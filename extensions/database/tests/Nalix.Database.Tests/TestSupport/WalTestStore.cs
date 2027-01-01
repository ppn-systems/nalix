// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Primitives;
using Nalix.Database.Abstractions.Storage;
using Nalix.Database.Options;
using Nalix.Database.Storage;

namespace Nalix.Database.Tests.TestSupport;

/// <summary>
/// A store in memory, plain or encrypted, whose files a test can copy, read and damage byte by byte.
/// </summary>
public sealed class WalTestStore : IDisposable
{
    private readonly InMemoryStorageDevice _files = new();

    public WalTestStore(bool encrypted)
    {
        this.Encrypted = encrypted;
        this.Device = new FaultyStorageDevice(_files);
    }

    public bool Encrypted { get; }

    public FaultyStorageDevice Device { get; }

    public string[] LogFiles => [.. _files.ListFiles().Where(static name => name.EndsWith(".seg", StringComparison.Ordinal)).Order(StringComparer.Ordinal)];

    public string[] Files => [.. _files.ListFiles().Order(StringComparer.Ordinal)];

    public static string SegmentName(ulong baseLsn) => $"wal_{baseLsn:D20}.seg";

    public DatabaseDataSource Open(Action<DatabaseOptions>? configure = null) => this.CreateBuilder(configure).Build();

    public DatabaseRescueResult OpenRescue() => this.CreateBuilder(configure: null).OpenRescue();

    public DatabaseRescueResult OpenRescue(DatabaseRescueOptions options) => this.CreateBuilder(configure: null).OpenRescue(options);

    public WalTestStore Clone()
    {
        WalTestStore clone = new(this.Encrypted);
        foreach (string name in _files.ListFiles())
        {
            clone.Write(name, this.Read(name));
        }

        return clone;
    }

    public byte[] Read(string name)
    {
        using IStorageFile file = _files.OpenFile(name, writable: false);
        byte[] bytes = new byte[file.Length];
        _ = file.ReadAt(0L, bytes);
        return bytes;
    }

    public void Write(string name, ReadOnlySpan<byte> bytes)
    {
        using IStorageFile file = _files.OpenFile(name, writable: true, truncate: true);
        file.WriteAt(0L, bytes);
    }

    public void Delete(string name) => _files.DeleteFile(name);

    public void FlipBit(string name, long offset) => _files.CorruptFileByte(name, offset, 0x01);

    public static void Insert(DatabaseDataSource db, ulong id, int bodyLength = 20)
        => _ = db.ExecuteTransaction(id, (tx, key) =>
        {
            _ = tx.Insert(new IssueMsg { Id = key, Body = new string('x', bodyLength) });
        });

    public static void Insert(DatabaseDataSource db, ulong first, ulong last)
    {
        for (ulong id = first; id <= last; id++)
        {
            Insert(db, id);
        }
    }

    public static List<ulong> ReadIds(DatabaseDataSource db)
        => db.Read(static snap =>
        {
            List<ulong> ids = [];
            foreach (IssueMsg row in snap.Scan<ulong, IssueMsg>())
            {
                ids.Add(row.Id);
            }

            ids.Sort();
            return ids;
        });

    public static List<ulong> Ids(ulong last) => [.. Enumerable.Range(1, (int)last).Select(static id => (ulong)id)];

    public void Dispose()
    {
        this.Device.Dispose();
        _files.Dispose();
    }

    public static Bytes32 CreateKey(byte seed)
    {
        Span<byte> raw = stackalloc byte[Bytes32.Size];
        for (int i = 0; i < raw.Length; i++)
        {
            raw[i] = unchecked((byte)(seed + (i * 17) + 1));
        }

        return new Bytes32(raw);
    }

    private DatabaseDataSourceBuilder CreateBuilder(Action<DatabaseOptions>? configure)
    {
        DatabaseDataSourceBuilder builder = new DatabaseDataSourceBuilder()
            .Configure(options =>
            {
                options.MaxWalSegmentBytes = 4096L;
                configure?.Invoke(options);
            })
            .UseStorageDevice(this.Device)
            .RegisterTable<IssueMsg>()
            .RegisterTable<IssueBlobRow>();
        return this.Encrypted ? builder.UseEncryption(CreateKey(0x42)) : builder;
    }
}
