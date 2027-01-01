// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Internal.Rescue;

namespace Nalix.Database.Internal.Snapshots;

/// <summary>
/// How the tables of a snapshot are loaded.
/// </summary>
internal readonly struct SnapshotLoadOptions(bool allowSchemaUpgrade, bool verifyTieredPages, RescueRecorder? rescue)
{
    public readonly bool AllowSchemaUpgrade = allowSchemaUpgrade;
    public readonly bool VerifyTieredPages = verifyTieredPages;
    public readonly RescueRecorder? Rescue = rescue;
}
