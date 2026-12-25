// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Text;
using Microsoft.Extensions.Logging;

namespace Nalix.Observability.Internal.Events;

/// <summary>
/// What the process remembers of its warnings and errors, within fixed bounds: totals per level, the most recent
/// events and groups of equal ones.
/// </summary>
/// <remarks>
/// Every count is a number of reports: some places report once per occurrence, others at most once per few seconds.
/// Two events are equal when level, source, name and type of exception are. Thread safe.
/// </remarks>
internal sealed class EventMemory
{
    public const int MaxRecent = 50;
    public const int MaxGroups = 50;
    public const int MaxTextLength = 256;

    private readonly Lock _gate = new();
    private readonly Entry[] _recent = new Entry[MaxRecent];

    // The group reported last comes first, so the one silent longest is at the end.
    private readonly LinkedList<Group> _order = new();
    private readonly Dictionary<GroupKey, LinkedListNode<Group>> _groups = new(MaxGroups);

    private long _critical;
    private long _errors;
    private long _warnings;
    private long _forgottenGroups;
    private long _groupSerial;
    private long _eventSerial;

    /// <summary>Keeps one report of a warning, error or critical event.</summary>
    /// <param name="level">The level of the event.</param>
    /// <param name="source">Where it was reported.</param>
    /// <param name="message">What was reported.</param>
    /// <param name="exceptionType">The type of its exception, or <see langword="null"/>.</param>
    /// <param name="exceptionText">The text of its exception, or <see langword="null"/>.</param>
    /// <param name="utc">When it was reported.</param>
    public void Add(LogLevel level, string source, string message, string? exceptionType, string? exceptionText, DateTime utc)
    {
        source = CUT(source);
        message = CUT(message);
        exceptionType = exceptionType is null ? null : CUT(exceptionType);
        exceptionText = exceptionText is null ? null : CUT(exceptionText);
        GroupKey key = new(level, source, NAME_OF(message), exceptionType);

        lock (_gate)
        {
            switch (level)
            {
                case LogLevel.Critical:
                    _critical++;
                    break;
                case LogLevel.Error:
                    _errors++;
                    break;
                default:
                    _warnings++;
                    break;
            }

            _recent[_eventSerial % MaxRecent] = new Entry(_eventSerial + 1, utc, level, source, message, exceptionText);
            _eventSerial++;

            if (_groups.TryGetValue(key, out LinkedListNode<Group>? node))
            {
                _order.Remove(node);
                node.ValueRef = node.ValueRef with { Count = node.ValueRef.Count + 1, LastUtc = utc, LastMessage = message };
                _order.AddFirst(node);
                return;
            }

            if (_groups.Count == MaxGroups)
            {
                _ = _groups.Remove(_order.Last!.ValueRef.Key);
                _order.RemoveLast();
                _forgottenGroups++;
            }

            _groups.Add(key, _order.AddFirst(new Group(++_groupSerial, key, 1, utc, utc, message)));
        }
    }

    /// <summary>Copies what is remembered at one moment.</summary>
    /// <returns>Totals, groups (latest report first) and recent events (newest first).</returns>
    public Snapshot Take()
    {
        lock (_gate)
        {
            Entry[] recent = new Entry[(int)Math.Min(_eventSerial, MaxRecent)];
            for (int i = 0; i < recent.Length; i++)
            {
                recent[i] = _recent[(_eventSerial - 1 - i) % MaxRecent];
            }

            Group[] groups = new Group[_order.Count];
            _order.CopyTo(groups, 0);
            return new Snapshot(_critical, _errors, _warnings, _forgottenGroups, groups, recent);
        }
    }

    // At most MaxTextLength characters, ending before a space so that no half address stays behind.
    private static string CUT(string text)
    {
        if (text.Length <= MaxTextLength)
        {
            return text;
        }

        int end = MaxTextLength;
        while (end >= 0 && !char.IsWhiteSpace(text[end]))
        {
            end--;
        }

        if (end < 0)
        {
            end = char.IsHighSurrogate(text[MaxTextLength - 1]) ? MaxTextLength - 1 : MaxTextLength;
        }

        return text[..end];
    }

    // The words before the first one that holds '=' or a digit. When the first word is such a word: its part
    // before '=', or the whole word when it has none.
    private static string NAME_OF(string message)
    {
        StringBuilder name = new();
        ReadOnlySpan<char> rest = message;
        while (true)
        {
            rest = rest.TrimStart();
            int length = 0;
            while (length < rest.Length && !char.IsWhiteSpace(rest[length]))
            {
                length++;
            }

            ReadOnlySpan<char> word = rest[..length];
            int equals = word.IndexOf('=');
            if (word.IsEmpty || equals >= 0 || word.IndexOfAnyInRange('0', '9') >= 0)
            {
                if (name.Length == 0)
                {
                    return new string(equals >= 0 ? word[..equals] : word);
                }

                return name.ToString();
            }

            if (name.Length > 0)
            {
                _ = name.Append(' ');
            }

            _ = name.Append(word);
            rest = rest[length..];
        }
    }

    /// <summary>What makes two events equal.</summary>
    internal readonly record struct GroupKey(LogLevel Level, string Source, string Event, string? Exception);

    /// <summary>The reports of equal events.</summary>
    internal readonly record struct Group(long Serial, GroupKey Key, long Count, DateTime FirstUtc, DateTime LastUtc, string LastMessage);

    /// <summary>One report.</summary>
    internal readonly record struct Entry(long Serial, DateTime TimeUtc, LogLevel Level, string Source, string Message, string? Exception);

    /// <summary>The memory at one moment.</summary>
    internal readonly record struct Snapshot(
        long Critical, long Errors, long Warnings, long ForgottenGroups, Group[] Groups, Entry[] Recent);
}
