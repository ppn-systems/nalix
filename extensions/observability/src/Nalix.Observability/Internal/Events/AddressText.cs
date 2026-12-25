// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace Nalix.Observability.Internal.Events;

/// <summary>
/// Replaces every IP address in a text, with or without its port, by <c>&lt;address&gt;</c>.
/// </summary>
internal static partial class AddressText
{
    public const string Placeholder = "<address>";

    public static string Hide(string text)
    {
        // IPv6 first: it may end in the dotted form of an IPv4 address.
        if (text.Contains(':', StringComparison.Ordinal))
        {
            string whole = text;
            text = V6().Replace(whole, match => HIDE_V6(whole, match));
        }

        return text.Contains('.', StringComparison.Ordinal) ? V4().Replace(text, Placeholder) : text;
    }

    // Four numbers of 0-255, so that "14.4.5" stays; a port goes with them.
    [GeneratedRegex(@"(?<![0-9]\.?)(?:(?:25[0-5]|2[0-4][0-9]|1?[0-9]?[0-9])\.){3}(?:25[0-5]|2[0-4][0-9]|1?[0-9]?[0-9])(?::[0-9]{1,5})?(?![0-9]|\.[0-9])")]
    private static partial Regex V4();

    // "[address]:port", or a whole run of the characters an address is made of. What it is, the parser decides.
    [GeneratedRegex(@"\[(?<in>[0-9A-Fa-f.]*:[0-9A-Fa-f:.]*(?:%[\w-]+)?)\](?::[0-9]{1,5})?|[0-9A-Fa-f.]*:[0-9A-Fa-f:.]*(?:%[\w-]+)?")]
    private static partial Regex V6();

    private static string HIDE_V6(string text, Match match)
    {
        if (match.Groups["in"] is { Success: true } inside)
        {
            return IS_V6(inside.ValueSpan) ? Placeholder : match.Value;
        }

        // The run is part of a longer word ("Type::Add"): not an address.
        int start = match.Index;
        int end = start + match.Length;
        if (end < text.Length && IS_WORD(text[end]))
        {
            return match.Value;
        }

        ReadOnlySpan<char> run = match.ValueSpan;

        // Punctuation of the sentence around the address: "from ::1: reset", "peer is fe80::1."
        int length = run.Length;
        while (length > 0 && (run[length - 1] == '.' || (run[length - 1] == ':' && !run[..length].EndsWith("::", StringComparison.Ordinal))))
        {
            length--;
        }

        // A run that begins inside a word ("source:2001:db8::1") starts after its first ':', as does one with a
        // single ':' in front.
        bool inWord = start > 0 && IS_WORD(text[start - 1]);
        int skip = inWord || (run.Length > 1 && run[0] == ':' && run[1] != ':') ? run.IndexOf(':') + 1 : 0;
        if (length <= skip || !IS_V6(run[skip..length]))
        {
            return match.Value;
        }

        return string.Concat(run[..skip], Placeholder, run[length..]);
    }

    private static bool IS_WORD(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static bool IS_V6(ReadOnlySpan<char> text)
        => IPAddress.TryParse(text, out IPAddress? address) && address.AddressFamily == AddressFamily.InterNetworkV6;
}
