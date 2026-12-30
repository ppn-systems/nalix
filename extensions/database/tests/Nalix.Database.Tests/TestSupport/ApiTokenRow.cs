// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Abstractions.Primitives;
using Nalix.Database.Abstractions.Attributes;
using Nalix.Database.Abstractions.Primitives;

namespace Nalix.Database.Tests.TestSupport;

[Table("api_tokens")]
public partial struct ApiTokenRow
{
    [Key]
    [AutoIncrement]
    public ulong Id;

    [Index(IsUnique = true)]
    public Bytes32 SecretHash;

    public Bytes32? SecondaryHash;

    public BlobId PolicyBlob;
}
