// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace XMAT
{
    internal sealed class BatchedDispatcherQueue
    {
        internal int PendingCount
        {
            get
            {
                lock (_syncRoot)
                {
                    return _pendingActions.Count;
                }
            }
        }

        internal BatchedDispatcherQueue(
            Dispatcher dispatcher,
            int batchSize,
            Action<Exception> errorHandler = null)
        {
            _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(batchSize);
            _batchSize = batchSize;
            _errorHandler = errorHandler;
        }

        internal void StartAccepting()
        {
            lock (_syncRoot)
            {
                if (_isAccepting || _isDrainScheduled || _pendingActions.Count != 0)
                {
                    throw new InvalidOperationException(
                        "Cannot restart while dispatcher work is pending.");
                }

                _isAccepting = true;
                _drained = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        internal bool TryEnqueue(Action action) => TryEnqueue(action, null);

        // After TryEnqueue accepts an item, DISCARDED replaces ACTION if shutdown or batch abort later drops it.
        // It may run immediately on any thread, never under the queue lock.
        internal bool TryEnqueue(Action action, Action discarded)
        {
            ArgumentNullException.ThrowIfNull(action);

            var scheduleDrain = false;
            lock (_syncRoot)
            {
                if (!_isAccepting)
                {
                    return false;
                }

                _pendingActions.Enqueue(new(action, discarded));
                if (!_isDrainScheduled)
                {
                    _isDrainScheduled = true;
                    scheduleDrain = true;
                }
            }

            if (scheduleDrain)
            {
                ScheduleDrain();
            }

            return true;
        }

        internal Task CompleteAndDrainAsync()
        {
            lock (_syncRoot)
            {
                _isAccepting = false;
                CompleteDrainIfReady();
                return _drained?.Task ?? Task.CompletedTask;
            }
        }

        private void ScheduleDrain()
        {
            if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            {
                FailDrain(new InvalidOperationException(
                    "The UI dispatcher shut down before capture updates drained."));
                return;
            }

            try
            {
                var operation = _dispatcher.BeginInvoke(
                    DispatcherPriority.Background,
                    new Action(DrainBatch));
                operation.Aborted += (sender, args) =>
                    FailDrain(new TaskCanceledException(
                        "The UI dispatcher aborted a capture update batch."));

                if (operation.Status == DispatcherOperationStatus.Aborted)
                {
                    FailDrain(new TaskCanceledException(
                        "The UI dispatcher aborted a capture update batch."));
                }
            }
            catch (Exception ex)
            {
                FailDrain(ex);
            }
        }

        private void DrainBatch()
        {
            for (var index = 0; index < _batchSize; index++)
            {
                PendingAction pending;
                lock (_syncRoot)
                {
                    if (_pendingActions.Count == 0)
                    {
                        _isDrainScheduled = false;
                        CompleteDrainIfReady();
                        return;
                    }

                    pending = _pendingActions.Dequeue();
                }

                try
                {
                    pending.Action();
                }
                catch (Exception ex)
                {
                    _errorHandler?.Invoke(ex);
                }
            }

            lock (_syncRoot)
            {
                if (_pendingActions.Count == 0)
                {
                    _isDrainScheduled = false;
                    CompleteDrainIfReady();
                    return;
                }
            }

            ScheduleDrain();
        }

        private void CompleteDrainIfReady()
        {
            if (!_isAccepting &&
                !_isDrainScheduled &&
                _pendingActions.Count == 0)
            {
                _drained?.TrySetResult();
            }
        }

        private void FailDrain(Exception exception)
        {
            PendingAction[] dropped;
            lock (_syncRoot)
            {
                _isAccepting = false;
                _isDrainScheduled = false;
                dropped = _pendingActions.ToArray();
                _pendingActions.Clear();
                _drained?.TrySetException(exception);
            }

            foreach (PendingAction pending in dropped)
            {
                if (pending.Discarded == null)
                {
                    continue;
                }
                try
                {
                    pending.Discarded();
                }
                catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
                {
                    _errorHandler?.Invoke(ex);
                }
            }
        }

        private readonly record struct PendingAction(Action Action, Action Discarded);

        private readonly object _syncRoot = new();
        private readonly Dispatcher _dispatcher;
        private readonly int _batchSize;
        private readonly Action<Exception> _errorHandler;
        private readonly Queue<PendingAction> _pendingActions = new();
        private bool _isAccepting;
        private bool _isDrainScheduled;
        private TaskCompletionSource _drained;
    }
}
