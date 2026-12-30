// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Concurrency;

namespace Nalix.Database;

/// <summary>
/// Compile-time contract implemented by source-generated <c>[DatabaseContext]</c> classes for Native AOT instantiation.
/// </summary>
/// <typeparam name="TSelf">The concrete <see cref="DatabaseContext"/> type.</typeparam>
public interface IDatabaseContext<TSelf>
    where TSelf : DatabaseContext, IDatabaseContext<TSelf>
{
    /// <summary>
    /// Registers all <see cref="DatabaseTable{TKey, TRow}"/> schemas declared on <typeparamref name="TSelf"/>.
    /// </summary>
    /// <param name="builder">The target data source builder.</param>
    static abstract void ConfigureTables(DatabaseDataSourceBuilder builder);

    /// <summary>
    /// Creates a new <typeparamref name="TSelf"/> bound to <paramref name="dataSource"/> and optional <paramref name="partition"/>.
    /// </summary>
    /// <param name="dataSource">The backing database data source.</param>
    /// <param name="partition">The optional partition serializer.</param>
    /// <param name="ownsDataSource">Whether disposing the context disposes <paramref name="dataSource"/>.</param>
    /// <returns>The initialized context instance.</returns>
    static abstract TSelf CreateInstance(DatabaseDataSource dataSource, DatabasePartition? partition, bool ownsDataSource);
}
