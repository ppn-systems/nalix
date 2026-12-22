// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Buffers.Text;
using System.Runtime.CompilerServices;
using Nalix.Environment.Hashing;

namespace Nalix.Network.Internal.WebSockets;

/// <summary>
/// Zero-allocation parser for HTTP/1.1 WebSocket upgrade and minimal HTTP requests (a repeated
/// <c>Sec-WebSocket-Protocol</c> field is the one case that allocates, to join its values).
/// </summary>
internal static class WebSocketUpgradeParser
{
    private static ReadOnlySpan<byte> DoubleCrlf => "\r\n\r\n"u8;
    private static ReadOnlySpan<byte> Crlf => "\r\n"u8;

    // Header keys
    private static ReadOnlySpan<byte> HostKey => "host:"u8;
    private static ReadOnlySpan<byte> UpgradeKey => "upgrade:"u8;
    private static ReadOnlySpan<byte> ConnectionKey => "connection:"u8;
    private static ReadOnlySpan<byte> SecWebSocketVersionKey => "sec-websocket-version:"u8;
    private static ReadOnlySpan<byte> SecWebSocketKeyKey => "sec-websocket-key:"u8;
    private static ReadOnlySpan<byte> OriginKey => "origin:"u8;
    private static ReadOnlySpan<byte> SecWebSocketProtocolKey => "sec-websocket-protocol:"u8;
    private static ReadOnlySpan<byte> CfConnectingIpKey => "cf-connecting-ip:"u8;
    private static ReadOnlySpan<byte> XRealIpKey => "x-real-ip:"u8;
    private static ReadOnlySpan<byte> XForwardedForKey => "x-forwarded-for:"u8;
    private static ReadOnlySpan<byte> ContentLengthKey => "content-length:"u8;
    private static ReadOnlySpan<byte> ContentTypeKey => "content-type:"u8;
    private static ReadOnlySpan<byte> AuthorizationKey => "authorization:"u8;
    private static ReadOnlySpan<byte> TransferEncodingKey => "transfer-encoding:"u8;

    // Header expected values
    private static ReadOnlySpan<byte> UpgradeWebSocketValue => "websocket"u8;
    private static ReadOnlySpan<byte> ConnectionUpgradeValue => "upgrade"u8;
    private static ReadOnlySpan<byte> Version13Value => "13"u8;
    private static ReadOnlySpan<byte> Http11Version => "HTTP/1.1"u8;
    private static ReadOnlySpan<byte> Http10Version => "HTTP/1.0"u8;
    private static ReadOnlySpan<byte> GetMethod => "GET"u8;
    private static ReadOnlySpan<byte> PostMethod => "POST"u8;

    // RFC 6455 magic string
    private static ReadOnlySpan<byte> MagicString => "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"u8;

    /// <summary>
    /// Parses an HTTP/1.1 request to extract WebSocket upgrade and minimal HTTP headers.
    /// </summary>
    /// <param name="buffer">The received bytes containing the HTTP request.</param>
    /// <returns>A parsed result indicating success or failure and the extracted values.</returns>
    public static WebSocketUpgradeResult Parse(ReadOnlySpan<byte> buffer)
    {
        int headerEnd = buffer.IndexOf(DoubleCrlf);
        if (headerEnd < 0)
        {
            return new WebSocketUpgradeResult { IsValid = false, IsHeaderComplete = false }; // Not complete yet
        }

        int totalBytesConsumed = headerEnd + 4; // Including \r\n\r\n
        ReadOnlySpan<byte> headersSpan = buffer[..headerEnd];

        // 1. Parse Request Line. A request with no header fields has no CRLF before the blank line.
        int firstLineEnd = headersSpan.IndexOf(Crlf);
        if (firstLineEnd < 0)
        {
            firstLineEnd = headersSpan.Length;
        }

        if (!TryParseRequestLine(headersSpan[..firstLineEnd], out RequestLine requestLine))
        {
            return new WebSocketUpgradeResult { IsValid = false, IsHeaderComplete = true, IsMalformed = true, BytesConsumed = totalBytesConsumed };
        }

        // 2. Parse Headers. The fields read before a malformed one are still reported.
        headersSpan = firstLineEnd < headersSpan.Length ? headersSpan[(firstLineEnd + 2)..] : default;
        bool isMalformed = !TryParseHeaders(headersSpan, out HeaderFields fields);

        // Reject non-zero request body on non-POST requests (GET/OPTIONS) or on WebSocket upgrade requests.
        if (fields.ContentLength > 0 && (!requestLine.Method.SequenceEqual(PostMethod) || fields.HasUpgrade || fields.HasSecWebSocketKey))
        {
            isMalformed = true;
        }

        return new WebSocketUpgradeResult
        {
            IsValid = !isMalformed && IsUpgradeRequest(in requestLine, in fields),
            IsHeaderComplete = true,
            IsMalformed = isMalformed,
            ContentLength = fields.ContentLength,
            SecWebSocketKey = fields.SecWebSocketKey,
            Path = requestLine.Path,
            Query = requestLine.Query,
            Origin = fields.Origin,
            SubProtocol = fields.SubProtocol,
            HttpMethod = requestLine.Method,
            ContentType = fields.ContentType,
            CfConnectingIp = fields.CfConnectingIp,
            XRealIp = fields.XRealIp,
            XForwardedFor = fields.XForwardedFor,
            Authorization = fields.Authorization,
            BytesConsumed = totalBytesConsumed,
            HasUnsupportedVersion = fields.HasUnsupportedVersion
        };
    }

