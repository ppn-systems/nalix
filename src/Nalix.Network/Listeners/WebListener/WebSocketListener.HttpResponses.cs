// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;

namespace Nalix.Network.Listeners.Web;

public abstract partial class WebSocketListenerBase
{
    private static ReadOnlySpan<byte> HandshakeResponseSuffix => "\r\n\r\n"u8;

    private static ReadOnlySpan<byte> HandshakeSubProtocolPrefix => "\r\nSec-WebSocket-Protocol: "u8;

    private static ReadOnlySpan<byte> HandshakeResponsePrefix
        => "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: "u8;

    private static ReadOnlySpan<byte> HealthzResponse =>
        "HTTP/1.1 200 OK\r\nContent-Type: text/plain\r\nContent-Length: 7\r\nConnection: close\r\n\r\nHealthy"u8;

    private static ReadOnlySpan<byte> UnauthorizedResponse =>
        "HTTP/1.1 401 Unauthorized\r\nWWW-Authenticate: Bearer\r\nContent-Type: text/plain\r\nContent-Length: 12\r\nConnection: close\r\n\r\nUnauthorized"u8;

    private static ReadOnlySpan<byte> CorsPreflightResponse =>
        "HTTP/1.1 204 No Content\r\nAccess-Control-Allow-Origin: *\r\nAccess-Control-Allow-Methods: GET, POST, OPTIONS\r\nAccess-Control-Allow-Headers: *\r\nConnection: close\r\n\r\n"u8;

    private static ReadOnlySpan<byte> ForbiddenOriginResponse =>
        "HTTP/1.1 403 Forbidden\r\nContent-Type: text/plain\r\nContent-Length: 16\r\nConnection: close\r\n\r\nOrigin forbidden"u8;

    private static ReadOnlySpan<byte> BadRequestResponse =>
        "HTTP/1.1 400 Bad Request\r\nAccess-Control-Allow-Origin: *\r\nContent-Type: text/plain\r\nContent-Length: 11\r\nConnection: close\r\n\r\nBad Request"u8;

    private static ReadOnlySpan<byte> NotFoundResponse =>
        "HTTP/1.1 404 Not Found\r\nAccess-Control-Allow-Origin: *\r\nContent-Type: text/plain\r\nContent-Length: 9\r\nConnection: close\r\n\r\nNot Found"u8;

    private static ReadOnlySpan<byte> MethodNotAllowedResponse =>
        "HTTP/1.1 405 Method Not Allowed\r\nAccess-Control-Allow-Origin: *\r\nAllow: GET, POST, OPTIONS\r\nContent-Type: text/plain\r\nContent-Length: 18\r\nConnection: close\r\n\r\nMethod Not Allowed"u8;

    private static ReadOnlySpan<byte> PayloadTooLargeResponse =>
        "HTTP/1.1 413 Payload Too Large\r\nAccess-Control-Allow-Origin: *\r\nContent-Type: text/plain\r\nContent-Length: 17\r\nConnection: close\r\n\r\nPayload Too Large"u8;

    private static ReadOnlySpan<byte> InternalServerErrorResponse =>
        "HTTP/1.1 500 Internal Server Error\r\nAccess-Control-Allow-Origin: *\r\nContent-Type: text/plain\r\nContent-Length: 21\r\nConnection: close\r\n\r\nInternal Server Error"u8;

    // RFC 6455 section 4.4: a version mismatch is answered with the version(s) this server understands.
    private static ReadOnlySpan<byte> UpgradeRequiredResponse =>
        "HTTP/1.1 426 Upgrade Required\r\nSec-WebSocket-Version: 13\r\nContent-Type: text/plain\r\nContent-Length: 16\r\nConnection: close\r\n\r\nUpgrade Required"u8;

    private static ReadOnlySpan<byte> ServiceUnavailableResponse =>
        "HTTP/1.1 503 Service Unavailable\r\nContent-Type: text/plain\r\nContent-Length: 19\r\nConnection: close\r\n\r\nService Unavailable"u8;
}
