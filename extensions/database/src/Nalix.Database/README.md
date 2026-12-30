# Nalix.Database

Server-first, Native-AOT, zero-allocation transactional in-memory database engine for Nalix.

## Architecture

- **`Nalix.Database.Abstractions`**: `[Table]`, `[Key]`, `[Index]`, `[AutoIncrement]`, `ITableRow<TSelf>`, `TableIndex<TRow, TColumn>` (zero-boxing), `ChangeBatchFormat`, `DatabaseException`, `IStorageDevice`.
- **`Nalix.Database.Analyzers` & `Nalix.Database.Generators`**: Roslyn `NLXDB001`–`NLXDB005` diagnostics + incremental source generator emitting `DataWriter`/`DataReader` serialization and typed index accessors.
- **`Nalix.Database`**: Pure server engine (no network/hosting dependency) with typed `DataPage<TRow>`, `TableStorage<TKey, TRow>`, `UndoLog`, `ChangeLog`, segmented `WriteAheadLog` (`FlushPerCommit` / `Buffered`), `SnapshotStore`, and `DatabasePartition` managed by Nalix `ITaskManager` (`ScheduleWorker` + `ScheduleRecurring`).
- **`Nalix.Database.Contracts`**: Optional passive logical replication wire frames (`ReplicationSnapshotChunk`, `ReplicationChangeSet`), `ReplicaStore`, and `ReplicationCatchupBuffer`.
- **`Nalix.Database.Hosting`**: Pure host lifecycle (`UseDatabase(...)`), registering `DatabaseOptions`, `DatabaseDataSource`, `DatabasePartition` in `InstanceManager` and `ReportRegistry` without exposing any built-in network endpoints.
