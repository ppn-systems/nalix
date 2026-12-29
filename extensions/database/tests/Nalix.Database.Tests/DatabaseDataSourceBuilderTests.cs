// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

namespace Nalix.Database.Tests;

public sealed class DatabaseDataSourceBuilderTests
{
    [Fact]
    public void Build_WithDefaultOptions_CreatesDataSource()
    {
        using DatabaseDataSource dataSource = new DatabaseDataSourceBuilder().Build();

        Assert.False(dataSource.IsDisposed);
        Assert.Equal(65536, dataSource.Options.PageSizeBytes);
    }

    [Fact]
    public void Build_WithInvalidPageSize_ThrowsArgumentOutOfRangeException()
    {
        DatabaseDataSourceBuilder builder = new DatabaseDataSourceBuilder()
            .Configure(static options => options.PageSizeBytes = 12345);

        Assert.Throws<ArgumentOutOfRangeException>(() => builder.Build());
    }
}
