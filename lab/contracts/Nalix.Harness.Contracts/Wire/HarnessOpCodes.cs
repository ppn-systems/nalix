// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Harness.Contracts.Wire;

/// <summary>
/// Wire opcodes reserved for the <c>Nalix.Harness</c> performance lab.
/// </summary>
public static class HarnessOpCodes
{
    /// <summary>Initial protocol version negotiation request.</summary>
    public const ushort WireHello = 0x7100;

    /// <summary>Initial protocol version negotiation reply.</summary>
    public const ushort WireHelloReply = 0x7101;

    /// <summary>16-byte fixed-size plaintext ping request.</summary>
    public const ushort PingFixed = 0x7110;

    /// <summary>16-byte fixed-size ping reply.</summary>
    public const ushort PingFixedReply = 0x7111;

    /// <summary>16-byte fixed-size AEAD-encrypted ping request.</summary>
    public const ushort PingFixedEncrypted = 0x7112;

    /// <summary>Variable-length pooled payload plaintext echo request.</summary>
    public const ushort EchoPayload = 0x7114;

    /// <summary>Variable-length pooled payload echo reply.</summary>
    public const ushort EchoPayloadReply = 0x7115;

    /// <summary>Variable-length pooled payload AEAD-encrypted echo request.</summary>
    public const ushort EchoPayloadEncrypted = 0x7116;

    /// <summary>Stateful session elevation login request.</summary>
    public const ushort SessionLogin = 0x7120;

    /// <summary>Stateful session elevation login reply.</summary>
    public const ushort SessionLoginReply = 0x7121;

    /// <summary>In-memory counter mutation request.</summary>
    public const ushort StateMutate = 0x7122;

    /// <summary>In-memory counter mutation reply.</summary>
    public const ushort StateMutateReply = 0x7123;

    /// <summary>In-memory counter query request.</summary>
    public const ushort StateQuery = 0x7124;

    /// <summary>In-memory counter query reply.</summary>
    public const ushort StateQueryReply = 0x7125;

    /// <summary>Join a named broadcast group.</summary>
    public const ushort GroupJoin = 0x7130;

    /// <summary>Reply to <see cref="GroupJoin"/>.</summary>
    public const ushort GroupJoinReply = 0x7131;

    /// <summary>Leave a named broadcast group.</summary>
    public const ushort GroupLeave = 0x7132;

    /// <summary>Reply to <see cref="GroupLeave"/>.</summary>
    public const ushort GroupLeaveReply = 0x7133;

    /// <summary>Broadcast a message to all members of a named group.</summary>
    public const ushort GroupBroadcast = 0x7134;

    /// <summary>Reply to <see cref="GroupBroadcast"/>.</summary>
    public const ushort GroupBroadcastReply = 0x7135;

    /// <summary>Unsolicited push delivered to group members.</summary>
    public const ushort GroupMessageEvent = 0x7136;

    /// <summary>Plaintext server burst streaming request.</summary>
    public const ushort BurstStreamRequest = 0x7140;

    /// <summary>AEAD-encrypted server burst streaming request.</summary>
    public const ushort BurstStreamEncryptedRequest = 0x7141;

    /// <summary>Individual frame of a server burst stream.</summary>
    public const ushort BurstStreamFrame = 0x7142;

    /// <summary>Administrative server status and lifecycle control request.</summary>
    public const ushort ServerControlRequest = 0x7150;

    /// <summary>Administrative server status and lifecycle control reply.</summary>
    public const ushort ServerControlReply = 0x7151;

    /// <summary>Administrative server INI and access-list configuration request.</summary>
    public const ushort ServerConfigRequest = 0x7152;

    /// <summary>Administrative server INI and access-list configuration reply.</summary>
    public const ushort ServerConfigReply = 0x7153;
}