    /// <summary>
    /// Splits <c>method SP request-target SP HTTP-version</c>. Returns <see langword="false"/> when the line is malformed.
    /// </summary>
    private static bool TryParseRequestLine(ReadOnlySpan<byte> line, out RequestLine requestLine)
    {
        requestLine = default;

        if (line.IsEmpty || ContainsInvalidRequestLineChars(line))
        {
            return false;
        }

        int methodEnd = line.IndexOf((byte)' ');
        if (methodEnd <= 0)
        {
            return false;
        }

        ReadOnlySpan<byte> method = line[..methodEnd];
        if (!IsValidHeaderKey(method))
        {
            return false;
        }

        ReadOnlySpan<byte> remaining = line[(methodEnd + 1)..];
        int targetEnd = remaining.IndexOf((byte)' ');
        if (targetEnd <= 0)
        {
            return false;
        }

        ReadOnlySpan<byte> httpVersion = remaining[(targetEnd + 1)..];
        bool isHttp11 = httpVersion.SequenceEqual(Http11Version);
        if (!isHttp11 && !httpVersion.SequenceEqual(Http10Version))
        {
            return false;
        }

        if (!TryParseTarget(remaining[..targetEnd], out ReadOnlySpan<byte> path, out ReadOnlySpan<byte> query))
        {
            return false;
        }

        requestLine = new RequestLine { Method = method, Path = path, Query = query, IsHttp11 = isHttp11 };
        return true;
    }

    /// <summary>
    /// Splits a request target into its path and query. Returns <see langword="false"/> when the target is neither in
    /// origin-form nor an absolute http/https URI.
    /// </summary>
    private static bool TryParseTarget(ReadOnlySpan<byte> rawTarget, out ReadOnlySpan<byte> path, out ReadOnlySpan<byte> query)
    {
        // RFC 9112 3.2.2: a server MUST accept the absolute-form ("GET http://host/path HTTP/1.1"), and RFC 6455 4.2.1
        // allows an absolute http/https URI for the handshake. Route on its path and query, as for the origin-form.
        bool isAbsoluteForm = TRY_GET_ABSOLUTE_FORM_TARGET(rawTarget, out ReadOnlySpan<byte> target);
        if (!isAbsoluteForm)
        {
            target = rawTarget;
        }

        int querySeparator = target.IndexOf((byte)'?');
        path = querySeparator >= 0 ? target[..querySeparator] : target;
        query = querySeparator >= 0 ? target[(querySeparator + 1)..] : default;
        if (isAbsoluteForm && path.IsEmpty)
        {
            // "http://host" and "http://host?q" name the root.
            path = "/"u8;
        }

        return !path.IsEmpty && path[0] == (byte)'/';
    }

