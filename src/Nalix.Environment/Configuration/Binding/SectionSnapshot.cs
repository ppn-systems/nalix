// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace Nalix.Environment.Configuration.Binding;

/// <summary>
/// The content of one section that a configuration container was last bound from: what the section held when the
/// binding started, and the default template the binding wrote into it.
/// </summary>
/// <param name="source">The INI data the container was bound from.</param>
/// <param name="section">The section of the container.</param>
/// <param name="read">The keys and values the section held when the binding started.</param>
internal sealed class SectionSnapshot(IniConfig source, string section, Dictionary<string, string> read)
{
    // Concurrent: another container of the same section adds its template while the watcher may be comparing.
    private readonly ConcurrentDictionary<string, string> _written = new(StringComparer.Ordinal);

    /// <summary>Gets the INI data the container was bound from.</summary>
    internal IniConfig Source => source;

    /// <summary>Gets the section of the container.</summary>
    internal string Section => section;

    /// <summary>Records a value the binding wrote into the section.</summary>
    internal void RecordWrite(string key, string value) => _written[key] = value;

    /// <summary>
    /// Counts the keys that <paramref name="other"/> added to the same section as already bound, because they come
    /// from this process and not from an edit of the file.
    /// </summary>
    internal void AddTemplateOf(SectionSnapshot other)
    {
        if (!string.Equals(section, other.Section, StringComparison.Ordinal))
        {
            return;
        }

        foreach (KeyValuePair<string, string> entry in other._written)
        {
            if (!read.ContainsKey(entry.Key))
            {
                _ = _written.TryAdd(entry.Key, entry.Value);
            }
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="current"/> has the same keys as this snapshot and every
    /// value is the one that was read or the one that was written over it.
    /// </summary>
    internal bool Matches(Dictionary<string, string>? current)
    {
        int matched = 0;

        if (current is not null)
        {
            foreach (KeyValuePair<string, string> entry in current)
            {
                if (!(read.TryGetValue(entry.Key, out string? before) && string.Equals(before, entry.Value, StringComparison.Ordinal)) &&
                    !(_written.TryGetValue(entry.Key, out string? after) && string.Equals(after, entry.Value, StringComparison.Ordinal)))
                {
                    return false;
                }

                matched++;
            }
        }

        int expected = read.Count;
        foreach (KeyValuePair<string, string> entry in _written)
        {
            if (!read.ContainsKey(entry.Key))
            {
                expected++;
            }
        }

        // Every current key is one of the expected keys, so equal counts mean none was removed.
        return matched == expected;
    }
}
