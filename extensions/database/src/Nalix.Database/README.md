# Nalix.Database

Native-AOT, zero-allocation, transactional in-memory database and logical replication engine for Nalix, following .NET Data / Npgsql naming conventions.

## Architecture (`extensions/database/`)

- **`analyzers/Nalix.Database.Analyzers`** (`netstandard2.0`): Roslyn schema diagnostics (`NLXDBxxx`).
- **`analyzers/Nalix.Database.Generators`** (`netstandard2.0`): Incremental source generators for `[Table]`, `[Key]`, `[Index]`, `[AutoIncrement]`, `[Command]`, `[Procedure]`, and `[View]`.
- **`src/Nalix.Database.Abstractions`**: Schema attributes, core primitives (`TableId`, `IndexId`, `LogSequenceNumber`, `RowAddress`), `ITableRow<TSelf>`, `TableSchema`, and storage abstractions (bundles analyzers).
- **`src/Nalix.Database.Contracts`**: Wire messages and logical replication contracts (`SubscriptionId`, `ReplicationAction`, replica tables).
- **`src/Nalix.Database`**: Deep Core — zero-network in-memory page/slab storage, indexes, undo-log transactions, Write-Ahead Log (`Wal`), snapshots, and `DatabaseDataSourceBuilder` / `DatabaseDataSource`.
- **`src/Nalix.Database.Hosting`**: Server partition execution loop, logical replication view evaluation, and `.UseDatabase()` integration with `Nalix.Hosting`.
