// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Tests.TestSupport;

[Table("unique_code_rows")]
public partial struct UniqueCodeRow
{
    [Key]
    public ulong Id;

    [Index(IsUnique = true)]
    public string Code;
}
