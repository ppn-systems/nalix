// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Text;
using Nalix.Environment.Hashing;
using Nalix.Network.Internal.WebSockets;
using Xunit;

namespace Nalix.Network.Tests.Internal.WebSockets;

public sealed class WebSocketUpgradeParserTests
{
    [Fact]
    public void Parse_WithForwardedHeaders_ExtractsClientIpHeaders()
    {
        byte[] request = Encoding.ASCII.GetBytes(
            "GET /ws/ HTTP/1.1\r\n" +
            "Host: example.com\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            "Sec-WebSocket-Version: 13\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
            "CF-Connecting-IP: 203.0.113.10\r\n" +
            "X-Real-IP: 203.0.113.11\r\n" +
            "X-Forwarded-For: 203.0.113.12, 10.0.0.1\r\n" +
            "\r\n");

        WebSocketUpgradeResult result = WebSocketUpgradeParser.Parse(request);

        Assert.True(result.IsValid);
        Assert.True(result.IsHeaderComplete);
        Assert.False(result.IsMalformed);
        Assert.Equal("203.0.113.10", Encoding.ASCII.GetString(result.CfConnectingIp));
        Assert.Equal("203.0.113.11", Encoding.ASCII.GetString(result.XRealIp));
        Assert.Equal("203.0.113.12, 10.0.0.1", Encoding.ASCII.GetString(result.XForwardedFor));
    }

    [Theory]
    [InlineData("http://example.com/ws/?room=1", "/ws/", "room=1")]
    [InlineData("HTTPS://example.com:8443/healthz", "/healthz", "")]
    [InlineData("http://example.com", "/", "")]
    [InlineData("http://example.com?x=2", "/", "x=2")]
    public void Parse_AbsoluteFormTarget_UsesItsPathAndQuery(string target, string expectedPath, string expectedQuery)
    {
        byte[] request = Encoding.ASCII.GetBytes(
            $"GET {target} HTTP/1.1\r\n" +
            "Host: example.com\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            "Sec-WebSocket-Version: 13\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
            "\r\n");

        WebSocketUpgradeResult result = WebSocketUpgradeParser.Parse(request);

        // RFC 9112 3.2.2: a server MUST accept the absolute-form; it used to be answered 400 as malformed.
        Assert.False(result.IsMalformed);
        Assert.True(result.IsValid);
        Assert.Equal(expectedPath, Encoding.ASCII.GetString(result.Path));
        Assert.Equal(expectedQuery, Encoding.ASCII.GetString(result.Query));
    }

    [Theory]
    [InlineData("http:///ws/")]
    [InlineData("ftp://example.com/ws/")]
    [InlineData("ws/")]
    public void Parse_TargetThatIsNeitherOriginNorHttpAbsoluteForm_IsMalformed(string target)
    {
        byte[] request = Encoding.ASCII.GetBytes(
            $"GET {target} HTTP/1.1\r\n" +
            "Host: example.com\r\n" +
            "\r\n");

        Assert.True(WebSocketUpgradeParser.Parse(request).IsMalformed);
    }

    [Theory]
    [InlineData("websocket", "Upgrade", true)]
    [InlineData("WebSocket", "keep-alive, Upgrade", true)]
    [InlineData("h2c, websocket", "upgrade ,keep-alive", true)]
    [InlineData("notwebsocket", "Upgrade", false)]
    [InlineData("websocket2", "Upgrade", false)]
    [InlineData("websockex", "Upgrade", false)]
    [InlineData("websocket", "x-upgrade", false)]
    [InlineData("websocket", "keep-alive, upgrades", false)]
    public void Parse_UpgradeAndConnectionValues_MatchWholeListElementsOnly(string upgrade, string connection, bool expectedValid)
    {
        byte[] request = Encoding.ASCII.GetBytes(
            "GET /ws/ HTTP/1.1\r\n" +
            "Host: example.com\r\n" +
            $"Upgrade: {upgrade}\r\n" +
            $"Connection: {connection}\r\n" +
            "Sec-WebSocket-Version: 13\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
            "\r\n");

        WebSocketUpgradeResult result = WebSocketUpgradeParser.Parse(request);

        Assert.True(result.IsHeaderComplete);
        Assert.False(result.IsMalformed);
        Assert.Equal(expectedValid, result.IsValid);
    }

