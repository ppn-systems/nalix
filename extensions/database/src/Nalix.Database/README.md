# Nalix.Database

Server-first, Native-AOT, zero-allocation transactional in-memory database engine for Nalix.

## Architecture

- **`Nalix.Database.Abstractions`**: `[Table]`, `[Key]`, `[Index]` (hash, unique, ordered, composite), `[AutoIncrement]`, `ITableRow<TSelf>`, `TableIndexHandle<TRow, TColumn>`, `TableIndex<TRow, TColumn>` (inline 2-slot `AddressBucket`), `OrderedTableIndex<TRow, TColumn>` (range & Top-K), `ChangeBatchFormat`, `DatabaseException` / `DatabaseSchemaMismatchException`, `IStorageDevice`.
- **`Nalix.Database.Analyzers` & `Nalix.Database.Generators`**: Roslyn `NLXDB001`–`NLXDB006` diagnostics + incremental source generator emitting `DataWriter`/`DataReader` serialization (including immutable `ReadOnlyMemory<byte>`) and strongly typed `IndexBy*` handles.
- **`Nalix.Database`**: Pure server engine (no network/hosting dependency) with `O(1)` `DataPage<TRow>` slab allocation, zero-alloc `ref struct` cursors (`TableRowCursor`, `IndexRowCursor`, `RangeRowCursor`), concurrent `ReaderWriterLockSlim` reads, `WalSyncMode` (`FlushPerCommit`, `Buffered`, `Disabled` / `UseVolatileMemory`), 64 KiB streaming `SnapshotStore` with `SchemaHash` validation, and `DatabasePartition` Group Commit managed by Nalix `ITaskManager`.
- **`Nalix.Database.Hosting`**: Pure host lifecycle (`UseDatabase(...)`), registering `DatabaseOptions`, `DatabaseDataSource`, `DatabasePartition` in `InstanceManager` and `ReportRegistry` without exposing any built-in network endpoints.
