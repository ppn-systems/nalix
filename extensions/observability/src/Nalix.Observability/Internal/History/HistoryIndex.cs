// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Observability.Internal.History;

/// <summary>
/// The indexes of the day files of one directory, built when a question needs them.
/// </summary>
/// <remarks>
/// Not thread-safe: questions are answered one at a time (see <see cref="HistoryTurn"/>). The recorder that owns it
/// never touches it while sampling.
/// </remarks>
internal sealed class HistoryIndex
{
    private readonly Dictionary<string, HistoryFileIndex> _files = new(StringComparer.Ordinal);

    // Days mostly hold the same names; every index refers to the instance kept here.
    private readonly HashSet<string> _names = new(StringComparer.Ordinal);
    private readonly Func<string, string> _share;

    public HistoryIndex() => _share = this.SHARE;

    /// <summary>Gets or sets the number of samples queries have decoded to fold them.</summary>
    public long SamplesDecoded { get; set; }

    /// <summary>
    /// Opens a day file and brings its index up to date; <see langword="null"/> when the file is gone. The caller
    /// disposes the reader.
    /// </summary>
    public HistoryReader? Open(string path, out HistoryFileIndex file)
    {
        HistoryReader reader;
        try
        {
#pragma warning disable CA2000 // The caller owns it; disposed below if indexing fails.
            reader = new HistoryReader(path);
#pragma warning restore CA2000
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            file = default;
            if (_files.Remove(path))
            {
                this.REBUILD_NAMES();
            }

            return null;
        }

        try
        {
            file = _files.GetValueOrDefault(path).Refresh(reader, _share);
            _files[path] = file;
            return reader;
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }

    /// <summary>Drops the indexes of files that are not among <paramref name="present"/>.</summary>
    public void Retain(IReadOnlySet<string> present)
    {
        bool removed = false;
        foreach (string path in _files.Keys)
        {
            if (!present.Contains(path))
            {
                removed |= _files.Remove(path);
            }
        }

        if (removed)
        {
            this.REBUILD_NAMES();
        }
    }

    private string SHARE(string name)
    {
        if (_names.TryGetValue(name, out string? shared))
        {
            return shared;
        }

        _ = _names.Add(name);
        return name;
    }

    // Names only a dropped file had would otherwise stay for as long as the server runs.
    private void REBUILD_NAMES()
    {
        _names.Clear();
        foreach (HistoryFileIndex file in _files.Values)
        {
            foreach (HistoryFileIndex.Column column in file.Columns)
            {
                _ = _names.Add(column.Name);
            }
        }
    }
}
