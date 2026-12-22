// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;

namespace Nalix.Environment.Configuration.Binding;

/// <summary>
/// The INI text format: parses it into an <see cref="IniDocument"/> and writes it back. Knows nothing about files,
/// locking or typed values.
/// </summary>
internal static class IniFormat
{
    #region Constants

    private const char SectionStart = '[';

    private const char SectionEnd = ']';
    private const char KeyValueSeparator = '=';
    private const char CommentChar = ';';

    #endregion Constants

    #region Fields

    private static readonly string s_sectionSeparator = "; " + new string('-', 78);

    #endregion Fields

    #region APIs

    /// <summary>
    /// Builds the key a property comment is stored under. A section comment is stored under the section name itself.
    /// </summary>
    /// <param name="section">The section of the property.</param>
    /// <param name="key">The property the comment belongs to.</param>
    /// <returns>The comment key, <c>"section:key"</c>.</returns>
    internal static string CommentKey(string section, string key) => $"{section}:{key}";

    /// <summary>
    /// Parses INI text.
    /// </summary>
    /// <param name="reader">The reader to consume to its end.</param>
    /// <returns>The sections and comments found.</returns>
    /// <exception cref="InvalidDataException">Thrown when a section holds the same key twice.</exception>
    internal static IniDocument Read(TextReader reader)
    {
        StringBuilder pendingComments = new();
        string currentSection = string.Empty;
        Dictionary<string, Dictionary<string, string>> iniData = new(StringComparer.Ordinal);
        Dictionary<string, string> comments = new(StringComparer.Ordinal);

        Dictionary<string, string> currentSectionData = new(StringComparer.OrdinalIgnoreCase);
        iniData[currentSection] = currentSectionData;

        int lineNumber = 0;
        string? line;

        while ((line = reader.ReadLine()) != null)
        {
            lineNumber++;
            string trimmedLine = line.Trim();

            if (string.IsNullOrEmpty(trimmedLine))
            {
                _ = pendingComments.Clear(); // blank line -> reset comment buffer
                continue;
            }

            // Skip empty lines or comments
            if (trimmedLine[0] == CommentChar)
            {
                // Skip separator lines — Write() emits its own framing separators,
                // so storing these as comments would cause duplication on each round-trip.
                ReadOnlySpan<char> commentBody = trimmedLine.AsSpan(1).Trim();
                if (IsSeparatorLine(commentBody))
                {
                    continue;
                }

                if (pendingComments.Length > 0)
                {
                    _ = pendingComments.Append('\n');
                }

                _ = pendingComments.Append(trimmedLine[1..].Trim()); // remove ';'
                continue;
            }

            // Process section
            if (trimmedLine.Length >= 2 && trimmedLine[0] == SectionStart && trimmedLine[^1] == SectionEnd)
            {
                currentSection = trimmedLine[1..^1].Trim();

                // Validate section name
                if (pendingComments.Length > 0)
                {
                    comments[currentSection] = pendingComments.ToString();
                    _ = pendingComments.Clear();
                }

                if (!iniData.TryGetValue(currentSection, out currentSectionData!))
                {
                    currentSectionData = new(StringComparer.Ordinal);
                    iniData[currentSection] = currentSectionData;
                }

                continue;
            }

            // Handle key-value pairs with optimized parsing
            int separatorIndex = trimmedLine.IndexOf(KeyValueSeparator, StringComparison.Ordinal);
            // A separator at the end of the line ("Key =") is a key with an empty value, which
            // WriteValue writes for empty strings; it must read back as that key.
            if (separatorIndex > 0)
            {
                string key = trimmedLine[..separatorIndex].Trim();
                string value = UnquoteValue(trimmedLine[(separatorIndex + 1)..].Trim());

                // Detect duplicates ( SEC-20 )
                if (currentSectionData.ContainsKey(key))
                {
                    throw new InvalidDataException(
                        $"Duplicate key '{key}' found in section '{currentSection}' at line {lineNumber}.");
                }

                currentSectionData[key] = value;

                // Lưu comment của key này
                if (pendingComments.Length > 0)
                {
                    comments[CommentKey(currentSection, key)] = pendingComments.ToString();
                    _ = pendingComments.Clear();
                }
            }
        }

        return new IniDocument(iniData, comments);
    }

