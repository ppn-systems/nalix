// Copyright (c) 2025-2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using Nalix.Abstractions.Exceptions;
using Nalix.Network.Internal.Pooling;

namespace Nalix.Network.Internal;

/// <summary>
/// Creates and throws the exceptions of the transport. One rule: a shared exception never leaves this class except by
/// <see langword="throw"/>. A getter returns a new one, because a task keeps the stack trace an exception object already
/// has and appends to it, so a shared object would grow with every failure.
/// </summary>
internal static class Throw
{
    #region Cached Exceptions (private)

    private static readonly NetworkException s_processChannelFull = new CachedNetworkException("Process channel is full.");
    private static readonly NetworkException s_invalidSocket = new CachedNetworkException("Invalid socket.");
    private static readonly NetworkException s_connectionRejectedByLimiter = new CachedNetworkException("Connection rejected by limiter.");

    private static readonly InternalErrorException s_argsNotBound = new CachedInternalErrorException("Args not bound.");
    private static readonly InternalErrorException s_tryAcceptContextNotBound = new CachedInternalErrorException("TryAccept context was not bound to pooled socket args.");
    private static readonly InternalErrorException s_failedToAcquirePooledArgs = new CachedInternalErrorException("Failed to acquire PooledSocketAsyncEventArgs.");
    private static readonly InternalErrorException s_connectionNotAvailable = new CachedInternalErrorException("Connection is not available for this event.");
    private static readonly InternalErrorException s_eventArgsMustHaveLease = new CachedInternalErrorException("Event args must have Lease.");
    private static readonly InvalidOperationException s_webSocketInvalidReceiveBuffer = new CachedInvalidOperationException("WebSocket receive buffer size must be greater than zero.");
    private static readonly NotSupportedException s_webSocketSyncSendNotSupported = new CachedNotSupportedException("Synchronous send is not supported for WebSocket transport. Use SendAsync instead.");

    #endregion Cached Exceptions (private)

    #region Getters (return exception, do not throw)

    public static SocketException GetSocketError(SocketError error) => new((int)error);

    public static NetworkException GetSendFailed() => new("The socket closed while sending.");

    public static NetworkException GetMessageSize() => new("Message size exceeded.", GetSocketError(SocketError.MessageSize));

    public static ObjectDisposedException GetPooledContextDisposed() => new(nameof(PooledSocketReceiveContext));

    #endregion Getters (return exception, do not throw)

    #region Throw Helpers

    [StackTraceHidden]
    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void ProcessChannelFull() => throw s_processChannelFull;

    [StackTraceHidden]
    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void InvalidSocket() => throw s_invalidSocket;

    [StackTraceHidden]
    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void ConnectionRejectedByLimiter() => throw s_connectionRejectedByLimiter;

    [StackTraceHidden]
    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void ArgsNotBound() => throw s_argsNotBound;

    [StackTraceHidden]
    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void EventArgsMustHaveLease() => throw s_eventArgsMustHaveLease;

    [StackTraceHidden]
    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void TryAcceptContextNotBound() => throw s_tryAcceptContextNotBound;

    [StackTraceHidden]
    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void FailedToAcquirePooledArgs() => throw s_failedToAcquirePooledArgs;

    [StackTraceHidden]
    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void ConnectionNotAvailable() => throw s_connectionNotAvailable;

    [StackTraceHidden]
    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void WebSocketInvalidReceiveBuffer() => throw s_webSocketInvalidReceiveBuffer;

    [StackTraceHidden]
    [DoesNotReturn]
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static void WebSocketSyncSendNotSupported() => throw s_webSocketSyncSendNotSupported;

    #endregion Throw Helpers

    #region Private Cached Exception Types

    private sealed class CachedNetworkException : NetworkException
    {
        public CachedNetworkException(string message) : base(message) { }

        // Override StackTrace to return a static string, avoiding the expensive scan.
        public override string? StackTrace => "   at Nalix.Network.Internal.Transport (Cached Exception)";
    }

    private sealed class CachedInternalErrorException(string message) : InternalErrorException(message)
    {
        public override string? StackTrace => "   at Nalix.Network.Internal.Transport (Cached Exception)";
    }

    private sealed class CachedInvalidOperationException(string message) : InvalidOperationException(message)
    {
        public override string? StackTrace => "   at Nalix.Network.Internal.Transport (Cached Exception)";
    }

    private sealed class CachedNotSupportedException(string message) : NotSupportedException(message)
    {
        public override string? StackTrace => "   at Nalix.Network.Internal.Transport (Cached Exception)";
    }

    #endregion Private Cached Exception Types
}
