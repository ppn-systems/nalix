// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks.Sources;
using Nalix.Abstractions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Framework.Memory.Pools;

namespace Nalix.Database.Concurrency;

public sealed partial class DatabasePartition
{
    private interface IPartitionWorkNode
    {
        void ExecuteAndComplete(DatabaseDataSource dataSource);
    }

    private sealed class ActionWorkNode : IPartitionWorkNode, IValueTaskSource<LogSequenceNumber>, IPoolable
    {
        [SkipClean]
        private ManualResetValueTaskSourceCore<LogSequenceNumber> _core;
        private Action<DatabaseTransaction>? _command;
        private ObjectPool? _ownerPool;
        private int _returned;

        public ActionWorkNode()
            => _core.RunContinuationsAsynchronously = true;

        public ValueTask<LogSequenceNumber> Task => new(this, _core.Version);

        public void Initialize(Action<DatabaseTransaction> command, ObjectPool ownerPool)
        {
            _command = command;
            _ownerPool = ownerPool;
            _returned = 0;
            _core.Reset();
        }

        [SuppressMessage(
            "Design",
            "CA1031:Do not catch general exception types",
            Justification = "Partition work node forwards any transaction exception to the awaiter.")]
        public void ExecuteAndComplete(DatabaseDataSource dataSource)
        {
            try
            {
                LogSequenceNumber lsn = dataSource.ExecuteTransaction(_command!);
                _core.SetResult(lsn);
            }
            catch (Exception ex)
            {
                _core.SetException(ex);
            }
        }

        public void ResetForPool()
        {
            _command = null;
            _ownerPool = null;
            _returned = 0;
        }

        public LogSequenceNumber GetResult(short token)
        {
            try
            {
                return _core.GetResult(token);
            }
            finally
            {
                if (Interlocked.Exchange(ref _returned, 1) == 0 && _ownerPool is { } pool)
                {
                    pool.Return(this);
                }
            }
        }

        public ValueTaskSourceStatus GetStatus(short token)
            => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);
    }

    private sealed class StateWorkNode<TState> : IPartitionWorkNode, IValueTaskSource<LogSequenceNumber>, IPoolable
    {
        [SkipClean]
        private ManualResetValueTaskSourceCore<LogSequenceNumber> _core;
        private TState _state = default!;
        private Action<DatabaseTransaction, TState>? _command;
        private ObjectPool? _ownerPool;
        private int _returned;

        public StateWorkNode()
            => _core.RunContinuationsAsynchronously = true;

        public ValueTask<LogSequenceNumber> Task => new(this, _core.Version);

        public void Initialize(TState state, Action<DatabaseTransaction, TState> command, ObjectPool ownerPool)
        {
            _state = state;
            _command = command;
            _ownerPool = ownerPool;
            _returned = 0;
            _core.Reset();
        }

        [SuppressMessage(
            "Design",
            "CA1031:Do not catch general exception types",
            Justification = "Partition work node forwards any transaction exception to the awaiter.")]
        public void ExecuteAndComplete(DatabaseDataSource dataSource)
        {
            try
            {
                LogSequenceNumber lsn = dataSource.ExecuteTransaction(_state, _command!);
                _core.SetResult(lsn);
            }
            catch (Exception ex)
            {
                _core.SetException(ex);
            }
        }

        public void ResetForPool()
        {
            _state = default!;
            _command = null;
            _ownerPool = null;
            _returned = 0;
        }

        public LogSequenceNumber GetResult(short token)
        {
            try
            {
                return _core.GetResult(token);
            }
            finally
            {
                if (Interlocked.Exchange(ref _returned, 1) == 0 && _ownerPool is { } pool)
                {
                    pool.Return(this);
                }
            }
        }

        public ValueTaskSourceStatus GetStatus(short token)
            => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);
    }

    private sealed class ResultWorkNode<TState, TResult> : IPartitionWorkNode, IValueTaskSource<(LogSequenceNumber Lsn, TResult Result)>, IPoolable
    {
        [SkipClean]
        private ManualResetValueTaskSourceCore<(LogSequenceNumber Lsn, TResult Result)> _core;
        private TState _state = default!;
        private Func<DatabaseTransaction, TState, TResult>? _command;
        private ObjectPool? _ownerPool;
        private int _returned;

        public ResultWorkNode()
            => _core.RunContinuationsAsynchronously = true;

        public ValueTask<(LogSequenceNumber Lsn, TResult Result)> Task => new(this, _core.Version);

        public void Initialize(TState state, Func<DatabaseTransaction, TState, TResult> command, ObjectPool ownerPool)
        {
            _state = state;
            _command = command;
            _ownerPool = ownerPool;
            _returned = 0;
            _core.Reset();
        }

        [SuppressMessage(
            "Design",
            "CA1031:Do not catch general exception types",
            Justification = "Partition work node forwards any transaction exception to the awaiter.")]
        public void ExecuteAndComplete(DatabaseDataSource dataSource)
        {
            try
            {
                TResult result = dataSource.ExecuteTransaction(_state, _command!, out LogSequenceNumber lsn);
                _core.SetResult((lsn, result));
            }
            catch (Exception ex)
            {
                _core.SetException(ex);
            }
        }

        public void ResetForPool()
        {
            _state = default!;
            _command = null;
            _ownerPool = null;
            _returned = 0;
        }

        public (LogSequenceNumber Lsn, TResult Result) GetResult(short token)
        {
            try
            {
                return _core.GetResult(token);
            }
            finally
            {
                if (Interlocked.Exchange(ref _returned, 1) == 0 && _ownerPool is { } pool)
                {
                    pool.Return(this);
                }
            }
        }

        public ValueTaskSourceStatus GetStatus(short token)
            => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);
    }
}
