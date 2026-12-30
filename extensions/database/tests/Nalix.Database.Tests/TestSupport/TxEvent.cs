// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Tests.TestSupport;

[Table("tx_events", IsEphemeral = true)]
public partial struct TxEvent
{
    [Key]
    [AutoIncrement]
    public ulong Id;

    public string Kind;
}
