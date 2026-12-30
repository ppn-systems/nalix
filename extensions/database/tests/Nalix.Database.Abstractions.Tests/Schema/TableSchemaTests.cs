// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Abstractions.Primitives;
using Nalix.Database.Abstractions.Schema;

namespace Nalix.Database.Abstractions.Tests.Schema;

public sealed class TableSchemaTests
{
    [Fact]
    public void Ctor_WithValidArguments_PreservesMetadata()
    {
        TableSchema schema = new(new TableId(7U), "players", isPublic: true);

        Assert.Equal(7U, schema.Id.Value);
        Assert.Equal("players", schema.Name);
        Assert.True(schema.IsPublic);
        Assert.False(schema.IsEphemeral);
        Assert.Equal(-1, schema.KeyColumnOrdinal);
        Assert.Empty(schema.Columns);
        Assert.Empty(schema.Indexes);
    }

    [Fact]
    public void Ctor_WhenNameIsWhitespace_ThrowsArgumentException()
    {
        _ = Assert.Throws<ArgumentException>(() => new TableSchema(new TableId(1U), "   "));
    }
}