    /// <summary>
    /// Writes sections and comments as INI text.
    /// </summary>
    /// <param name="writer">The writer that receives the text.</param>
    /// <param name="sections">The key-value pairs of each section.</param>
    /// <param name="comments">
    /// The comments by <see cref="CommentKey"/>. A comment read back from disk with its <c>"Key: "</c> prefix is
    /// replaced here by the text without it.
    /// </param>
    internal static void Write(
        TextWriter writer,
        Dictionary<string, Dictionary<string, string>> sections,
        Dictionary<string, string> comments)
    {
        bool isFirstSection = true;
        foreach (KeyValuePair<string, Dictionary<string, string>> section in sections)
        {
            if (section.Key != string.Empty)
            {
                // Blank line between sections (except before the first)
                if (!isFirstSection)
                {
                    writer.WriteLine();
                }

                string sectionCommentKey = section.Key;
                bool hasSectionComment = comments.ContainsKey(sectionCommentKey);

                // ── Section-level comment lines (wrapped in separators) ──
                if (hasSectionComment)
                {
                    writer.WriteLine(s_sectionSeparator);
                    WriteInlineComment(writer, comments, sectionCommentKey);
                    writer.WriteLine(s_sectionSeparator);
                }

                // ── [Section] header ─────────────────────────────────────
                writer.Write(SectionStart);
                writer.Write(section.Key);
                writer.WriteLine(SectionEnd);

                isFirstSection = false;
            }

            // Align '=' by padding keys to the longest key in this section
            int maxKeyLength = 0;
            foreach (KeyValuePair<string, string> kv in section.Value)
            {
                if (kv.Key.Length > maxKeyLength)
                {
                    maxKeyLength = kv.Key.Length;
                }
            }

            foreach (KeyValuePair<string, string> keyValue in section.Value)
            {
                // Property-level comment lines go directly above their key=value line
                // so Read() can re-associate them with the correct key on round-trip.
                string commentKey = CommentKey(section.Key, keyValue.Key);

                // Normalize round-tripped on-disk comments ("Key: ...") back to the stored
                // form ("...") so WriteInlineComment doesn't double-prefix on each flush.
                if (comments.TryGetValue(commentKey, out string? comment)
                    && comment.Length >= keyValue.Key.Length + 2
                    && comment.StartsWith(keyValue.Key, StringComparison.Ordinal)
                    && comment[keyValue.Key.Length] == ':'
                    && comment[keyValue.Key.Length + 1] == ' ')
                {
                    comments[commentKey] = comment[(keyValue.Key.Length + 2)..];
                }

                WriteInlineComment(writer, comments, commentKey);

                writer.Write(keyValue.Key.PadRight(maxKeyLength));
                writer.Write(" = ");
                writer.WriteLine(QuoteValueIfNeeded(keyValue.Value));
            }
        }
    }

    #endregion APIs

    #region Private Methods

    /// <summary>
    /// Writes the stored comment for <paramref name="commentKey"/> to <paramref name="writer"/>,
    /// emitting one <c>; line</c> per newline segment. Does nothing when no comment is registered.
    /// <para>
    /// For property-level comments (i.e. <paramref name="commentKey"/> contains a <c>':'</c>),
    /// the key name is extracted from <paramref name="commentKey"/> and prepended to the first
    /// comment line as <c>; KeyName: first comment line</c> so readers can immediately see
    /// which setting each comment describes.
    /// </para>
    /// </summary>
    private static void WriteInlineComment(TextWriter writer, Dictionary<string, string> comments, string commentKey)
    {
        if (!comments.TryGetValue(commentKey, out string? comment))
        {
            return;
        }

        // Extract key name from "Section:Key" so we can prefix the first comment line.
        // Section-level comments have no ':' -> keyPrefix stays empty.
        string keyPrefix = string.Empty;
        int colonIdx = commentKey.IndexOf(':', StringComparison.Ordinal);
        if (colonIdx >= 0 && colonIdx < commentKey.Length - 1)
        {
            keyPrefix = commentKey[(colonIdx + 1)..];
        }

        // Support multi-line comments embedded via \n in the attribute string.
        // First line gets the "KeyName: " prefix; subsequent lines are indented with spaces
        // to align with the text after the prefix so the block stays readable.
        ReadOnlySpan<char> remaining = MemoryExtensions.AsSpan(comment);
        bool isFirstLine = true;
        while (!remaining.IsEmpty)
        {
            int nl = MemoryExtensions.IndexOf(remaining, '\n');
            ReadOnlySpan<char> segment =
                nl < 0 ? remaining : remaining[..nl];

            writer.Write(CommentChar);
            writer.Write(' ');

            if (isFirstLine && !string.IsNullOrEmpty(keyPrefix))
            {
                // e.g. "; MaxConnectionsPerIp: Max concurrent connections …"
                writer.Write(keyPrefix);
                writer.Write(": ");
                isFirstLine = false;
            }

            writer.WriteLine(MemoryExtensions.Trim(segment).ToString());

            remaining = nl < 0
                ? ReadOnlySpan<char>.Empty
                : remaining[(nl + 1)..];
        }
    }

    /// <summary>
    /// Wraps <paramref name="value"/> in double quotes when the reader would not otherwise read it back unchanged:
    /// when it starts or ends with whitespace, which the reader trims, or when it is itself wrapped in double quotes,
    /// which the reader removes. Every other value is written as is, so files stay as they were.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string QuoteValueIfNeeded(string value)
    {
        if (value.Length == 0)
        {
            return value;
        }

        bool needsQuotes = char.IsWhiteSpace(value[0])
            || char.IsWhiteSpace(value[^1])
            || IsWrappedInQuotes(value);

        return needsQuotes ? "\"" + value + "\"" : value;
    }

    /// <summary>
    /// Removes one pair of surrounding double quotes written by <see cref="QuoteValueIfNeeded"/>.
    /// A value without both a leading and a trailing quote is returned unchanged.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string UnquoteValue(string value) => IsWrappedInQuotes(value) ? value[1..^1] : value;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsWrappedInQuotes(string value) => value.Length >= 2 && value[0] == '"' && value[^1] == '"';

    /// <summary>
    /// Returns <see langword="true"/> when the comment body (after removing the leading <c>';'</c>)
    /// consists entirely of dash characters, matching the section-separator pattern
    /// emitted by <see cref="Write"/>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsSeparatorLine(ReadOnlySpan<char> commentBody)
    {
        if (commentBody.IsEmpty)
        {
            return false;
        }

        foreach (char c in commentBody)
        {
            if (c != '-')
            {
                return false;
            }
        }

        return true;
    }

    #endregion Private Methods
}
