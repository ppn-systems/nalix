// Copyright (c) 2026 PPN Corporation. All rights reserved.
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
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

    /// <summary>
    /// Keeps the nodes of one type for reuse. They belong to no partition, and a caller normally gets back those it returned itself.
    /// </summary>
    private static class WorkNodePool<TNode>
        where TNode : class, new()
    {
        private const int Capacity = 1024;

        private static readonly ConcurrentQueue<TNode> s_nodes = new();

        public static TNode Rent() => s_nodes.TryDequeue(out TNode? node) ? node : new TNode();

        public static void Return(TNode node)
        {
            if (s_nodes.Count < Capacity)
            {
                s_nodes.Enqueue(node);
            }
        }
    }

    /// <summary>
    /// A queued transaction, and the task its caller awaits. It goes back to the pool when both the worker and the caller are done with it.
    /// </summary>
    private abstract class WorkNode<TOutcome> : IPartitionWorkNode, IValueTaskSource<TOutcome>
    {
        private const int WorkerDone = 1;
        private const int CallerDone = 2;
        private const int AllDone = WorkerDone | CallerDone;

        private ManualResetValueTaskSourceCore<TOutcome> _core;
        private TOutcome _outcome = default!;
        private Exception? _exception;
        private int _releaseFlags;

        protected WorkNode()
            => _core.RunContinuationsAsynchronously = true;

        public ValueTask<TOutcome> Task => new(this, _core.Version);

        /// <summary>Runs the command in a transaction of its own.</summary>
        protected abstract TOutcome Run(DatabaseDataSource dataSource);

        /// <summary>Runs the command as one of a batch, which is flushed later.</summary>
        protected abstract TOutcome RunDeferred(
            DatabaseDataSource dataSource,
            ref LogSequenceNumber workingLsn,
            List<(LogSequenceNumber Lsn, BufferLease Payload)>? observerPayloads,
            out Exception? ioFailure);

        /// <summary>Drops what the node refers to and gives it to the pool of its type.</summary>
        protected abstract void Recycle();

        [SuppressMessage(
            "Design",
            "CA1031:Do not catch general exception types",
            Justification = "Partition work node forwards any transaction exception to the awaiter.")]
        public void ExecuteAndComplete(DatabaseDataSource dataSource)
        {
            try
            {
                _outcome = this.Run(dataSource);
            }
            catch (Exception ex)
            {
                _exception = ex;
            }

            this.PublishCompletion();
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
                _outcome = this.RunDeferred(dataSource, ref workingLsn, observerPayloads, out ioFailure);
                _exception = ioFailure;
                return ioFailure is null && workingLsn != beforeLsn;
            }
            catch (Exception ex)
            {
                _exception = ex;
                ioFailure = null;
                return false;
            }
        }

        public void PublishCompletion()
        {
            if (_exception is not null)
            {
                _core.SetException(_exception);
            }
            else
            {
                _core.SetResult(_outcome);
            }

            this.Release(WorkerDone);
        }

        public void PublishFlushFailure(Exception exception)
        {
            _core.SetException(_exception ?? exception);
            this.Release(WorkerDone);
        }

        public void ReturnAborted()
        {
            if (Interlocked.CompareExchange(ref _releaseFlags, AllDone, 0) == 0)
            {
                this.Recycle();
            }
        }

        protected void Reset()
        {
            _outcome = default!;
            _exception = null;
            _releaseFlags = 0;
            _core.Reset();
        }

        public TOutcome GetResult(short token)
        {
            try
            {
                return _core.GetResult(token);
            }
            finally
            {
                this.Release(CallerDone);
            }
        }

        public ValueTaskSourceStatus GetStatus(short token)
            => _core.GetStatus(token);

        public void OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
            => _core.OnCompleted(continuation, state, token, flags);

        private void Release(int side)
        {
            // Interlocked.Or returns the flags from before, so only the second side sees both.
            if (((Interlocked.Or(ref _releaseFlags, side) | side) & AllDone) == AllDone)
            {
                this.Recycle();
            }
        }
    }

    private sealed class ActionWorkNode : WorkNode<LogSequenceNumber>
    {
        private Action<DatabaseTransaction>? _command;

        public void Initialize(Action<DatabaseTransaction> command) => _command = command;

        protected override LogSequenceNumber Run(DatabaseDataSource dataSource)
            => dataSource.ExecuteTransaction(_command!);

        protected override LogSequenceNumber RunDeferred(
            DatabaseDataSource dataSource,
            ref LogSequenceNumber workingLsn,
            List<(LogSequenceNumber Lsn, BufferLease Payload)>? observerPayloads,
            out Exception? ioFailure)
        {
            _ = dataSource.ExecuteTransactionDeferred(_command!, static (tx, command) =>
            {
                command(tx);
                return 0;
            }, ref workingLsn, observerPayloads, out LogSequenceNumber lsn, out ioFailure);
            return lsn;
        }

        protected override void Recycle()
        {
            this.Reset();
            _command = null;
            WorkNodePool<ActionWorkNode>.Return(this);
        }
    }

    private sealed class StateWorkNode<TState> : WorkNode<LogSequenceNumber>
    {
        private TState _state = default!;
        private Action<DatabaseTransaction, TState>? _command;

        public void Initialize(TState state, Action<DatabaseTransaction, TState> command)
        {
            _state = state;
            _command = command;
        }

        protected override LogSequenceNumber Run(DatabaseDataSource dataSource)
            => dataSource.ExecuteTransaction(_state, _command!);

        protected override LogSequenceNumber RunDeferred(
            DatabaseDataSource dataSource,
            ref LogSequenceNumber workingLsn,
            List<(LogSequenceNumber Lsn, BufferLease Payload)>? observerPayloads,
            out Exception? ioFailure)
        {
            _ = dataSource.ExecuteTransactionDeferred((State: _state, Command: _command!), static (tx, work) =>
            {
                work.Command(tx, work.State);
                return 0;
            }, ref workingLsn, observerPayloads, out LogSequenceNumber lsn, out ioFailure);
            return lsn;
        }

        protected override void Recycle()
        {
            this.Reset();
            _state = default!;
            _command = null;
            WorkNodePool<StateWorkNode<TState>>.Return(this);
        }
    }

    private sealed class ResultWorkNode<TState, TResult> : WorkNode<(LogSequenceNumber Lsn, TResult Result)>
    {
        private TState _state = default!;
        private Func<DatabaseTransaction, TState, TResult>? _command;

        public void Initialize(TState state, Func<DatabaseTransaction, TState, TResult> command)
        {
            _state = state;
            _command = command;
        }

        protected override (LogSequenceNumber Lsn, TResult Result) Run(DatabaseDataSource dataSource)
        {
            TResult result = dataSource.ExecuteTransaction(_state, _command!, out LogSequenceNumber lsn);
            return (lsn, result);
        }

        protected override (LogSequenceNumber Lsn, TResult Result) RunDeferred(
            DatabaseDataSource dataSource,
            ref LogSequenceNumber workingLsn,
            List<(LogSequenceNumber Lsn, BufferLease Payload)>? observerPayloads,
            out Exception? ioFailure)
        {
            TResult result = dataSource.ExecuteTransactionDeferred(
                _state,
                _command!,
                ref workingLsn,
                observerPayloads,
                out LogSequenceNumber lsn,
                out ioFailure);
            return (lsn, result);
        }

        protected override void Recycle()
        {
            this.Reset();
            _state = default!;
            _command = null;
            WorkNodePool<ResultWorkNode<TState, TResult>>.Return(this);
        }
    }
}
