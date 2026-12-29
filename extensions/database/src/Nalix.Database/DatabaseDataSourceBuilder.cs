// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using Nalix.Database.Options;

namespace Nalix.Database;

/// <summary>
/// Builds a configured <see cref="DatabaseDataSource"/> instance following the .NET Data / Npgsql data-source pattern.
/// </summary>
public sealed class DatabaseDataSourceBuilder
{
    private readonly DatabaseOptions _options = new();

    /// <summary>
    /// Configures the <see cref="DatabaseOptions"/> used by the resulting <see cref="DatabaseDataSource"/>.
    /// </summary>
    /// <param name="configure">The configuration callback.</param>
    /// <returns>This <see cref="DatabaseDataSourceBuilder"/> instance for chaining.</returns>
    public DatabaseDataSourceBuilder Configure(Action<DatabaseOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(_options);
        return this;
    }

    /// <summary>
    /// Validates options and builds a new <see cref="DatabaseDataSource"/> instance.
    /// </summary>
    /// <returns>A newly initialized <see cref="DatabaseDataSource"/>.</returns>
    public DatabaseDataSource Build()
    {
        _options.Validate();
        return new DatabaseDataSource(_options);
    }
}
