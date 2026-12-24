// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using Nalix.Abstractions.Exceptions;

namespace Nalix.Environment.Configuration.Binding;

/// <summary>
/// A high-performance wrapper class for reading and writing INI files.
/// </summary>
[DebuggerNonUserCode]
[SkipLocalsInit]
[ExcludeFromCodeCoverage]
[EditorBrowsable(EditorBrowsableState.Never)]
[DebuggerDisplay("Path = {FilePath}, Sections = {_iniData.Count}, Dirty = {_isDirty}")]
public sealed class IniConfig : IDisposable
{
    #region Constants

    // Memory leak protection
    private const int MaxCacheSize = 2048;

    #endregion Constants

    #region Types

    // A value a binding wrote: the text, the text it replaced (null for a new key) and when it was written.
    private readonly record struct TemplateEntry(string Value, string? Replaced, long Stamp);

    #endregion Types

    #region Fields

    // Thread synchronization for file operations
    private readonly ReaderWriterLockSlim _fileLock;
    private readonly IniFile _file;
    private readonly Dictionary<string, Dictionary<string, string>> _iniData;

    // Caches for frequently accessed values
    private readonly Dictionary<string, object> _valueCache;

    // Track if the file has been modified
    private volatile bool _isDirty;

    // Stores comments to be written above sections and keys.
    // Key format: "section" for section-level comments,
    //             "section:key" for property-level comments.
    // Values are never loaded from file — only populated by WriteComment().
    private readonly Dictionary<string, string> _comments;

    private DateTime _lastFileReadTime;

    // Every value a binding wrote, by section and key: this process's own writes, which are not an edit of the file.
    private readonly Dictionary<string, Dictionary<string, TemplateEntry>> _templates;
    private long _templateStamp;

    // The default template that bindings wrote and that is not on disk yet, with its comments. A load puts it back:
    // otherwise re-reading the file would make those keys look as if a person had removed them.
    private readonly Dictionary<(string Section, string Key), string> _pendingDefaults;
    private readonly Dictionary<string, string> _pendingComments;

    // The data a binding on this thread writes to, so its writes can be told apart from any other write.
    [ThreadStatic]
    [SuppressMessage("Style", "IDE1006:Naming Styles", Justification = "Thread-static fields are prefixed t_.")]
    private static IniConfig? t_binding;

    #endregion Fields

    #region Properties

    /// <summary>
    /// Checks whether the file exists at the provided path.
    /// </summary>
    public bool ExistsFile => _file.Exists;

    /// <summary>
    /// Gets the absolute path to the INI configuration file.
    /// </summary>
    public string FilePath => _file.FilePath;

    #endregion Properties

    #region Constructor

    /// <summary>
    /// Initializes a new instance of the <see cref="IniConfig"/> class for the specified path.
    /// </summary>
    /// <param name="path">The path to the INI file.</param>
    /// <exception cref="ArgumentNullException">Thrown when path is null.</exception>
    /// <exception cref="ArgumentException">Thrown when path is invalid.</exception>
    /// <exception cref="InternalErrorException">Thrown when path contains path traversal attempts.</exception>
    public IniConfig(string path)
    {
        if (path == null)
        {
            throw new ArgumentNullException(nameof(path), "Configuration file path cannot be null.");
        }

        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Configuration file path cannot be empty or whitespace.", nameof(path));
        }

