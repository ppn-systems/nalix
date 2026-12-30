// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Attributes;

namespace Nalix.Database.Tests.TestSupport;

[Table("string_key_rows")]
public partial struct StringKeyRow
{
    [Key]
    public string Key;

    public int Value;
}
