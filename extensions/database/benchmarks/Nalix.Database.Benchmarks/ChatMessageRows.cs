// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Benchmarks;

[Table("chat_messages", EvictionPolicy = TableEvictionPolicy.Tiered)]
public partial struct ChatMessageRow
{
    [Key]
    public ulong Id { get; set; }

    [Index]
    public uint RoomId { get; set; }

    public long SentAtUnixMs { get; set; }

    public string Sender { get; set; }

    public string Content { get; set; }
}

[Table("chat_messages_noindex", EvictionPolicy = TableEvictionPolicy.Tiered)]
public partial struct ChatMessageNoIndexRow
{
    [Key]
    public ulong Id { get; set; }

    public uint RoomId { get; set; }

    public long SentAtUnixMs { get; set; }

    public string Sender { get; set; }

    public string Content { get; set; }
}