    [Fact]
    public void Parse_UpgradeWithoutHostHeader_IsNotValid()
    {
        // RFC 6455 section 4.2.1 (and RFC 9112 section 3.2): a handshake without a Host header must not be upgraded.
        byte[] request = Encoding.ASCII.GetBytes(
            "GET /ws/ HTTP/1.1\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            "Sec-WebSocket-Version: 13\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
            "\r\n");

        WebSocketUpgradeResult result = WebSocketUpgradeParser.Parse(request);

        Assert.True(result.IsHeaderComplete);
        Assert.False(result.IsValid);
    }

    [Fact]
    public void Parse_WithQueryAndContentHeaders_SplitsPathAndExtractsContentMetadata()
    {
        byte[] request = Encoding.ASCII.GetBytes(
            "POST /admin/kick?reason=spam HTTP/1.1\r\n" +
            "Host: example.com\r\n" +
            "Content-Type: application/json\r\n" +
            "Content-Length: 14\r\n" +
            "\r\n" +
            "{\"userId\":123}");

        WebSocketUpgradeResult result = WebSocketUpgradeParser.Parse(request);

        Assert.False(result.IsValid);
        Assert.True(result.IsHeaderComplete);
        Assert.False(result.IsMalformed);
        Assert.Equal("POST", Encoding.ASCII.GetString(result.HttpMethod));
        Assert.Equal("/admin/kick", Encoding.ASCII.GetString(result.Path));
        Assert.Equal("reason=spam", Encoding.ASCII.GetString(result.Query));
        Assert.Equal("application/json", Encoding.ASCII.GetString(result.ContentType));
        Assert.Equal(14, result.ContentLength);
    }

    [Fact]
    public void Parse_WithChunkedTransferEncoding_ReturnsMalformed()
    {
        byte[] request = Encoding.ASCII.GetBytes(
            "POST /webhook HTTP/1.1\r\n" +
            "Host: example.com\r\n" +
            "Transfer-Encoding: chunked\r\n" +
            "\r\n");

        WebSocketUpgradeResult result = WebSocketUpgradeParser.Parse(request);

        Assert.True(result.IsHeaderComplete);
        Assert.True(result.IsMalformed);
        Assert.False(result.IsValid);
    }

    [Fact]
    public void Parse_WithRepeatedSecWebSocketProtocolHeader_JoinsEveryValue()
    {
        // RFC 6455 section 11.3.4: the field may appear more than once, which means the same as one field listing
        // every value. Keeping only one line made the listener reject a client that offered its sub-protocol first.
        byte[] request = Encoding.ASCII.GetBytes(
            "GET /ws/ HTTP/1.1\r\n" +
            "Host: example.com\r\n" +
            "Sec-WebSocket-Protocol: chat\r\n" +
            "Sec-WebSocket-Protocol:\r\n" +
            "sec-websocket-protocol: superchat\r\n" +
            "Upgrade: websocket\r\n" +
            "SEC-WEBSOCKET-PROTOCOL:  nalix.v1 \r\n" +
            "Sec-WebSocket-Protocol: \r\n" +
            "Connection: Upgrade\r\n" +
            "Sec-WebSocket-Version: 13\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
            "\r\n");

        WebSocketUpgradeResult result = WebSocketUpgradeParser.Parse(request);

        Assert.True(result.IsValid);
        Assert.False(result.IsMalformed);
        Assert.Equal("chat, superchat, nalix.v1", Encoding.ASCII.GetString(result.SubProtocol));
    }

    [Fact]
    public void Parse_WithSingleSecWebSocketProtocolHeader_ReturnsItsValue()
    {
        byte[] request = Encoding.ASCII.GetBytes(
            "GET /ws/ HTTP/1.1\r\n" +
            "Host: example.com\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            "Sec-WebSocket-Version: 13\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
            "Sec-WebSocket-Protocol: chat, nalix.v1\r\n" +
            "\r\n");

        WebSocketUpgradeResult result = WebSocketUpgradeParser.Parse(request);

        Assert.True(result.IsValid);
        Assert.Equal("chat, nalix.v1", Encoding.ASCII.GetString(result.SubProtocol));
    }