        // Validate path for security - prevent path traversal
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentException($"Invalid configuration file path: {path}", nameof(path), ex);
        }
        catch (InternalErrorException ex)
        {
            throw new InternalErrorException($"Security error accessing path: {path}", ex);
        }
        catch (NotSupportedException ex)
        {
            throw new ArgumentException($"Unsupported path format: {path}", nameof(path), ex);
        }

        // Additional validation - ensure path doesn't contain invalid characters
        if (fullPath.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            throw new ArgumentException(
                $"Configuration file path contains invalid characters: {path}", nameof(path));
        }

        _file = new(fullPath);

        // Use case-insensitive keys for sections
        _iniData = new(StringComparer.Ordinal);
        _valueCache = new(StringComparer.Ordinal);
        _comments = new(StringComparer.Ordinal);
        _templates = new(StringComparer.Ordinal);
        _pendingDefaults = [];
        _pendingComments = new(StringComparer.Ordinal);
        _fileLock = new(LockRecursionPolicy.NoRecursion);

        // Load the file if it exists
        if (this.ExistsFile)
        {
            this.LoadWithRetry();
        }
    }

    #endregion Constructor

    #region Public API

    /// <summary>
    /// Reloads the INI file from disk, discarding any unsaved changes. Default values that configuration binding
    /// wrote and that were not flushed yet are kept, for the keys the file does not have.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining | MethodImplOptions.AggressiveOptimization)]
    public void Reload() => this.Load();

    /// <summary>
    /// Writes a value to the INI file.
    /// </summary>
    /// <param name="section">The section name in the INI file.</param>
    /// <param name="key">The key name in the section.</param>
    /// <param name="value">The value to write.</param>
    /// <exception cref="ArgumentNullException">Thrown when section, key, or value is null.</exception>
    /// <exception cref="ArgumentException">Thrown when section or key contains invalid characters.</exception>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void WriteValue(
        string section,
        string key,
        object value)
    {
        ArgumentNullException.ThrowIfNull(key, nameof(key));
        ArgumentNullException.ThrowIfNull(section, nameof(section));
        ArgumentNullException.ThrowIfNull(value, nameof(value));

        // Validate section and key don't contain special characters that would break INI format
        if (section.IndexOfAny(['\r', '\n', '[', ']']) >= 0)
        {
            throw new ArgumentException(
                "Section name cannot contain newline, '[', or ']' characters.", nameof(section));
        }

        if (key.IndexOfAny(['\r', '\n', '=']) >= 0)
        {
            throw new ArgumentException(
                "Key name cannot contain newline or '=' characters.", nameof(key));
        }

        _fileLock.EnterUpgradeableReadLock();
        try
        {
            // Check for external file changes
            this.CheckFileChanges();

            if (!_iniData.TryGetValue(
                section,
                out Dictionary<string, string>? sectionData))
            {
                _fileLock.EnterWriteLock();
                try
                {
                    sectionData = new Dictionary<
                        string, string>(StringComparer.Ordinal);

                    _iniData[section] = sectionData;
                }
                finally
                {
                    _fileLock.ExitWriteLock();
                }
            }

            _fileLock.EnterWriteLock();
            try
            {
                string stringValue = IniValueConverter.Format(value);

                // Only update if the value has changed to avoid unnecessary I/O
                if (sectionData.TryGetValue(key, out string? existing) && existing == stringValue)
                {
                    return;
                }

                sectionData[key] = stringValue;

                if (ReferenceEquals(t_binding, this))
                {
                    this.RecordTemplate(section, key, stringValue, replaced: existing);
                }

                // Dispose any cached values for this key.
                // Typed getters use "section:key:typeSuffix", so we must clear all keys starting with "section:key:".
                string exactCacheKey = CreateCacheKey(section, key);
                string typedCacheKeyPrefix = exactCacheKey + ":";

                _ = _valueCache.Remove(exactCacheKey);

                // Surgical removal of all typed cache entries
                List<string>? keysToRemove = null;
                foreach (string k in _valueCache.Keys)
                {
                    if (k.StartsWith(typedCacheKeyPrefix, StringComparison.Ordinal))
                    {
                        keysToRemove ??= [];
                        keysToRemove.Add(k);
                    }
                }

                if (keysToRemove != null)
                {
                    foreach (string k in keysToRemove)
                    {
                        _ = _valueCache.Remove(k);
                    }
                }

                _isDirty = true;
            }
            finally
            {
                _fileLock.ExitWriteLock();
            }
        }
        finally
        {
            _fileLock.ExitUpgradeableReadLock();
        }
    }

    /// <summary>
    /// Writes a comment to the INI file above a section header or a key-value pair.
    /// The comment is only recorded when the target does not yet exist in the file,
    /// matching the behaviour of <see cref="WriteValue"/>.
    /// </summary>
    /// <param name="section">The section the comment belongs to.</param>
    /// <param name="key">
    /// The key the comment belongs to, or <c>null</c> / empty to attach the comment
    /// to the <c>[Section]</c> header itself.
    /// </param>
    /// <param name="comment">
    /// The comment text. Multi-line comments are supported via embedded <c>\n</c>.
    /// Pass <c>null</c> or whitespace to skip writing (method becomes a no-op).
    /// </param>
    /// <remarks>
    /// Comments are stored in memory and flushed to disk on the next <see cref="WriteFile"/> call.
    /// They are never read back from disk — re-running the application re-registers them from attributes.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void WriteComment(
        string section,
        string? key,
        string? comment)
    {
        // Silently skip when no comment text is provided — callers do not need to null-check
        if (string.IsNullOrWhiteSpace(comment))
        {
            return;
        }

        ArgumentNullException.ThrowIfNull(section, nameof(section));

        // Build the lookup key: "Section" for section-level, "Section:Key" for property-level
        string commentKey = string.IsNullOrEmpty(key)
            ? section
            : IniFormat.CommentKey(section, key);

        _fileLock.EnterUpgradeableReadLock();
        try
        {
            this.CheckFileChanges();

            // Only register the comment when the target does not yet exist in the file.
            // This mirrors WriteValue's guard — comment and value are always in sync.
            bool targetExists = !string.IsNullOrEmpty(key)
                && _iniData.TryGetValue(section,
                       out Dictionary<string, string>? sd)
                && sd.TryGetValue(key, out string? existing)
                && !string.IsNullOrEmpty(existing);

            if (!targetExists && !_comments.ContainsKey(commentKey))
            {
                _fileLock.EnterWriteLock();
                try
                {
                    _comments[commentKey] = comment;
                    _isDirty = true;

                    if (ReferenceEquals(t_binding, this))
                    {
                        _pendingComments[commentKey] = comment;
                    }
                }
                finally
                {
                    _fileLock.ExitWriteLock();
                }
            }
        }
        finally
        {
            _fileLock.ExitUpgradeableReadLock();
        }
    }


    /// <summary>
    /// Gets the value for the specified key in the specified section as a string.
    /// </summary>
    /// <param name="section">The section name in the INI file.</param>
    /// <param name="key">The key name in the section.</param>
    /// <returns>The string value, or an empty string if not found.</returns>
    /// <remarks>
    /// An environment variable named <c>NALIX_{section}_{key}</c> (uppercased) takes precedence
    /// over the INI file when present, letting deployments override configuration without editing files.
    /// </remarks>
    /// <exception cref="ArgumentNullException">Thrown when section or key is null.</exception>
    /// <exception cref="ArgumentException">Thrown when section or key is empty.</exception>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public string GetString(
        string section,
        string key)
    {
        ArgumentNullException.ThrowIfNull(key, nameof(key));
        ArgumentNullException.ThrowIfNull(section, nameof(section));

        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Configuration key cannot be empty or whitespace.", nameof(key));
        }

        if (string.IsNullOrWhiteSpace(section))
        {
            throw new ArgumentException("Configuration section cannot be empty or whitespace.", nameof(section));
        }

        string? envOverride = System.Environment.GetEnvironmentVariable($"NALIX_{section}_{key}".ToUpperInvariant());
        if (envOverride is not null)
        {
            return envOverride;
        }

        // Check for file changes before reading
        this.CheckFileChanges();

        _fileLock.EnterReadLock();
        try
        {
            return _iniData.TryGetValue(section,
                out Dictionary<string, string>? sectionData) &&
                sectionData.TryGetValue(key, out string? value)
                ? value
                : string.Empty;
        }
        finally
        {
            _fileLock.ExitReadLock();
        }
    }

    /// <summary>
    /// Gets the value for the specified key in the specified section as a character.
    /// </summary>
    /// <param name="section">The section name in the INI file.</param>
    /// <param name="key">The key name in the section.</param>
    /// <returns>The character value if the string has exactly one character; otherwise, null.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [return: MaybeNull]
    public char? GetChar(
        string section,
        string key)
    {
        string stringValue = this.GetString(section, key);
        return !string.IsNullOrEmpty(stringValue) && stringValue.Length == 1 ? stringValue[0] : null;
    }

    /// <summary>
    /// Gets the value for the specified key in the specified section as a boolean.
    /// </summary>
    /// <param name="section">The section name in the INI file.</param>
    /// <param name="key">The key name in the section.</param>
    /// <returns>The boolean value if parsed successfully, otherwise null.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [return: MaybeNull]
    public bool? GetBool(
        string section,
        string key) => this.GetCached<bool>(section, key, "bool", IniValueConverter.TryParseBool);

    /// <summary>
    /// Gets the value for the specified key in the specified section as a decimal.
    /// </summary>
    /// <param name="section">The section name in the INI file.</param>
    /// <param name="key">The key name in the section.</param>
    /// <returns>The decimal value if parsed successfully, otherwise null.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [return: MaybeNull]
    public decimal? GetDecimal(
        string section,
        string key) => this.GetCached<decimal>(section, key, "decimal", IniValueConverter.TryParseDecimal);

    /// <summary>
    /// Gets the value for the specified key in the specified section as a byte.
    /// </summary>
    /// <param name="section">The section name in the INI file.</param>
    /// <param name="key">The key name in the section.</param>
    /// <returns>The byte value if parsed successfully, otherwise null.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [return: MaybeNull]
    public byte? GetByte(
        string section,
        string key) => this.GetCached<byte>(section, key, "byte", IniValueConverter.TryParseByte);

    /// <summary>
    /// Gets the value for the specified key in the specified section as an sbyte.
    /// </summary>
    /// <param name="section">The section name in the INI file.</param>
    /// <param name="key">The key name in the section.</param>
    /// <returns>The sbyte value if parsed successfully, otherwise null.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [return: MaybeNull]
    public sbyte? GetSByte(
        string section,
        string key) => this.GetCached<sbyte>(section, key, "sbyte", IniValueConverter.TryParseSByte);

    /// <summary>
    /// Gets the value for the specified key in the specified section as a short.
    /// </summary>
    /// <param name="section">The section name in the INI file.</param>
    /// <param name="key">The key name in the section.</param>
    /// <returns>The short value if parsed successfully, otherwise null.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [return: MaybeNull]
    public short? GetInt16(
        string section,
        string key) => this.GetCached<short>(section, key, "int16", IniValueConverter.TryParseInt16);

    /// <summary>
    /// Gets the value for the specified key in the specified section as an unsigned short.
    /// </summary>
    /// <param name="section">The section name in the INI file.</param>
    /// <param name="key">The key name in the section.</param>
    /// <returns>The unsigned short value if parsed successfully, otherwise null.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [return: MaybeNull]
    public ushort? GetUInt16(
        string section,
        string key) => this.GetCached<ushort>(section, key, "uint16", IniValueConverter.TryParseUInt16);

    /// <summary>
    /// Gets the value for the specified key in the specified section as an integer.
    /// </summary>
    /// <param name="section">The section name in the INI file.</param>
    /// <param name="key">The key name in the section.</param>
    /// <returns>The integer value if parsed successfully, otherwise null.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [return: MaybeNull]
    public int? GetInt32(
        string section,
        string key) => this.GetCached<int>(section, key, "int32", IniValueConverter.TryParseInt32);

    /// <summary>
    /// Gets the value for the specified key in the specified section as an unsigned integer.
    /// </summary>
    /// <param name="section">The section name in the INI file.</param>
    /// <param name="key">The key name in the section.</param>
    /// <returns>The unsigned integer value if parsed successfully, otherwise null.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [return: MaybeNull]
    public uint? GetUInt32(
        string section,
        string key) => this.GetCached<uint>(section, key, "uint32", IniValueConverter.TryParseUInt32);

    /// <summary>
    /// Gets the value for the specified key in the specified section as a long.
    /// </summary>
    /// <param name="section">The section name in the INI file.</param>
    /// <param name="key">The key name in the section.</param>
    /// <returns>The long value if parsed successfully, otherwise null.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [return: MaybeNull]
    public long? GetInt64(
        string section,
        string key) => this.GetCached<long>(section, key, "int64", IniValueConverter.TryParseInt64);

    /// <summary>
    /// Gets the value for the specified key in the specified section as an unsigned long.
    /// </summary>
    /// <param name="section">The section name in the INI file.</param>
    /// <param name="key">The key name in the section.</param>
    /// <returns>The unsigned long value if parsed successfully, otherwise null.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [return: MaybeNull]
    public ulong? GetUInt64(
        string section,
        string key) => this.GetCached<ulong>(section, key, "uint64", IniValueConverter.TryParseUInt64);

    /// <summary>
    /// Gets the value for the specified key in the specified section as a float.
    /// </summary>
    /// <param name="section">The section name in the INI file.</param>
    /// <param name="key">The key name in the section.</param>
    /// <returns>The float value if parsed successfully, otherwise null.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [return: MaybeNull]
    public float? GetSingle(
        string section,
        string key) => this.GetCached<float>(section, key, "single", IniValueConverter.TryParseSingle);

    /// <summary>
    /// Gets the value for the specified key in the specified section as a double.
    /// </summary>
    /// <param name="section">The section name in the INI file.</param>
    /// <param name="key">The key name in the section.</param>
    /// <returns>The double value if parsed successfully, otherwise null.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [return: MaybeNull]
    public double? GetDouble(
        string section,
        string key) => this.GetCached<double>(section, key, "double", IniValueConverter.TryParseDouble);

    /// <summary>
    /// Gets the value for the specified key in the specified section as a DateTime.
    /// </summary>
    /// <param name="section">The section name in the INI file.</param>
    /// <param name="key">The key name in the section.</param>
    /// <returns>The DateTime value if parsed successfully, otherwise null.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [return: MaybeNull]
    public DateTime? GetDateTime(
        string section,
        string key) => this.GetCached<DateTime>(section, key, "datetime", IniValueConverter.TryParseDateTime);

    /// <summary>
    /// Gets the value for the specified key in the specified section as a TimeSpan.
    /// </summary>
    /// <param name="section">The section name in the INI file.</param>
    /// <param name="key">The key name in the section.</param>
    /// <returns>The TimeSpan value if parsed successfully, otherwise null.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [return: MaybeNull]
    public TimeSpan? GetTimeSpan(
        string section,
        string key) => this.GetCached<TimeSpan>(section, key, "timespan", IniValueConverter.TryParseTimeSpan);

    /// <summary>
    /// Gets the value for the specified key in the specified section as a Guid.
    /// </summary>
    /// <param name="section">The section name in the INI file.</param>
    /// <param name="key">The key name in the section.</param>
    /// <returns>The Guid value if parsed successfully, otherwise null.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [return: MaybeNull]
    public Guid? GetGuid(
        string section,
        string key) => this.GetCached<Guid>(section, key, "guid", IniValueConverter.TryParseGuid);

    /// <summary>
    /// Gets the value for the specified key in the specified section as an enum of type <typeparamref name="TEnum"/>.
    /// </summary>
    /// <typeparam name="TEnum">The enum type to parse.</typeparam>
    /// <param name="section">The section name in the INI file.</param>
    /// <param name="key">The key name in the section.</param>
    /// <returns>The enum value if parsed successfully, otherwise null.</returns>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    [return: MaybeNull]
    public TEnum? GetEnum<TEnum>(
        string section,
        string key) where TEnum : struct, Enum
        => this.GetCached<TEnum>(section, key, $"enum:{typeof(TEnum).FullName}", IniValueConverter.TryParseEnum);

    /// <summary>
    /// Forces a write of any pending changes to the file.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public void Flush()
    {
        if (_isDirty)
        {
            this.WriteFile();
        }
    }

    #endregion Public API

    #region Binding

    /// <summary>
    /// Takes a snapshot of <paramref name="section"/> and records the writes this thread makes as template writes
    /// until <see cref="EndBinding"/>.
    /// </summary>
    /// <param name="section">The section that is about to be bound.</param>
    /// <param name="outer">The binding this one is nested in, to hand back to <see cref="EndBinding"/>.</param>
    internal SectionSnapshot BeginBinding(string section, out IniConfig? outer)
    {
        this.CheckFileChanges();

        SectionSnapshot snapshot;
        _fileLock.EnterReadLock();
        try
        {
            Dictionary<string, string> values = _iniData.TryGetValue(section, out Dictionary<string, string>? data)
                ? new(data, StringComparer.Ordinal)
                : new(StringComparer.Ordinal);

            snapshot = new(section, values, _templateStamp);
        }
        finally
        {
            _fileLock.ExitReadLock();
        }

        outer = t_binding;
        t_binding = this;
        return snapshot;
    }

    /// <summary>
    /// Ends the binding started by the matching <see cref="BeginBinding"/>.
    /// </summary>
    internal static void EndBinding(IniConfig? outer) => t_binding = outer;

    /// <summary>
    /// Returns <see langword="true"/> when the section has not been edited since <paramref name="snapshot"/>: it has
    /// the same keys and values, apart from what bindings wrote, in whatever order the bindings ran.
    /// </summary>
    internal bool IsUnchanged(SectionSnapshot snapshot)
    {
        _fileLock.EnterReadLock();
        try
        {
            Dictionary<string, string>? current = _iniData.GetValueOrDefault(snapshot.Section);
            Dictionary<string, TemplateEntry>? templates = _templates.GetValueOrDefault(snapshot.Section);
            int matched = 0;

            if (current is not null)
            {
                foreach (KeyValuePair<string, string> entry in current)
                {
                    bool bound = snapshot.Values.TryGetValue(entry.Key, out string? before);
                    if (!(bound && string.Equals(before, entry.Value, StringComparison.Ordinal)))
                    {
                        // A template value stands for the file's content only where it added the key after the
                        // snapshot, or was written over the very value the snapshot holds.
                        if (templates is null || !templates.TryGetValue(entry.Key, out TemplateEntry template) ||
                            !string.Equals(template.Value, entry.Value, StringComparison.Ordinal) ||
                            !(bound
                                ? string.Equals(template.Replaced, before, StringComparison.Ordinal)
                                : template.Stamp > snapshot.TemplateStamp))
                        {
                            return false;
                        }
                    }

                    matched++;
                }
            }

            int expected = snapshot.Values.Count;
            if (templates is not null)
            {
                foreach (KeyValuePair<string, TemplateEntry> entry in templates)
                {
                    if (entry.Value.Stamp > snapshot.TemplateStamp && !snapshot.Values.ContainsKey(entry.Key))
                    {
                        expected++;
                    }
                }
            }

            // Every current key is one of the expected keys, so equal counts mean none was removed.
            return matched == expected;
        }
        finally
        {
            _fileLock.ExitReadLock();
        }
    }

    // Called under the write lock.
    private void RecordTemplate(string section, string key, string value, string? replaced)
    {
        if (!_templates.TryGetValue(section, out Dictionary<string, TemplateEntry>? keys))
        {
            _templates[section] = keys = new(StringComparer.Ordinal);
        }

        keys[key] = new(value, replaced, ++_templateStamp);
        _pendingDefaults[(section, key)] = value;
    }

    #endregion Binding

    #region Private Methods

    /// <summary>
    /// Creates a cache key from section, key, and optional type suffix.
    /// </summary>
    [StackTraceHidden]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string CreateCacheKey(
        string section,
        string key,
        string? typeSuffix = null) => typeSuffix == null ? $"{section}:{key}" : $"{section}:{key}:{typeSuffix}";

    /// <summary>
    /// Returns the cached value of the key for one type, or reads, parses and caches it. Text that is missing, the word
    /// <c>null</c> or not readable as the type yields <see langword="null"/> and is not cached.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private T? GetCached<T>(string section, string key, string typeSuffix, IniValueParser<T> parser) where T : struct
    {
        string cacheKey = CreateCacheKey(section, key, typeSuffix);

        if (this.TryGetCache(cacheKey, out object? cachedValue))
        {
            return (T?)cachedValue;
        }

        string stringValue = this.GetString(section, key);

        if (stringValue.Equals("null", StringComparison.OrdinalIgnoreCase) || !parser(stringValue, out T parsedValue))
        {
            return null;
        }

        this.AddToCache(cacheKey, parsedValue);
        return parsedValue;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetCache(string key, [NotNullWhen(true)] out object? value)
    {
        // A cached value must not hide an edit made to the file on disk: GetString checks for one on every call,
        // and reloading clears the cache, so the typed getters check here before trusting a cached value.
        this.CheckFileChanges();

        _fileLock.EnterReadLock();
        try
        {
            return _valueCache.TryGetValue(key, out value);
        }
        finally
        {
            _fileLock.ExitReadLock();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddToCache(string key, object value)
    {
        _fileLock.EnterWriteLock();
        try
        {
            if (_valueCache.Count >= MaxCacheSize)
            {
                _valueCache.Clear();
            }

            _valueCache[key] = value;
        }
        finally
        {
            _fileLock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Loads the INI file with retry logic for handling file access issues.
    /// </summary>
    [StackTraceHidden]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void LoadWithRetry()
    {
        const int maxRetries = 3;
        int retryCount = 0;
        bool success = false;

        while (!success && retryCount < maxRetries)
        {
            try
            {
                this.Load();
                success = true;
            }
            catch (IOException)
            {
                retryCount++;
                if (retryCount >= maxRetries)
                {
                    throw;
                }

                // Push exponential backoff delay
                Thread.Sleep(100 * (int)Math.Pow(2, retryCount - 1));
            }
        }
    }

    /// <summary>
    /// Loads the data from the INI file into memory with optimized parsing.
    /// </summary>
    /// <exception cref="IOException">Thrown when file reading fails.</exception>
    /// <exception cref="UnauthorizedAccessException">Thrown when file access is denied.</exception>
    [StackTraceHidden]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Load()
    {
        if (!this.ExistsFile)
        {
            return;
        }

        _fileLock.EnterWriteLock();
        try
        {
            // Swap the new maps in only once the whole file was read. A file that fails to parse
            // (for example a duplicate key) or cannot be opened then leaves the data from the last good load in place,
            // instead of an empty or half-filled set that a later Flush would write back over the file.
            IniDocument document = _file.Read(out DateTime lastWriteTime);

            _iniData.Clear();
            foreach (KeyValuePair<string, Dictionary<string, string>> section in document.Sections)
            {
                _iniData[section.Key] = section.Value;
            }

            _comments.Clear();
            foreach (KeyValuePair<string, string> comment in document.Comments)
            {
                _comments[comment.Key] = comment.Value;
            }

            _valueCache.Clear();

            // Store the last read time for file change detection
            _lastFileReadTime = lastWriteTime;
            _isDirty = this.RestorePendingDefaults();
        }
        finally
        {
            _fileLock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Puts back the unflushed default template after a load. Values the file has are left as they are.
    /// </summary>
    /// <returns><see langword="true"/> if anything was put back, so it still has to be written.</returns>
    private bool RestorePendingDefaults()
    {
        bool restored = false;

        foreach (KeyValuePair<(string Section, string Key), string> entry in _pendingDefaults)
        {
            (string section, string key) = entry.Key;

            if (!_iniData.TryGetValue(section, out Dictionary<string, string>? data))
            {
                _iniData[section] = data = new(StringComparer.Ordinal);
            }

            string commentKey = IniFormat.CommentKey(section, key);

            if (data.TryAdd(key, entry.Value))
            {
                if (_pendingComments.TryGetValue(commentKey, out string? comment))
                {
                    _ = _comments.TryAdd(commentKey, comment);
                }

                restored = true;
            }
            else
            {
                // The file has the key, so it is on disk: removing it later is an edit like any other.
                _ = _pendingDefaults.Remove(entry.Key);
                _ = _pendingComments.Remove(commentKey);
            }
        }

        foreach (KeyValuePair<string, string> comment in _pendingComments)
        {
            // Section comments only: a key's comment goes back together with its key, above.
            if (!comment.Key.Contains(':', StringComparison.Ordinal) && _comments.TryAdd(comment.Key, comment.Value))
            {
                restored = true;
            }
        }

        return restored;
    }

    /// <summary>
    /// Checks if the file has been modified externally and reloads if necessary.
    /// </summary>
    [StackTraceHidden]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CheckFileChanges()
    {
        if (!this.ExistsFile)
        {
            return;
        }

        try
        {
            DateTime lastWriteTime = _file.LastWriteTimeUtc;
            if (lastWriteTime > _lastFileReadTime)
            {
                this.Load();
            }
        }
        catch (IOException)
        {
            // Ignore file access errors - we'll use the data we have
        }
    }

    /// <summary>
    /// Writes the INI data to the file with optimized I/O and error handling.
    /// Uses atomic file replacement to prevent data corruption.
    /// </summary>
    /// <exception cref="IOException">Thrown when file writing fails.</exception>
    /// <exception cref="UnauthorizedAccessException">Thrown when file access is denied.</exception>
    [StackTraceHidden]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void WriteFile()
    {
        _fileLock.EnterWriteLock();
        try
        {
            // Re-check under lock to avoid unnecessary writes
            if (!_isDirty)
            {
                return;
            }

            // Remember the time of our own modification, so it is not taken for an external change
            _lastFileReadTime = _file.Write(_iniData, _comments);
            _isDirty = false;
            _pendingDefaults.Clear();
            _pendingComments.Clear();
        }
        finally
        {
            _fileLock.ExitWriteLock();
        }
    }

    /// <inheritdoc/>
    public void Dispose() => _fileLock.Dispose();

    #endregion Private Methods
}
