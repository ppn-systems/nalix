// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks.Sources;
using Nalix.Abstractions;
using Nalix.Database.Abstractions.Primitives;
using Nalix.Environment.Memory;
using Nalix.Framework.Memory.Pools;

namespace Nalix.Database.Concurrency;

public sealed partial class DatabasePartition
{
    internal interface IPartitionWorkNode
    {
        void ExecuteAndComplete(DatabaseDataSource dataSource);

        bool ExecuteDeferred(
            DatabaseDataSource dataSource,
            ref LogSequenceNumber workingLsn,
            List<(LogSequenceNumber Lsn, BufferLease Payload)>? observerPayloads,
            out Exception? ioFailure);

        void PublishCompletion();

        void PublishFlushFailure(Exception exception);

        void ReturnAborted();
    }

    private sealed class ActionWorkNode : IPartitionWorkNode, IValueTaskSource<LogSequenceNumber>, IPoolable
    {
        [SkipClean]
        private ManualResetValueTaskSourceCore<LogSequenceNumber> _core;
        private Action<DatabaseTransaction>? _command;
        private ObjectPool? _ownerPool;
        private LogSequenceNumber _pendingResult;
        private Exception? _pendingException;
        private int _releaseFlags;

        public ActionWorkNode()
            => _core.RunContinuationsAsynchronously = true;

        public ValueTask<LogSequenceNumber> Task => new(this, _core.Version);

        public void Initialize(Action<DatabaseTransaction> command, ObjectPool ownerPool)
        {
            _command = command;
            _ownerPool = ownerPool;
            _pendingResult = LogSequenceNumber.Zero;
            _pendingException = null;
            _releaseFlags = 0;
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

            this.MarkWorkerCompleted();
        }

        [SuppressMessage(
            "Design",
            "CA1031:Do not catch general exception types",
            Justification = "Partition work node forwards any transaction exception to the awaiter.")]
        public bool ExecuteDeferred(
            DatabaseDataSource dataSource,
            ref LogSequenceNumber workingLsn,
            List<(LogSequenceNumber Lsn, BufferLease Payload)>? observerPayloads,
            out Exception? ioFailure)
        {
            try
            {
                LogSequenceNumber beforeLsn = workingLsn;
                _ = dataSource.ExecuteTransactionDeferred(_command!, static (tx, cmd) =>
                {
                    cmd(tx);
                    return 0;
                }, ref workingLsn, observerPayloads, out _pendingResult, out ioFailure);

                if (ioFailure is not null)
                {
                    _pendingException = ioFailure;
                    return false;
                }

                return workingLsn != beforeLsn;
            }
            catch (Exception ex)
            {
                _pendingException = ex;
                ioFailure = null;
                return false;
            }
        }

        public void PublishCompletion()
        {
            if (_pendingException is not null)
            {
                _core.SetException(_pendingException);
            }
            else
            {
                _core.SetResult(_pendingResult);
            }

            this.MarkWorkerCompleted();
        }

        public void PublishFlushFailure(Exception exception)
        {
            _core.SetException(_pendingException ?? exception);
            this.MarkWorkerCompleted();
        }

        public void ReturnAborted()
        {
            if (Interlocked.CompareExchange(ref _releaseFlags, 3, 0) == 0 && _ownerPool is { } pool)
            {
                pool.Return(this);
            }
        }

        public void ResetForPool()
        {
            _command = null;
            _ownerPool = null;
            _pendingResult = LogSequenceNumber.Zero;
            _pendingException = null;
            _releaseFlags = 0;
            _core.Reset();
        }

        public LogSequenceNumber GetResult(short token)
        {
            try
            {
                return _core.GetResult(token);
            }
            finally
            {
                if ((Interlocked.Or(ref _releaseFlags, 2) & 3) == 3 && _ownerPool is { } pool)
                {
                    pool.Return(this);
                }
            }
        }

