# Nalix.SDK

Client-side transport sessions, handshakes, request/response helpers, subscriptions, and cipher
management for Nalix applications.

Nalix.SDK is the client package. It exposes TCP, WebSocket, and datagram (NDP over UDP) sessions, typed request
correlation, session resume helpers, subscription dispatch, and runtime cipher updates.

## Install

```bash
dotnet add package Nalix.SDK
```

## What It Provides

| Area | Purpose | Main types |
| :--- | :--- | :--- |
| Transport sessions | Shared client session base and concrete transports | `TransportSession`, `TcpSession`, `WebSocketSession`, `DatagramSession` |
| Request/response | Correlated typed request matching with timeout support | `RequestAsync<TResponse>`, `RequestOptions` |
| Fail-fast on server rejection (opt-in for requests, no option for streams) | A FAIL directive (e.g. `RATE_LIMITED`) for a pending request or a running stream throws instead of waiting out the timeout; optional bounded retry honouring `RetryAfter` | `RequestOptions.FailOnDirective`, `RequestOptions.RetryOnRejection`, `RequestRejectedException` |
| Handshake and resume | X25519 connection setup and session resumption | `ConnectAsync`, `ConnectWithResumeAsync` |
| Cipher control | Runtime cipher switching and rotation | `UpdateCipherAsync` |
| Subscriptions | Typed packet event handlers | `On<TPacket>()`, `OnExact<TPacket>()` |
| Options | Client transport and request configuration | `TransportOptions`, `WebSocketTransportOptions`, `RequestOptions` |

## TCP Request

```csharp
using Nalix.SDK.Options;
using Nalix.SDK.Transport;
using Nalix.SDK.Transport.Extensions;

TransportOptions options = new()
{
    Address = "127.0.0.1",
    Port = 57200
};

using TcpSession session = new(options);
await session.ConnectAsync(options.Address, options.Port);

MyResponse response = await session.RequestAsync<MyResponse>(
    new MyRequest { Id = 1 },
    RequestOptions.Default.WithTimeout(5_000));
```

### Failing fast when the server rejects a request (opt-in)

By default a request the server rate-limits waits for its timeout. Opt in to fail at once:

```csharp
try
{
    MyResponse r = await session.RequestAsync<MyResponse>(
        request, RequestOptions.Default.WithFailOnDirective());
}
catch (RequestRejectedException ex)
{
    // ex.Reason (RATE_LIMITED), ex.Action (RETRY), ex.OpCode, ex.RetryAfter (TimeSpan?), ex.Credit
}

// Idempotent requests only: retry a RETRY-advised rejection, waiting for RetryAfter (capped by MaxRetryAfterMs).
MyResponse again = await session.RequestAsync<MyResponse>(
    request, RequestOptions.Default.WithRetry(3).WithRetryDelay(200).WithRetryOnRejection());
```

`TryRequestAsync` reports `RequestOutcomeKind.Rejected` instead of throwing. Streams need no option: `StreamAsync` and `RpcStream` end with `RequestRejectedException` on a FAIL or TIMEOUT directive, after the chunks that arrived before it, and the stream helpers repeat a `RETRY`-advised attempt. `RequestWithStreamAsync` throws it as well, releases what had arrived and does not repeat the attempt. The server does not answer everything, so set `inactivityTimeoutMs` where a stream must not wait for ever. The directive is matched by `SequenceId` (and `Arg0` = opcode when stated); it is sent unencrypted by the server and is accepted on encrypted sessions.

## Subscriptions

```csharp
using Nalix.SDK.Transport.Extensions;

using IDisposable subscription = session.On<ChatMessage>(message =>
{
    Console.WriteLine(message.Text);
});
```

## Design Notes

- Use one `TransportSession` per active client connection.
- Request helpers correlate responses and clean up pending waiters on timeout.
- After `HandshakeAsync()`, a request is encrypted only when `RequestOptions.Encrypt` is `true`, or when it is left `null` and `TransportOptions.EncryptRequestsByDefault` is enabled. The default (`false`) leaves encryption to an outer TLS layer.
- Catch `ServerIdentityException` before `NetworkException` around the handshake: the server could not prove that it holds the expected key. Warn the user instead of reconnecting.
- WebSocket clients are useful for browser-compatible deployments behind reverse proxies.

## Documentation

- Package guide: https://ppn.io.vn/packages/nalix-sdk/
- API reference: https://ppn.io.vn/api/sdk/
- WebSocket session: https://ppn.io.vn/api/sdk/websocket-session/
