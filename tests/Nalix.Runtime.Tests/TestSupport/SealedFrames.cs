// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions;
using Nalix.Abstractions.Primitives;
using Nalix.Codec.ProtocolFrames;
using Nalix.Codec.Transforms;
using Nalix.Environment.Memory;

namespace Nalix.Runtime.Tests.TestSupport;

internal static class SealedFrames
{
    /// <summary>
    /// Opens a frame sealed under the connection's session key and reads the directive it carries.
    /// </summary>
    /// <returns>The directive, or <see langword="null"/> when the frame was not sealed under the key.</returns>
    public static Directive? OpenDirective(FakeConnection connection, byte[] message)
    {
        IBufferLease frame = BufferLease.CopyFrom(message);
        IBufferLease original = frame;
        try
        {
            return FramePipeline.TryProcessInbound(ref frame, connection.Secret.AsSpan(), connection.Algorithm, out uint? sequence)
                && sequence is not null
                ? Directive.Deserialize(frame.Span)
                : null;
        }
        finally
        {
            if (!ReferenceEquals(frame, original))
            {
                frame.Dispose();
            }

            original.Dispose();
        }
    }

    /// <summary>
    /// Gives the connection a non-zero session key, as a finished handshake does.
    /// </summary>
    public static void GiveSessionKey(FakeConnection connection)
    {
        byte[] key = new byte[32];
        for (int i = 0; i < key.Length; i++)
        {
            key[i] = (byte)(i + 1);
        }

        connection.Secret = new Bytes32(key);
    }
}