    [Theory]
    [InlineData("Content-Length: 14\r\nContent-Length: 0\r\n")]
    [InlineData("Content-Length: 14\r\nContent-Length: 14\r\n")]
    [InlineData("Content-Length: +14\r\n")]
    [InlineData("Content-Length: -0\r\n")]
    public void Parse_WithDuplicateOrSignedContentLength_ReturnsMalformed(string clHeaders)
    {
        byte[] request = Encoding.ASCII.GetBytes(
            "POST /webhook HTTP/1.1\r\n" +
            "Host: example.com\r\n" +
            clHeaders +
            "\r\n");

        WebSocketUpgradeResult result = WebSocketUpgradeParser.Parse(request);

        Assert.True(result.IsHeaderComplete);
        Assert.True(result.IsMalformed);
        Assert.False(result.IsValid);
    }

    [Theory]
    [InlineData("Content-Length : 10\r\n")]
    [InlineData("Transfer-Encoding : chunked\r\n")]
    [InlineData("Transfer-Encoding\t: chunked\r\n")]
    [InlineData(" Content-Length: 10\r\n")]
    [InlineData("\tContent-Length: 10\r\n")]
    [InlineData("InvalidHeaderLineWithoutColon\r\n")]
    public void Parse_WithWhitespaceBeforeColonObsFoldOrMissingColon_ReturnsMalformed(string headerLine)
    {
        byte[] request = Encoding.ASCII.GetBytes(
            "POST /webhook HTTP/1.1\r\n" +
            "Host: example.com\r\n" +
            headerLine +
            "\r\n");

        WebSocketUpgradeResult result = WebSocketUpgradeParser.Parse(request);

        Assert.True(result.IsHeaderComplete);
        Assert.True(result.IsMalformed);
        Assert.False(result.IsValid);
    }

    [Theory]
    [InlineData("GET /healthz HTTP/1.1\nTransfer-Encoding: chunked\r\nHost: example.com\r\n\r\n")]
    [InlineData("GET /healthz HTTP/1.1\r\nHost: example.com\nTransfer-Encoding: chunked\r\n\r\n")]
    [InlineData("GET /healthz HTTP/1.1\r\nHost: example.com\rTransfer-Encoding: chunked\r\n\r\n")]
    [InlineData("GET /healthz \r\nHost: example.com\r\n\r\n")]
    [InlineData("GET /healthz HTTP/1.1 SMUGGLED\r\nHost: example.com\r\n\r\n")]
    [InlineData("GET /healthz HTTP/2.0\r\nHost: example.com\r\n\r\n")]
    public void Parse_WithBareCrLfOrMalformedRequestLine_ReturnsMalformed(string rawRequest)
    {
        byte[] request = Encoding.ASCII.GetBytes(rawRequest);

        WebSocketUpgradeResult result = WebSocketUpgradeParser.Parse(request);

        Assert.True(result.IsHeaderComplete);
        Assert.True(result.IsMalformed);
        Assert.False(result.IsValid);
    }

    [Theory]
    [InlineData("GET /healthz HTTP/1.0\r\n\r\n", "GET", "/healthz")]
    [InlineData("OPTIONS / HTTP/1.0\r\n\r\n", "OPTIONS", "/")]
    public void Parse_WithRequestLineAndNoHeaders_ReturnsCompleteRequest(string rawRequest, string method, string path)
    {
        byte[] request = Encoding.ASCII.GetBytes(rawRequest);

        WebSocketUpgradeResult result = WebSocketUpgradeParser.Parse(request);

        Assert.True(result.IsHeaderComplete);
        Assert.False(result.IsMalformed);
        Assert.False(result.IsValid);
        Assert.Equal(request.Length, result.BytesConsumed);
        Assert.Equal(method, Encoding.ASCII.GetString(result.HttpMethod));
        Assert.Equal(path, Encoding.ASCII.GetString(result.Path));
    }

    [Fact]
    public void Parse_WithEmptyRequestLine_ReturnsMalformed()
    {
        byte[] request = Encoding.ASCII.GetBytes("\r\n\r\nGET / HTTP/1.0\r\n\r\n");

        WebSocketUpgradeResult result = WebSocketUpgradeParser.Parse(request);

        Assert.True(result.IsHeaderComplete);
        Assert.True(result.IsMalformed);
    }

    [Fact]
    public void Parse_WithOversizedHeaderKey_ReturnsMalformed()
    {
        string longKey = new('X', 129);
        byte[] request = Encoding.ASCII.GetBytes(
            "GET /healthz HTTP/1.1\r\n" +
            "Host: example.com\r\n" +
            $"{longKey}: value\r\n" +
            "\r\n");

        WebSocketUpgradeResult result = WebSocketUpgradeParser.Parse(request);

        Assert.True(result.IsHeaderComplete);
        Assert.True(result.IsMalformed);
    }