    /// <summary>
    /// Reads every header line into <paramref name="fields"/>. Returns <see langword="false"/> at the first malformed
    /// line, leaving the fields read before it.
    /// </summary>
    private static bool TryParseHeaders(ReadOnlySpan<byte> headers, out HeaderFields fields)
    {
        fields = default;
        Span<byte> lowerKeyBuffer = stackalloc byte[128]; // Max expected header key length

        while (headers.Length > 0)
        {
            int lineEnd = headers.IndexOf(Crlf);
            ReadOnlySpan<byte> line = lineEnd >= 0 ? headers[..lineEnd] : headers;

            int colonIndex = line.IndexOf((byte)':');
            if (colonIndex <= 0)
            {
                return false;
            }

            // RFC 9112 §5.1 / §5.2: Reject whitespace before colon, obs-fold, or invalid token chars in field-name.
            ReadOnlySpan<byte> key = line[..colonIndex];
            ReadOnlySpan<byte> rawValue = line[(colonIndex + 1)..];
            if (key.Length > lowerKeyBuffer.Length || !IsValidHeaderKey(key) || ContainsInvalidHeaderValueChars(rawValue))
            {
                return false;
            }

            Span<byte> lowerKey = lowerKeyBuffer[..key.Length];
            ToLowerAscii(key, lowerKey);

            if (!fields.TryApply(lowerKey, TrimSpace(rawValue), headers))
            {
                return false;
            }

            if (lineEnd < 0)
            {
                break;
            }
            headers = headers[(lineEnd + 2)..];
        }

        return true;
    }

    /// <summary>
    /// Whether all required fields are present for a WebSocket upgrade.
    /// </summary>
    private static bool IsUpgradeRequest(in RequestLine requestLine, in HeaderFields fields)
        => requestLine.IsHttp11 &&
           requestLine.Method.SequenceEqual(GetMethod) &&
           fields.HasHost &&
           fields.ContentLength == 0 &&
           fields.HasUpgrade &&
           fields.HasConnection &&
           fields.HasVersion &&
           IsValidSecWebSocketKey(fields.SecWebSocketKey);

    /// <summary>
    /// Computes the Sec-WebSocket-Accept key required for the handshake response.
    /// </summary>
    /// <param name="clientKey">The Sec-WebSocket-Key from the client request (must be 24 bytes).</param>
    /// <param name="destination">The destination span for the base64 encoded result.</param>
    /// <returns>The number of bytes written to the destination, or 0 if failed.</returns>
    public static int ComputeAcceptKey(ReadOnlySpan<byte> clientKey, Span<byte> destination)
    {
        if (clientKey.Length != 24)
        {
            return 0;
        }

        Span<byte> combined = stackalloc byte[60]; // 24 bytes key + 36 bytes magic string
        clientKey.CopyTo(combined);
        MagicString.CopyTo(combined[24..]);

        Span<byte> hash = stackalloc byte[Sha1.HashSize];
        Sha1.HashData(combined, hash);

        _ = Base64.EncodeToUtf8(hash, destination, out _, out int bytesWritten);
        return bytesWritten;
    }

