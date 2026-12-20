// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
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
        private readonly object _decisionGate = new();
        private readonly CancellationTokenSource _ending = new();
        private Task _updates = Task.CompletedTask;
        private Action<Exception> _lost;
        private int _updatesStarted;
        private int _applyWaiting;
        private int _isLost;
        private bool _decisionAdmissionEnded;
        private bool _disposing;
        private readonly Guid _runId;
        private BreakpointEditTarget _editTarget;

        [TestSeam]
        internal Action SingleDecisionAdmitted { get; set; }

        internal BreakpointOperator(BreakpointCoordinator queue, Guid runId)
        {
            _queue = queue ?? throw new ArgumentNullException(nameof(queue));
            if (runId == Guid.Empty)
            {
                throw new ArgumentException("The proxy run ID is required.", nameof(runId));
            }
            _runId = runId;
            Generation = NextGeneration();
        }

        private static long NextGeneration() => Interlocked.Increment(ref s_lastGeneration);

        // Unique in this process, so a decision or view from another run never applies to this one.
        internal long Generation { get; }
        internal Guid RunId => _runId;
        internal BreakpointEditTarget EditTarget => Volatile.Read(ref _editTarget);
        internal BreakpointPlan Plan => _queue.Plan;
        internal BreakpointTarget Target => _queue.Target;
        internal BreakpointStage Stage => Target?.Stage ??
            throw new InvalidOperationException("A Match rule does not expose the Exact loopback URL stage property.");
        internal BreakpointCheckpointFlags Stages => Plan.Stages;
        internal IReadOnlySet<int> StatusCodes => Plan.StatusCodes;
        internal int Capacity => _queue.Capacity;
        internal long ByteLimit => _queue.ByteLimit;
        internal TimeSpan MaximumPause => _queue.MaximumPause;

        internal bool IsLost => Volatile.Read(ref _isLost) != 0;

        internal bool IsRevoked => _queue.IsRevoked;

        internal BreakpointEditTarget PublishCaptureIdentity(BreakpointCaptureIdentity identity)
        {
            ArgumentNullException.ThrowIfNull(identity);
            lock (_decisionGate)
            {
                if (_decisionAdmissionEnded || IsLost)
                {
                    throw new InvalidOperationException("The breakpoint run has ended.");
                }
                if (_editTarget != null)
                {
                    if (_editTarget.Capture != identity)
                    {
                        throw new InvalidOperationException(
                            "The breakpoint run already has another capture identity.");
                    }
                    return _editTarget;
                }
                _editTarget = new(this, identity);
                return _editTarget;
            }
        }

        internal void RetireCaptureIdentity()
        {
            lock (_decisionGate)
            {
                _editTarget = null;
            }
        }

        internal BreakpointEditDecisionStatus GetEditContext(
            BreakpointEditTarget target,
            BreakpointPauseIdentity identity,
            out BreakpointEditContext context)
        {
            lock (_decisionGate)
            {
                BreakpointEditDecisionStatus status = ValidateIdentity(target, identity);
                if (status != BreakpointEditDecisionStatus.Accepted)
                {
                    context = null;
                    return status;
                }
                return _queue.GetEditContext(
                    identity.PauseId,
                    identity.Revision,
                    identity,
                    out context);
            }
        }

        internal BreakpointEditCommit CommitEdit(
            BreakpointEditTarget target,
            BreakpointPauseIdentity identity,
            BreakpointEditCandidate candidate)
        {
            lock (_decisionGate)
            {
                BreakpointEditDecisionStatus status = ValidateIdentity(target, identity);
                return status == BreakpointEditDecisionStatus.Accepted
                    ? _queue.CommitEdit(identity.PauseId, identity.Revision, identity, candidate)
                    : new(status, null, null, null, null);
            }
        }

        private BreakpointEditDecisionStatus ValidateIdentity(
            BreakpointEditTarget target,
            BreakpointPauseIdentity identity)
        {
            BreakpointEditTarget current = _editTarget;
            if (_decisionAdmissionEnded || IsLost || current == null)
            {
                return BreakpointEditDecisionStatus.RunEnded;
            }
            if (!ReferenceEquals(target, current) ||
                identity == null ||
                identity.CaptureId != target.CaptureId ||
                identity.CaptureEpoch != target.CaptureEpoch ||
                identity.RunId != RunId ||
                identity.OperatorGeneration != Generation)
            {
                return BreakpointEditDecisionStatus.StaleIdentity;
            }
            return BreakpointEditDecisionStatus.Accepted;
        }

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
            lock (_decisionGate)
            {
                if (generation != Generation || _decisionAdmissionEnded || IsLost)
                {
                    return BreakpointDecisionStatus.RunEnded;
                }
                SingleDecisionAdmitted?.Invoke();
                return _queue.Decide(pauseId, resume);
            }
        }

        internal bool TryDecide(
            long generation,
            IReadOnlyList<Guid> pauseIds,
            bool resume,
            out IReadOnlyList<BreakpointBatchDecisionItem> items)
        {
            ArgumentNullException.ThrowIfNull(pauseIds);
            lock (_decisionGate)
            {
                if (generation != Generation || _decisionAdmissionEnded || IsLost)
                {
                    items = RunEnded(pauseIds);
                    return false;
                }
                return _queue.TryDecide(pauseIds, resume, out items);
            }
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
            lock (_decisionGate)
            {
                _decisionAdmissionEnded = true;
            }
            _lost(reason);
        }

        // Stop updates without ending pauses; call outside locks used by posting/apply.
        public async ValueTask DisposeAsync()
        {
            bool cancel;
            lock (_decisionGate)
            {
                cancel = !_disposing;
                _disposing = true;
                _decisionAdmissionEnded = true;
            }
            if (cancel)
            {
                RetireCaptureIdentity();
                await _ending.CancelAsync().ConfigureAwait(false);
            }
            using (_ending)
            {
                await _updates.ConfigureAwait(false);
            }
        }

        private static IReadOnlyList<BreakpointBatchDecisionItem> RunEnded(IReadOnlyList<Guid> pauseIds) =>
            Array.AsReadOnly(pauseIds
                .Select(id => new BreakpointBatchDecisionItem(id, BreakpointDecisionStatus.RunEnded))
                .ToArray());
    }
}
