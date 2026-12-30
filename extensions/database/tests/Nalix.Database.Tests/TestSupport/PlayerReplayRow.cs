// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Tests.TestSupport;

[Table("player_replays")]
public partial struct PlayerReplayRow
{
    [Key]
    public ulong MatchId;

    public BlobId ReplayBlob;

    public BlobId? OptionalThumbBlob;

    public string Title;
}