        private void MarkWorkerCompleted()
        {
            if ((Interlocked.Or(ref _releaseFlags, 1) & 3) == 3 && _ownerPool is { } pool)
            {
                pool.Return(this);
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
        private LogSequenceNumber _pendingResult;
        private Exception? _pendingException;
        private int _releaseFlags;

        public StateWorkNode()
            => _core.RunContinuationsAsynchronously = true;

        public ValueTask<LogSequenceNumber> Task => new(this, _core.Version);

        public void Initialize(TState state, Action<DatabaseTransaction, TState> command, ObjectPool ownerPool)
        {
            _state = state;
            _command = command;
            _ownerPool = ownerPool;
            _pendingResult = LogSequenceNumber.Zero;
            _pendingException = null;
            _releaseFlags = 0;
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

            this.MarkWorkerCompleted();
        }

        [SuppressMessage(
            "Design",
            "CA1031:Do not catch general exception types",
            Justification = "Partition work node forwards any transaction exception to the awaiter.")]
        public bool ExecuteDeferred(
            DatabaseDataSource dataSource,
            ref LogSequenceNumber workingLsn,
            List<(LogSequenceNumber Lsn, BufferLease Payload)>? observerPayloads,
            out Exception? ioFailure)
        {
            try
            {
                LogSequenceNumber beforeLsn = workingLsn;
                _ = dataSource.ExecuteTransactionDeferred((_state, _command!), static (tx, s) =>
                {
                    s.Item2(tx, s._state);
                    return 0;
                }, ref workingLsn, observerPayloads, out _pendingResult, out ioFailure);

                if (ioFailure is not null)
                {
                    _pendingException = ioFailure;
                    return false;
                }

                return workingLsn != beforeLsn;
            }
            catch (Exception ex)
            {
                _pendingException = ex;
                ioFailure = null;
                return false;
            }
        }

        public void PublishCompletion()
        {
            if (_pendingException is not null)
            {
                _core.SetException(_pendingException);
            }
            else
            {
                _core.SetResult(_pendingResult);
            }

            this.MarkWorkerCompleted();
        }

        public void PublishFlushFailure(Exception exception)
        {
            _core.SetException(_pendingException ?? exception);
            this.MarkWorkerCompleted();
        }

        public void ReturnAborted()
        {
            if (Interlocked.CompareExchange(ref _releaseFlags, 3, 0) == 0 && _ownerPool is { } pool)
            {
                pool.Return(this);
            }
        }

        public void ResetForPool()
        {
            _state = default!;
            _command = null;
            _ownerPool = null;
            _pendingResult = LogSequenceNumber.Zero;
            _pendingException = null;
            _releaseFlags = 0;
            _core.Reset();
        }

        public LogSequenceNumber GetResult(short token)
        {
            try
            {
                return _core.GetResult(token);
            }
            finally
            {
                if ((Interlocked.Or(ref _releaseFlags, 2) & 3) == 3 && _ownerPool is { } pool)
                {
                    pool.Return(this);
                }
            }
        }

        private void MarkWorkerCompleted()
        {
            if ((Interlocked.Or(ref _releaseFlags, 1) & 3) == 3 && _ownerPool is { } pool)
            {
                pool.Return(this);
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
        private (LogSequenceNumber Lsn, TResult Result) _pendingResult;
        private Exception? _pendingException;
        private int _releaseFlags;

        public ResultWorkNode()
            => _core.RunContinuationsAsynchronously = true;

        public ValueTask<(LogSequenceNumber Lsn, TResult Result)> Task => new(this, _core.Version);

        public void Initialize(TState state, Func<DatabaseTransaction, TState, TResult> command, ObjectPool ownerPool)
        {
            _state = state;
            _command = command;
            _ownerPool = ownerPool;
            _pendingResult = default;
            _pendingException = null;
            _releaseFlags = 0;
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

            this.MarkWorkerCompleted();
        }

        [SuppressMessage(
            "Design",
            "CA1031:Do not catch general exception types",
            Justification = "Partition work node forwards any transaction exception to the awaiter.")]
        public bool ExecuteDeferred(
            DatabaseDataSource dataSource,
            ref LogSequenceNumber workingLsn,
            List<(LogSequenceNumber Lsn, BufferLease Payload)>? observerPayloads,
            out Exception? ioFailure)
        {
            try
            {
                LogSequenceNumber beforeLsn = workingLsn;
                TResult result = dataSource.ExecuteTransactionDeferred(
                    _state,
                    _command!,
                    ref workingLsn,
                    observerPayloads,
                    out LogSequenceNumber lsn,
                    out ioFailure);

                if (ioFailure is not null)
                {
                    _pendingException = ioFailure;
                    return false;
                }

                _pendingResult = (lsn, result);
                return workingLsn != beforeLsn;
            }
            catch (Exception ex)
            {
                _pendingException = ex;
                ioFailure = null;
                return false;
            }
        }

        public void PublishCompletion()
        {
            if (_pendingException is not null)
            {
                _core.SetException(_pendingException);
            }
            else
            {
                _core.SetResult(_pendingResult);
            }

            this.MarkWorkerCompleted();
        }

        public void PublishFlushFailure(Exception exception)
        {
            _core.SetException(_pendingException ?? exception);
            this.MarkWorkerCompleted();
        }

        public void ReturnAborted()
        {
            if (Interlocked.CompareExchange(ref _releaseFlags, 3, 0) == 0 && _ownerPool is { } pool)
            {
                pool.Return(this);
            }
        }

        public void ResetForPool()
        {
            _state = default!;
            _command = null;
            _ownerPool = null;
            _pendingResult = default;
            _pendingException = null;
            _releaseFlags = 0;
            _core.Reset();
        }

        public (LogSequenceNumber Lsn, TResult Result) GetResult(short token)
        {
            try
            {
                return _core.GetResult(token);
            }
            finally
            {
                if ((Interlocked.Or(ref _releaseFlags, 2) & 3) == 3 && _ownerPool is { } pool)
                {
                    pool.Return(this);
                }
            }
        }

        private void MarkWorkerCompleted()
        {
            if ((Interlocked.Or(ref _releaseFlags, 1) & 3) == 3 && _ownerPool is { } pool)
            {
                pool.Return(this);
            }
        }

        public ValueTaskSourceStatus GetStatus(short token)
            => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);
    }
}