    [Theory]
    [InlineData("dGhlIHNhbXBsZSBub25jZQ==", true)]
    [InlineData("AB+/cd09AB+/cd09AB+/cQ==", true)]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAA", false)]
    [InlineData("dGhlIHNhbXBsZSBub25jZQA=", false)]
    [InlineData("dGhlIHNhbXBsZSBub25jZQ=A", false)]
    [InlineData("dGhlIHNhbXBsZSBub25jZ===", false)]
    [InlineData("dGhlIHNhbXBsZSBub25j!Q==", false)]
    [InlineData("dGhlIHNhbXBsZSBub25jZQ=", false)]
    public void Parse_WithSecWebSocketKey_IsValidOnlyForBase64Of16Bytes(string key, bool expectedValid)
    {
        // RFC 6455 section 4.2.1: the key must decode from base64 to exactly 16 bytes.
        byte[] request = Encoding.ASCII.GetBytes(
            "GET /ws/ HTTP/1.1\r\n" +
            "Host: example.com\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            "Sec-WebSocket-Version: 13\r\n" +
            $"Sec-WebSocket-Key: {key}\r\n" +
            "\r\n");

        WebSocketUpgradeResult result = WebSocketUpgradeParser.Parse(request);

        Assert.True(result.IsHeaderComplete);
        Assert.False(result.IsMalformed);
        Assert.Equal(expectedValid, result.IsValid);
    }

    [Fact]
    public void Parse_WithNonZeroContentLengthOnGetOrUpgrade_ReturnsMalformed()
    {
        byte[] getWithBody = Encoding.ASCII.GetBytes(
            "GET /healthz HTTP/1.1\r\n" +
            "Host: example.com\r\n" +
            "Content-Length: 5\r\n" +
            "\r\n" +
            "hello");

        WebSocketUpgradeResult getResult = WebSocketUpgradeParser.Parse(getWithBody);
        Assert.True(getResult.IsMalformed);

        byte[] wsWithBody = Encoding.ASCII.GetBytes(
            "GET /ws/ HTTP/1.1\r\n" +
            "Host: example.com\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            "Sec-WebSocket-Version: 13\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
            "Content-Length: 5\r\n" +
            "\r\n" +
            "hello");

        WebSocketUpgradeResult wsResult = WebSocketUpgradeParser.Parse(wsWithBody);
        Assert.True(wsResult.IsMalformed);
        Assert.False(wsResult.IsValid);
    }

    [Theory]
    [InlineData("X-Forwarded-For: 1.1.1.1\r\nX-Forwarded-For: 2.2.2.2\r\n")]
    [InlineData("CF-Connecting-IP: 1.1.1.1\r\nCF-Connecting-IP: 2.2.2.2\r\n")]
    [InlineData("X-Real-IP: 1.1.1.1\r\nX-Real-IP: 2.2.2.2\r\n")]
    [InlineData("Origin: https://evil.com\r\nOrigin: https://allowed.com\r\n")]
    [InlineData("Host: a.com\r\nHost: b.com\r\n")]
    public void Parse_WithDuplicateSingletonOrForwardedHeaders_ReturnsMalformed(string duplicateHeaders)
    {
        byte[] request = Encoding.ASCII.GetBytes(
            "GET /ws/ HTTP/1.1\r\n" +
            (duplicateHeaders.StartsWith("Host:") ? string.Empty : "Host: example.com\r\n") +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            "Sec-WebSocket-Version: 13\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
            duplicateHeaders +
            "\r\n");

        WebSocketUpgradeResult result = WebSocketUpgradeParser.Parse(request);

        Assert.True(result.IsHeaderComplete);
        Assert.True(result.IsMalformed);
        Assert.False(result.IsValid);
    }

    [Theory]
    [InlineData("8")]
    [InlineData("12")]
    [InlineData("14")]
    public void Parse_UpgradeWithOtherWebSocketVersion_ReportsUnsupportedVersionInsteadOfMalformed(string version)
    {
        byte[] request = Encoding.ASCII.GetBytes(
            "GET /ws/ HTTP/1.1\r\n" +
            "Host: example.com\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            $"Sec-WebSocket-Version: {version}\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
            "\r\n");

        WebSocketUpgradeResult result = WebSocketUpgradeParser.Parse(request);

        Assert.True(result.IsHeaderComplete);
        Assert.False(result.IsMalformed);
        Assert.False(result.IsValid);
        Assert.True(result.HasUnsupportedVersion);
    }

