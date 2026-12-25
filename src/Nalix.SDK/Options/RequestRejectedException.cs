// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using Nalix.Abstractions.Networking.Protocols;

namespace Nalix.SDK.Options;

/// <summary>
/// The server answered a request with a directive instead of (the rest of) a response, for example because the request
/// was rate limited. <c>RequestAsync</c> throws it for a <c>FAIL</c> directive, only when
/// <see cref="RequestOptions.FailOnDirective"/> (or <see cref="RequestOptions.RetryOnRejection"/>) is enabled.
/// <c>StreamAsync</c>, <c>RequestWithStreamAsync</c>, <c>RpcStream</c> and the stream helpers always throw it, for a
/// <c>FAIL</c> or a <c>TIMEOUT</c> directive.
/// </summary>
/// <remarks>
/// A request refused by a policy (rate limit, permission, validation) never reached its handler. A handler that threw
/// or ran into its time limit is reported the same way, after it may have done part of its work. The directive is
/// advisory: only retry requests that are safe to repeat unless <see cref="Action"/> says otherwise.
/// </remarks>
public sealed class RequestRejectedException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="RequestRejectedException"/> class.</summary>
    /// <param name="reason">Why the server rejected the request.</param>
    /// <param name="action">What the server advises the client to do.</param>
    /// <param name="opCode">The opcode of the rejected request (0 when the server did not state it).</param>
    /// <param name="sequenceId">The sequence id of the rejected request.</param>
    /// <param name="retryAfter">How long the server asks the client to wait, or <see langword="null"/> when it did not say.</param>
    /// <param name="credit">The remaining credit the server reported (rate-limit middleware only).</param>
    public RequestRejectedException(
        ProtocolReason reason, ProtocolAdvice action, ushort opCode, ushort sequenceId,
        TimeSpan? retryAfter = null, ushort credit = 0)
        : base($"The server rejected request opcode=0x{opCode:X4} seq={sequenceId}: reason={reason}, action={action}" +
               (retryAfter is { } wait ? $", retry-after={wait.TotalMilliseconds:0}ms." : "."))
    {
        this.Reason = reason;
        this.Action = action;
        this.OpCode = opCode;
        this.SequenceId = sequenceId;
        this.RetryAfter = retryAfter;
        this.Credit = credit;
    }

    /// <summary>Gets why the server rejected the request.</summary>
    public ProtocolReason Reason { get; }

    /// <summary>Gets what the server advises the client to do.</summary>
    public ProtocolAdvice Action { get; }

    /// <summary>Gets the opcode of the rejected request; 0 when the server did not state it.</summary>
    public ushort OpCode { get; }

    /// <summary>Gets the sequence id of the rejected request.</summary>
    public ushort SequenceId { get; }

    /// <summary>Gets how long the server asks the client to wait before retrying, or <see langword="null"/> when it did not say.</summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>Gets the remaining credit the server reported; 0 when it did not report one.</summary>
    public ushort Credit { get; }

    /// <summary>Gets a value indicating whether the server advises retrying (<see cref="ProtocolAdvice.RETRY"/>).</summary>
    public bool IsRetryable => this.Action == ProtocolAdvice.RETRY;
}
