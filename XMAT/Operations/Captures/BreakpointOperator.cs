// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Operations.Captures
{
    // NotMade distinguishes cancellation-before-decision from an accepted or refused decision.
    internal enum BreakpointDecisionStatus { NotMade, NotPending, RunEnded, Accepted }

    // Atomic generation/version view in admission order.
    internal sealed record BreakpointOperatorView(long Generation, long Version, IReadOnlyList<BreakpointPause> Pending);

    internal sealed class BreakpointOperator : IAsyncDisposable
    {
        private static long s_lastGeneration;

        private readonly BreakpointCoordinator _queue;
        private readonly CancellationTokenSource _ending = new();
        private Task _updates = Task.CompletedTask;
        private Action<Exception> _lost;
        private int _updatesStarted;
        private int _applyWaiting;
        private int _isLost;

        internal BreakpointOperator(BreakpointCoordinator queue)
        {
            _queue = queue ?? throw new ArgumentNullException(nameof(queue));
            Generation = NextGeneration();
        }

        private static long NextGeneration() => Interlocked.Increment(ref s_lastGeneration);

        // Unique in this process, so a decision or view from another run never applies to this one.
        internal long Generation { get; }
        internal BreakpointTarget Target => _queue.Target;
        internal BreakpointStage Stage => Target.Stage;
        internal int Capacity => _queue.Capacity;
        internal long ByteLimit => _queue.ByteLimit;
        internal TimeSpan MaximumPause => _queue.MaximumPause;

        internal bool IsLost => Volatile.Read(ref _isLost) != 0;

        internal bool IsRevoked => _queue.IsRevoked;

        internal BreakpointOperatorView Snapshot()
        {
            BreakpointQueueSnapshot snapshot = _queue.SnapshotForOperator();
            return new(Generation, snapshot.Version, snapshot.Pending);
        }

        // Observer projection omits decision IDs and request identity/content.
        internal IReadOnlyList<BreakpointPauseSummary> Summaries() => _queue.SnapshotPending();

        internal TimeSpan Remaining(BreakpointPause pause) => _queue.Remaining(pause);

        internal BreakpointDecisionStatus TryDecide(long generation, Guid pauseId, bool resume)
        {
            if (generation != Generation || _ending.IsCancellationRequested || IsLost)
            {
                return BreakpointDecisionStatus.RunEnded;
            }
            return _queue.Decide(pauseId, resume);
        }

        internal ValueTask<BreakpointPause> ReadNextAsync(CancellationToken cancellation) => _queue.ReadNextAsync(cancellation);

        // POST must never run inline. Coalesce to the latest view; post/apply loss invokes LOST once.
        internal void StartUpdates(
            Func<Action, Action, bool> post, Action<BreakpointOperatorView> apply, Action<Exception> lost)
        {
            ArgumentNullException.ThrowIfNull(post);
            ArgumentNullException.ThrowIfNull(apply);
            ArgumentNullException.ThrowIfNull(lost);
            if (Interlocked.Exchange(ref _updatesStarted, 1) != 0)
            {
                throw new InvalidOperationException("The operator's updates have already started.");
            }
            ObjectDisposedException.ThrowIf(_ending.IsCancellationRequested, this);
            _lost = lost;
            CancellationToken ending = _ending.Token;
            _updates = Task.Run(() => PostUpdatesAsync(post, apply, ending), CancellationToken.None);
        }

        private async Task PostUpdatesAsync(
            Func<Action, Action, bool> post, Action<BreakpointOperatorView> apply, CancellationToken ending)
        {
            void Apply()
            {
                Volatile.Write(ref _applyWaiting, 0);
                if (ending.IsCancellationRequested || IsLost)
                {
                    return;
                }
                try
                {
                    apply(Snapshot());
                }
                catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
                {
                    Lose(exception);
                }
            }

            void Discarded() => Lose(new InvalidOperationException("The breakpoint view update was discarded before it ran."));

            long seen = -1;
            try
            {
                while (!IsLost)
                {
                    seen = await _queue.WaitForChangeAsync(seen, ending).ConfigureAwait(false);

                    if (IsLost || Interlocked.CompareExchange(ref _applyWaiting, 1, 0) != 0)
                    {
                        continue;
                    }
                    Exception failure = null;
                    try
                    {
                        if (!post(Apply, Discarded))
                        {
                            failure = new InvalidOperationException("The breakpoint view update was refused.");
                        }
                    }
                    catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
                    {
                        failure = exception;
                    }
                    if (failure != null)
                    {
                        Lose(failure);
                    }
                }
            }
            catch (OperationCanceledException) when (ending.IsCancellationRequested)
            {
                // Disposal ended the update loop.
            }
        }

        private void Lose(Exception reason)
        {
            if (_ending.IsCancellationRequested || Interlocked.Exchange(ref _isLost, 1) != 0)
            {
                return;
            }
            _lost(reason);
        }

        // Stop updates without ending pauses; call outside locks used by posting/apply.
        public async ValueTask DisposeAsync()
        {
            if (!_ending.IsCancellationRequested)
            {
                await _ending.CancelAsync().ConfigureAwait(false);
            }
            using (_ending)
            {
                await _updates.ConfigureAwait(false);
            }
        }
    }
}