    [Theory]
    [InlineData("Sec-WebSocket-Version: 13\r\nSec-WebSocket-Version: 13\r\n")]
    [InlineData("Sec-WebSocket-Version: 13\r\nSec-WebSocket-Version: 8\r\n")]
    [InlineData("Sec-WebSocket-Version: 8\r\nSec-WebSocket-Version: 13\r\n")]
    public void Parse_WithRepeatedWebSocketVersion_ReturnsMalformed(string versionHeaders)
    {
        byte[] request = Encoding.ASCII.GetBytes(
            "GET /ws/ HTTP/1.1\r\n" +
            "Host: example.com\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            versionHeaders +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
            "\r\n");

        WebSocketUpgradeResult result = WebSocketUpgradeParser.Parse(request);

        Assert.True(result.IsMalformed);
        Assert.False(result.IsValid);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData(" /ws/ HTTP/1.1")]
    [InlineData("G@T /ws/ HTTP/1.1")]
    [InlineData("GET /ws/")]
    [InlineData("GET  HTTP/1.1")]
    [InlineData("GET ?room=1 HTTP/1.1")]
    [InlineData("GET /w\u007Fs/ HTTP/1.1")]
    [InlineData("GET /w\u00E9s/ HTTP/1.1")]
    [InlineData("GET /w\ts/ HTTP/1.1")]
    public void Parse_WithInvalidRequestLine_ReturnsOnlyMalformedAndConsumedBytes(string requestLine)
    {
        byte[] request = Encoding.Latin1.GetBytes(requestLine + "\r\nHost: example.com\r\n\r\nextra");

        WebSocketUpgradeResult result = WebSocketUpgradeParser.Parse(request);

        Assert.True(result.IsHeaderComplete);
        Assert.True(result.IsMalformed);
        Assert.False(result.IsValid);
        Assert.Equal(request.Length - "extra".Length, result.BytesConsumed);
        Assert.True(result.HttpMethod.IsEmpty);
        Assert.True(result.Path.IsEmpty);
    }

    [Theory]
    [InlineData("Host:\r\n")]
    [InlineData("Host: example.com\r\nSec-WebSocket-Key: \r\n")]
    [InlineData("Host: example.com\r\nCF-Connecting-IP: \r\n")]
    [InlineData("Host: example.com\r\nX-Real-IP: \r\n")]
    [InlineData("Host: example.com\r\nX-Forwarded-For: \r\n")]
    [InlineData("Host: example.com\r\nContent-Length: \r\n")]
    [InlineData("Host: example.com\r\nContent-Length: 1x\r\n")]
    [InlineData("Host: example.com\r\nContent-Length: 2147483648\r\n")]
    [InlineData("Host: example.com\r\nX-Other: a\u0001b\r\n")]
    [InlineData("Host: example.com\r\nX-Other: a\u007Fb\r\n")]
    [InlineData("Host: example.com\r\n: value\r\n")]
    public void Parse_WithInvalidHeaderValue_ReturnsMalformed(string headers)
    {
        byte[] request = Encoding.ASCII.GetBytes("POST /webhook HTTP/1.1\r\n" + headers + "\r\n");

        WebSocketUpgradeResult result = WebSocketUpgradeParser.Parse(request);

        Assert.True(result.IsHeaderComplete);
        Assert.True(result.IsMalformed);
        Assert.False(result.IsValid);
    }

    [Theory]
    [InlineData("Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n")]
    [InlineData("Content-Type: text/plain\r\nContent-Type: text/plain\r\n")]
    [InlineData("Authorization: Bearer a\r\nAuthorization: Bearer b\r\n")]
    [InlineData("Origin:\r\nOrigin: https://a.com\r\n")]
    [InlineData("Content-Type:\r\nContent-Type: text/plain\r\n")]
    [InlineData("Authorization:\r\nAuthorization: Bearer b\r\n")]
    public void Parse_WithRepeatedSingletonHeader_ReturnsMalformed(string headers)
    {
        byte[] request = Encoding.ASCII.GetBytes("GET /webhook HTTP/1.1\r\nHost: example.com\r\n" + headers + "\r\n");

        WebSocketUpgradeResult result = WebSocketUpgradeParser.Parse(request);

        Assert.True(result.IsHeaderComplete);
        Assert.True(result.IsMalformed);
    }