    /// <summary>
    /// RFC 6455 section 4.2.1: the key is the base64 encoding of a 16-byte nonce, which is always 22 base64
    /// characters followed by <c>==</c>.
    /// </summary>
    private static bool IsValidSecWebSocketKey(ReadOnlySpan<byte> key)
    {
        if (key.Length != 24 || key[22] != (byte)'=' || key[23] != (byte)'=')
        {
            return false;
        }

        for (int i = 0; i < 22; i++)
        {
            if (!IsBase64Char(key[i]))
            {
                return false;
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsBase64Char(byte b) =>
        b is (>= (byte)'A' and <= (byte)'Z')
          or (>= (byte)'a' and <= (byte)'z')
          or (>= (byte)'0' and <= (byte)'9')
          or (byte)'+' or (byte)'/';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ToLowerAscii(ReadOnlySpan<byte> source, Span<byte> destination)
    {
        for (int i = 0; i < source.Length; i++)
        {
            byte c = source[i];
            destination[i] = (c >= 'A' && c <= 'Z') ? (byte)(c + 32) : c;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ContainsIgnoreCase(ReadOnlySpan<byte> source, ReadOnlySpan<byte> target)
    {
        if (source.Length < target.Length)
        {
            return false;
        }

        int limit = source.Length - target.Length;
        for (int i = 0; i <= limit; i++)
        {
            bool match = true;
            for (int j = 0; j < target.Length; j++)
            {
                byte c = source[i + j];
                if (c is >= (byte)'A' and <= (byte)'Z')
                {
                    c = (byte)(c + 32);
                }

                if (c != target[j])
                {
                    match = false;
                    break;
                }
            }

            if (match)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Joins <paramref name="first"/> with the non-empty values of every <paramref name="lowerKey"/> field in
    /// <paramref name="remaining"/>, separated by <c>", "</c>. The only allocation of the parser, made when a client
    /// repeats the field.
    /// </summary>
    private static byte[] JoinRepeatedField(ReadOnlySpan<byte> first, ReadOnlySpan<byte> remaining, ReadOnlySpan<byte> lowerKey)
    {
        int length = first.Length;
        ReadOnlySpan<byte> rest = remaining;
        while (TryReadNextFieldValue(ref rest, lowerKey, out ReadOnlySpan<byte> value))
        {
            length += 2 + value.Length;
        }

        byte[] joined = new byte[length];
        first.CopyTo(joined);
        int offset = first.Length;

        rest = remaining;
        while (TryReadNextFieldValue(ref rest, lowerKey, out ReadOnlySpan<byte> value))
        {
            joined[offset++] = (byte)',';
            joined[offset++] = (byte)' ';
            value.CopyTo(joined.AsSpan(offset));
            offset += value.Length;
        }

        return joined;
    }

    /// <summary>
    /// Advances <paramref name="source"/> past the next header line named <paramref name="lowerKey"/> (compared
    /// ignoring case) whose trimmed value is not empty.
    /// </summary>
    private static bool TryReadNextFieldValue(ref ReadOnlySpan<byte> source, ReadOnlySpan<byte> lowerKey, out ReadOnlySpan<byte> value)
    {
        while (!source.IsEmpty)
        {
            int lineEnd = source.IndexOf(Crlf);
            ReadOnlySpan<byte> line = lineEnd >= 0 ? source[..lineEnd] : source;
            source = lineEnd >= 0 ? source[(lineEnd + 2)..] : default;

            int colonIndex = line.IndexOf((byte)':');
            if (System.Text.Ascii.EqualsIgnoreCase(line[..Math.Max(colonIndex, 0)], lowerKey))
            {
                value = TrimSpace(line[(colonIndex + 1)..]);
                if (!value.IsEmpty)
                {
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<byte> TrimSpace(ReadOnlySpan<byte> source)
    {
        int start = 0;
        while (start < source.Length && (source[start] == (byte)' ' || source[start] == (byte)'\t'))
        {
            start++;
        }

        int end = source.Length - 1;
        while (end >= start && (source[end] == (byte)' ' || source[end] == (byte)'\t'))
        {
            end--;
        }

        return source.Slice(start, end - start + 1);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ContainsInvalidRequestLineChars(ReadOnlySpan<byte> requestLine)
    {
        for (int i = 0; i < requestLine.Length; i++)
        {
            byte b = requestLine[i];
            if (b is < 0x20 or >= 0x7F)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Returns the part of an absolute-form request target after <c>http://</c> or <c>https://</c> and its authority:
    /// the path and query, which may be empty. Returns <see langword="false"/> for any other target, and for a target
    /// whose authority is empty, which is malformed.
    /// </summary>
    private static bool TRY_GET_ABSOLUTE_FORM_TARGET(ReadOnlySpan<byte> rawTarget, out ReadOnlySpan<byte> target)
    {
        target = default;
        ReadOnlySpan<byte> rest;
        if (rawTarget.Length > 7 && System.Text.Ascii.EqualsIgnoreCase(rawTarget[..7], "http://"u8))
        {
            rest = rawTarget[7..];
        }
        else if (rawTarget.Length > 8 && System.Text.Ascii.EqualsIgnoreCase(rawTarget[..8], "https://"u8))
        {
            rest = rawTarget[8..];
        }
        else
        {
            return false;
        }

        int authorityEnd = rest.IndexOfAny((byte)'/', (byte)'?');
        if (authorityEnd == 0)
        {
            return false;
        }

        target = authorityEnd < 0 ? default : rest[authorityEnd..];
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsValidHeaderKey(ReadOnlySpan<byte> key)
    {
        if (key.IsEmpty)
        {
            return false;
        }

        for (int i = 0; i < key.Length; i++)
        {
            byte b = key[i];
            if (!IsHttpTokenChar(b))
            {
                return false;
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsHttpTokenChar(byte b) =>
        b is (>= (byte)'a' and <= (byte)'z')
          or (>= (byte)'A' and <= (byte)'Z')
          or (>= (byte)'0' and <= (byte)'9')
          or (byte)'-' or (byte)'_' or (byte)'.'
          or (byte)'!' or (byte)'#' or (byte)'$'
          or (byte)'%' or (byte)'&' or (byte)'\''
          or (byte)'*' or (byte)'+' or (byte)'^'
          or (byte)'`' or (byte)'|' or (byte)'~';

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool ContainsInvalidHeaderValueChars(ReadOnlySpan<byte> value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            byte b = value[i];
            if ((b < 0x20 && b != (byte)'\t') || b == 0x7F)
            {
                return true;
            }
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsAllAsciiDigits(ReadOnlySpan<byte> value)
    {
        if (value.IsEmpty)
        {
            return false;
        }

        for (int i = 0; i < value.Length; i++)
        {
            if ((uint)(value[i] - (byte)'0') > 9)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Whether the comma-separated field value <paramref name="list"/> has an element equal to the lower-case
    /// <paramref name="token"/>, ignoring ASCII case. RFC 6455 section 4.2.1 asks for the <c>websocket</c> keyword in
    /// <c>Upgrade</c> and the <c>Upgrade</c> token in <c>Connection</c>: a value that only contains the text inside
    /// a longer element (<c>Connection: x-upgrade</c>) does not qualify.
    /// </summary>
    private static bool ContainsListToken(ReadOnlySpan<byte> list, ReadOnlySpan<byte> token)
    {
        while (true)
        {
            int comma = list.IndexOf((byte)',');
            ReadOnlySpan<byte> element = TrimSpace(comma < 0 ? list : list[..comma]);
            if (element.Length == token.Length && ContainsIgnoreCase(element, token))
            {
                return true;
            }

            if (comma < 0)
            {
                return false;
            }

            list = list[(comma + 1)..];
        }
    }

    /// <summary>
    /// The parts of a well-formed request line, as slices of the request.
    /// </summary>
    private readonly ref struct RequestLine
    {
        public bool IsHttp11 { get; init; }
        public ReadOnlySpan<byte> Path { get; init; }
        public ReadOnlySpan<byte> Query { get; init; }
        public ReadOnlySpan<byte> Method { get; init; }
    }

    /// <summary>
    /// The header fields this server reads, collected one line at a time. Values are slices of the request, except a
    /// joined <see cref="SubProtocol"/>.
    /// </summary>
    private ref struct HeaderFields
    {
        public bool HasHost;
        public bool HasUpgrade;
        public bool HasConnection;
        public bool HasVersion;
        public bool HasUnsupportedVersion;
        public bool HasSecWebSocketKey;
        public int ContentLength;

        public ReadOnlySpan<byte> SecWebSocketKey;
        public ReadOnlySpan<byte> Origin;
        public ReadOnlySpan<byte> SubProtocol;
        public ReadOnlySpan<byte> ContentType;
        public ReadOnlySpan<byte> CfConnectingIp;
        public ReadOnlySpan<byte> XRealIp;
        public ReadOnlySpan<byte> XForwardedFor;
        public ReadOnlySpan<byte> Authorization;

        private bool _hasOrigin;
        private bool _hasContentLength;
        private bool _hasContentType;
        private bool _hasCfConnectingIp;
        private bool _hasXRealIp;
        private bool _hasXForwardedFor;
        private bool _hasAuthorization;
        private bool _subProtocolJoined;

        /// <summary>
        /// Records one field; a field this server does not read is ignored. Returns <see langword="false"/> when the
        /// field makes the request malformed.
        /// </summary>
        /// <param name="lowerKey">The field name in lower case.</param>
        /// <param name="value">The trimmed field value.</param>
        /// <param name="remaining">The header lines from this field on, to join a repeated sub-protocol field.</param>
        public bool TryApply(scoped ReadOnlySpan<byte> lowerKey, ReadOnlySpan<byte> value, ReadOnlySpan<byte> remaining)
        {
            if (lowerKey.SequenceEqual(HostKey[..^1])) // Exclude colon
            {
                return !value.IsEmpty && TrySetOnce(ref HasHost);
            }

            if (lowerKey.SequenceEqual(UpgradeKey[..^1]))
            {
                HasUpgrade |= ContainsListToken(value, UpgradeWebSocketValue);
                return true;
            }

            if (lowerKey.SequenceEqual(ConnectionKey[..^1]))
            {
                HasConnection |= ContainsListToken(value, ConnectionUpgradeValue);
                return true;
            }

            if (lowerKey.SequenceEqual(SecWebSocketVersionKey[..^1]))
            {
                return this.TryApplyVersion(value);
            }

            if (lowerKey.SequenceEqual(SecWebSocketKeyKey[..^1]))
            {
                return !value.IsEmpty && TrySetOnce(ref HasSecWebSocketKey, ref SecWebSocketKey, value);
            }

            if (lowerKey.SequenceEqual(OriginKey[..^1]))
            {
                return TrySetOnce(ref _hasOrigin, ref Origin, value);
            }

            if (lowerKey.SequenceEqual(SecWebSocketProtocolKey[..^1]))
            {
                this.ApplySubProtocol(value, remaining);
                return true;
            }

            if (lowerKey.SequenceEqual(CfConnectingIpKey[..^1]))
            {
                return !value.IsEmpty && TrySetOnce(ref _hasCfConnectingIp, ref CfConnectingIp, value);
            }

            if (lowerKey.SequenceEqual(XRealIpKey[..^1]))
            {
                return !value.IsEmpty && TrySetOnce(ref _hasXRealIp, ref XRealIp, value);
            }

            if (lowerKey.SequenceEqual(XForwardedForKey[..^1]))
            {
                return !value.IsEmpty && TrySetOnce(ref _hasXForwardedFor, ref XForwardedFor, value);
            }

            if (lowerKey.SequenceEqual(ContentLengthKey[..^1]))
            {
                return this.TryApplyContentLength(value);
            }

            if (lowerKey.SequenceEqual(ContentTypeKey[..^1]))
            {
                return TrySetOnce(ref _hasContentType, ref ContentType, value);
            }

            if (lowerKey.SequenceEqual(AuthorizationKey[..^1]))
            {
                return TrySetOnce(ref _hasAuthorization, ref Authorization, value);
            }

            // Strict constraint: Transfer-Encoding (e.g. chunked) is never allowed.
            return !lowerKey.SequenceEqual(TransferEncodingKey[..^1]);
        }

        private bool TryApplyVersion(ReadOnlySpan<byte> value)
        {
            if (HasVersion || HasUnsupportedVersion)
            {
                return false;
            }

            // RFC 6455 section 4.4: another version is a well-formed request this server cannot serve. It is
            // answered with 426 and the supported version, not rejected as a malformed request.
            if (value.SequenceEqual(Version13Value))
            {
                HasVersion = true;
            }
            else
            {
                HasUnsupportedVersion = true;
            }

            return true;
        }

        private void ApplySubProtocol(ReadOnlySpan<byte> value, ReadOnlySpan<byte> remaining)
        {
            // RFC 6455 §11.3.4: the field may appear more than once, which means the same as one field
            // listing every value. The first repeat joins this and every later line in one pass.
            if (SubProtocol.IsEmpty)
            {
                SubProtocol = value;
            }
            else if (!_subProtocolJoined && !value.IsEmpty)
            {
                SubProtocol = JoinRepeatedField(SubProtocol, remaining, SecWebSocketProtocolKey[..^1]);
                _subProtocolJoined = true;
            }
        }

        private bool TryApplyContentLength(ReadOnlySpan<byte> value)
        {
            // RFC 9112 §6.3 & RFC 9110 §8.6: Reject duplicate Content-Length or non-DIGIT characters (e.g. +10, -0).
            if (_hasContentLength ||
                !IsAllAsciiDigits(value) ||
                !Utf8Parser.TryParse(value, out int parsedLen, out int consumed) ||
                consumed != value.Length ||
                parsedLen < 0)
            {
                return false;
            }

            _hasContentLength = true;
            ContentLength = parsedLen;
            return true;
        }

        private static bool TrySetOnce(ref bool seen)
        {
            if (seen)
            {
                return false;
            }

            seen = true;
            return true;
        }

        private static bool TrySetOnce(ref bool seen, ref ReadOnlySpan<byte> field, ReadOnlySpan<byte> value)
        {
            if (!TrySetOnce(ref seen))
            {
                return false;
            }

            field = value;
            return true;
        }
    }
}