    [Fact]
    public void Parse_WithEmptyOptionalHeadersAndLongestHeaderKey_IsNotMalformed()
    {
        string longestKey = new('X', 128);
        byte[] request = Encoding.ASCII.GetBytes(
            $"GET /webhook HTTP/1.1\r\nHost: example.com\r\nOrigin:\r\nContent-Type:\r\nAuthorization:\r\n{longestKey}: value\r\n\r\n");

        WebSocketUpgradeResult result = WebSocketUpgradeParser.Parse(request);

        Assert.True(result.IsHeaderComplete);
        Assert.False(result.IsMalformed);
    }

    [Theory]
    [InlineData("Upgrade: websocket\r\n")]
    [InlineData("Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n")]
    public void Parse_PostWithBodyAndUpgradeField_ReturnsMalformed(string header)
    {
        byte[] request = Encoding.ASCII.GetBytes(
            "POST /ws/ HTTP/1.1\r\nHost: example.com\r\n" + header + "Content-Length: 5\r\n\r\nhello");

        Assert.True(WebSocketUpgradeParser.Parse(request).IsMalformed);
    }

    [Theory]
    [InlineData("GET /ws/ HTTP/1.0")]
    [InlineData("POST /ws/ HTTP/1.1")]
    [InlineData("get /ws/ HTTP/1.1")]
    public void Parse_UpgradeWithOtherMethodOrHttp10_IsWellFormedButNotValid(string requestLine)
    {
        byte[] request = Encoding.ASCII.GetBytes(
            requestLine + "\r\nHost: example.com\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
            "Sec-WebSocket-Version: 13\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n\r\n");

        WebSocketUpgradeResult result = WebSocketUpgradeParser.Parse(request);

        Assert.False(result.IsMalformed);
        Assert.False(result.IsValid);
    }

    [Theory]
    [InlineData("")]
    [InlineData("GET /ws/ HTTP/1.1\r\nHost: example.com\r\n")]
    [InlineData("GET /ws/ HTTP/1.1\nHost: example.com\n\n")]
    public void Parse_WithoutEndOfHeaders_ReportsIncompleteInsteadOfMalformed(string partial)
    {
        WebSocketUpgradeResult result = WebSocketUpgradeParser.Parse(Encoding.ASCII.GetBytes(partial));

        Assert.False(result.IsHeaderComplete);
        Assert.False(result.IsMalformed);
        Assert.False(result.IsValid);
        Assert.Equal(0, result.BytesConsumed);
    }

    [Fact]
    public void FormatHttpResponseHeader_WithCrlfInContentType_SanitizesToPreventResponseSplitting()
    {
        System.Span<byte> dest = stackalloc byte[512];
        System.ReadOnlySpan<byte> maliciousContentType = "text/plain\r\nX-Injected-Header: pwned\r\n\r\n<script>"u8;

        int written = Nalix.Network.Listeners.Web.WebSocketListenerBase.FormatHttpResponseHeader(
            200,
            maliciousContentType,
            4,
            dest,
            allowAnyOrigin: true);

        string formatted = Encoding.ASCII.GetString(dest[..written]);
        Assert.Contains("Content-Type: text/plain\r\n", formatted);
        Assert.DoesNotContain("X-Injected-Header", formatted);
        Assert.DoesNotContain("<script>", formatted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FormatHttpResponseHeader_With204_OmitsContentLengthAndContentType(bool allowAnyOrigin)
    {
        System.Span<byte> dest = stackalloc byte[512];

        int written = Nalix.Network.Listeners.Web.WebSocketListenerBase.FormatHttpResponseHeader(
            204,
            "text/plain; charset=utf-8"u8,
            0,
            dest,
            allowAnyOrigin);

        string formatted = Encoding.ASCII.GetString(dest[..written]);
        string expected = allowAnyOrigin
            ? "HTTP/1.1 204 No Content\r\nAccess-Control-Allow-Origin: *\r\nConnection: close\r\n\r\n"
            : "HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n";
        Assert.Equal(expected, formatted);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FormatHttpResponseHeader_With304_OmitsContentLengthAndContentType(bool allowAnyOrigin)
    {
        System.Span<byte> dest = stackalloc byte[512];

        int written = Nalix.Network.Listeners.Web.WebSocketListenerBase.FormatHttpResponseHeader(
            304,
            "text/plain; charset=utf-8"u8,
            5,
            dest,
            allowAnyOrigin);

        string formatted = Encoding.ASCII.GetString(dest[..written]);
        string expected = allowAnyOrigin
            ? "HTTP/1.1 304 Not Modified\r\nAccess-Control-Allow-Origin: *\r\nConnection: close\r\n\r\n"
            : "HTTP/1.1 304 Not Modified\r\nConnection: close\r\n\r\n";
        Assert.Equal(expected, formatted);
    }

    [Theory]
    [InlineData(100)]
    [InlineData(101)]
    [InlineData(199)]
    public void FormatHttpResponseHeader_WithInformationalStatus_WritesInternalServerError(int statusCode)
    {
        System.Span<byte> dest = stackalloc byte[512];

        int written = Nalix.Network.Listeners.Web.WebSocketListenerBase.FormatHttpResponseHeader(
            statusCode,
            "text/plain; charset=utf-8"u8,
            2,
            dest,
            allowAnyOrigin: false);

        string formatted = Encoding.ASCII.GetString(dest[..written]);
        Assert.StartsWith("HTTP/1.1 500 Internal Server Error\r\n", formatted);
        Assert.Contains("Content-Length: 2\r\n", formatted);
    }

    [Theory]
    [InlineData(302)]
    [InlineData(418)]
    [InlineData(502)]
    public void FormatHttpResponseHeader_WithStatusWithoutKnownReason_WritesEmptyReasonPhrase(int statusCode)
    {
        System.Span<byte> dest = stackalloc byte[512];

        int written = Nalix.Network.Listeners.Web.WebSocketListenerBase.FormatHttpResponseHeader(
            statusCode,
            "text/plain; charset=utf-8"u8,
            0,
            dest,
            allowAnyOrigin: false);

        string formatted = Encoding.ASCII.GetString(dest[..written]);
        Assert.StartsWith($"HTTP/1.1 {statusCode} \r\nContent-Type: ", formatted);
    }

    [Fact]
    public void ComputeAcceptKey_WithRfc6455SampleKey_ReturnsExpectedAcceptKey()
    {
        ReadOnlySpan<byte> clientKey = "dGhlIHNhbXBsZSBub25jZQ=="u8;
        ReadOnlySpan<byte> expectedAccept = "s3pPLMBiTxaQ9kYGzzhZRbK+xOo="u8;
        Span<byte> dest = stackalloc byte[32];

        int written = WebSocketUpgradeParser.ComputeAcceptKey(clientKey, dest);

        Assert.Equal(expectedAccept.Length, written);
        Assert.True(dest[..written].SequenceEqual(expectedAccept));
    }

    [Theory]
    [InlineData("", "DA39A3EE5E6B4B0D3255BFEF95601890AFD80709")]
    [InlineData("abc", "A9993E364706816ABA3E25717850C26C9CD0D89D")]
    [InlineData("abcdbcdecdefdefgefghfghighijhijkijkljklmklmnlmnomnopnopq", "84983E441C3BD26EBAAE4AA1F95129E5E54670F1")]
    [InlineData("dGhlIHNhbXBsZSBub25jZQ==258EAFA5-E914-47DA-95CA-C5AB0DC85B11", "B37A4F2CC0624F1690F64606CF385945B2BEC4EA")]
    [InlineData("abcdefghbcdefghicdefghijdefghijkefghijklfghijklmghijklmnhijklmnoijklmnopjklmnopqklmnopqrlmnopqrsmnopqrstnopqrstu", "A49B2446A02C645BF419F995B67091253A04A259")]
    public void Sha1HashData_WithKnownVectors_MatchesExpectedHex(string input, string expectedHex)
    {
        byte[] inputBytes = Encoding.ASCII.GetBytes(input);
        byte[] hash = Sha1.HashData(inputBytes);

        Assert.Equal(Sha1.HashSize, hash.Length);
        Assert.Equal(expectedHex, Convert.ToHexString(hash));

        Span<byte> shortDest = stackalloc byte[Sha1.HashSize - 1];
        Assert.False(Sha1.TryHashData(inputBytes, shortDest));

        Span<byte> validDest = stackalloc byte[Sha1.HashSize];
        Assert.True(Sha1.TryHashData(inputBytes, validDest));
        Assert.Equal(expectedHex, Convert.ToHexString(validDest));
    }
}
