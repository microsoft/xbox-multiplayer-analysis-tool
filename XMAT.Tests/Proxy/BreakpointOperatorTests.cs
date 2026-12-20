// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using XMAT.Operations;
using XMAT.Operations.Captures;
using XMAT.Operations.Matching;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Proxy
{
    [Collection(IsolatedProxyTests.Name)]
    public sealed class BreakpointOperatorTests
    {
        private const string Url = "http://127.0.0.1/test";
        private static readonly Uri Target = new(Url);
        private static readonly TimeSpan InterleaveTimeout = TimeSpan.FromSeconds(5);

        [Fact]
        public async Task RunIdentityMustBeNonEmpty()
        {
            await using var queue = new BreakpointCoordinator(Url);

            Assert.Throws<ArgumentException>(() => new BreakpointOperator(queue, Guid.Empty));
        }

        [Fact]
        public async Task DecisionsReachOnlyTheRunTheyWereMadeFor()
        {
            await using var earlier = new BreakpointCoordinator(Url);
            await using var queue = new BreakpointCoordinator(Url);
            var previous = new BreakpointOperator(earlier, Guid.NewGuid());
            var target = new BreakpointOperator(queue, Guid.NewGuid());
            Assert.True(target.Generation > previous.Generation);
            Assert.Same(queue.Target, target.Target);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Task<BreakpointWaitStatus> waiting = queue.PauseAsync(new ClientRequest { RequestNumber = 6 }, Target, limit.Token);
            BreakpointOperatorView view = target.Snapshot();
            Assert.Equal(target.Generation, view.Generation);
            BreakpointPause pause = Assert.Single(view.Pending);

            Assert.Equal(BreakpointDecisionStatus.RunEnded, target.TryDecide(previous.Generation, pause.Id, resume: true));
            Assert.Equal(BreakpointDecisionStatus.NotPending, target.TryDecide(target.Generation, Guid.NewGuid(), resume: true));
            Assert.False(waiting.IsCompleted);
            Assert.Equal(BreakpointDecisionStatus.Accepted, target.TryDecide(target.Generation, pause.Id, resume: true));
            Assert.Equal(BreakpointDecisionStatus.NotPending, target.TryDecide(target.Generation, pause.Id, resume: false));
            Assert.Equal(BreakpointWaitStatus.Resumed, await waiting);

            // Once its operator has gone, a run takes no decision even for a request that is still paused.
            Task<BreakpointWaitStatus> later = queue.PauseAsync(new ClientRequest { RequestNumber = 7 }, Target, limit.Token);
            BreakpointPause next = Assert.Single(target.Snapshot().Pending);
            await target.DisposeAsync();
            await target.DisposeAsync();
            Assert.Equal(BreakpointDecisionStatus.RunEnded, target.TryDecide(target.Generation, next.Id, resume: true));
            Assert.Throws<ObjectDisposedException>(() => target.StartUpdates((_, _) => true, _ => { }, _ => { }));
            Assert.False(later.IsCompleted);
            await queue.StopAcceptingAndDrainAsync(limit.Token);
            Assert.Equal(BreakpointWaitStatus.Cancelled, await later);

            // A queue that has closed refuses as the end of the run even through an operator of the current generation.
            await using var current = new BreakpointOperator(queue, Guid.NewGuid());
            Assert.Equal(BreakpointDecisionStatus.RunEnded, current.TryDecide(current.Generation, next.Id, resume: true));
        }

        [Fact]
        public async Task SingleDecisionAdmissionDistinguishesCommittedStaleAndEndedRequests()
        {
            await using var queue = new BreakpointCoordinator(Url, capacity: 2);
            await using var target = new BreakpointOperator(queue, Guid.NewGuid());
            var operation = new BreakpointDecisionOperation();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Task<BreakpointWaitStatus> first =
                queue.PauseAsync(new ClientRequest { RequestNumber = 1 }, Target, limit.Token);
            BreakpointPause committedPause = Assert.Single(target.Snapshot().Pending);

            OperationResult<BreakpointDecisionStatus> committed =
                await operation.ExecuteAsync(
                    new(target, target.Generation, committedPause.Id, Resume: true),
                    OperationContext.None,
                    limit.Token);
            Assert.Equal(
                (OperationOutcome.Succeeded, BreakpointDecisionStatus.Accepted),
                (committed.Outcome, committed.Value));
            Assert.Equal(BreakpointWaitStatus.Resumed, await first);

            OperationResult<BreakpointDecisionStatus> stale =
                await operation.ExecuteAsync(
                    new(target, target.Generation, committedPause.Id, Resume: false),
                    OperationContext.None,
                    limit.Token);
            Assert.Equal(
                (OperationOutcome.Conflict, BreakpointDecisionStatus.NotPending),
                (stale.Outcome, stale.Value));

            Task<BreakpointWaitStatus> second =
                queue.PauseAsync(new ClientRequest { RequestNumber = 2 }, Target, limit.Token);
            BreakpointPause endedPause = Assert.Single(target.Snapshot().Pending);
            await target.DisposeAsync();
            OperationResult<BreakpointDecisionStatus> ended =
                await operation.ExecuteAsync(
                    new(target, target.Generation, endedPause.Id, Resume: false),
                    OperationContext.None,
                    limit.Token);
            Assert.Equal(
                (OperationOutcome.PrerequisiteMissing, BreakpointDecisionStatus.RunEnded),
                (ended.Outcome, ended.Value));
            Assert.False(second.IsCompleted);

            await queue.StopAcceptingAndDrainAsync(limit.Token);
            Assert.Equal(BreakpointWaitStatus.Cancelled, await second);
        }

        [Fact]
        public async Task AdmittedSingleDecisionCommitsBeforeRunEndCanComplete()
        {
            await using var queue = new BreakpointCoordinator(Url);
            await using var target = new BreakpointOperator(queue, Guid.NewGuid());
            using var limit = new CancellationTokenSource(InterleaveTimeout);
            using var admitted = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            Task<BreakpointWaitStatus> waiting =
                queue.PauseAsync(new ClientRequest { RequestNumber = 1 }, Target, limit.Token);
            BreakpointPause pause = Assert.Single(target.Snapshot().Pending);
            target.SingleDecisionAdmitted = () =>
            {
                admitted.Set();
                if (!release.Wait(InterleaveTimeout))
                {
                    throw new TimeoutException("The admitted single decision was not released.");
                }
            };

            Task<BreakpointDecisionStatus> deciding = Task.Run(
                () => target.TryDecide(target.Generation, pause.Id, resume: true));
            Assert.True(admitted.Wait(InterleaveTimeout));
            var endingStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task ending = Task.Run(async () =>
            {
                endingStarted.SetResult();
                await target.DisposeAsync();
            });
            await endingStarted.Task.WaitAsync(limit.Token);
            bool endedBeforeRelease;
            try
            {
                await ending.WaitAsync(TimeSpan.FromSeconds(1));
                endedBeforeRelease = true;
            }
            catch (TimeoutException)
            {
                endedBeforeRelease = false;
            }

            release.Set();
            Assert.Equal(BreakpointDecisionStatus.Accepted, await deciding.WaitAsync(limit.Token));
            await ending.WaitAsync(limit.Token);
            Assert.Equal(BreakpointWaitStatus.Resumed, await waiting);
            Assert.False(endedBeforeRelease);
        }

        [Fact]
        public async Task RunEndWinningSingleDecisionAdmissionNeverCommits()
        {
            await using var queue = new BreakpointCoordinator(Url);
            await using var target = new BreakpointOperator(queue, Guid.NewGuid());
            using var limit = new CancellationTokenSource(InterleaveTimeout);
            Task<BreakpointWaitStatus> waiting =
                queue.PauseAsync(new ClientRequest { RequestNumber = 1 }, Target, limit.Token);
            BreakpointPause pause = Assert.Single(target.Snapshot().Pending);
            var admitted = 0;
            target.SingleDecisionAdmitted = () => Interlocked.Increment(ref admitted);

            await target.DisposeAsync();
            OperationResult<BreakpointDecisionStatus> result =
                await new BreakpointDecisionOperation().ExecuteAsync(
                    new(target, target.Generation, pause.Id, Resume: true),
                    OperationContext.None,
                    limit.Token);

            Assert.Equal(
                (OperationOutcome.PrerequisiteMissing, BreakpointDecisionStatus.RunEnded),
                (result.Outcome, result.Value));
            Assert.Equal(0, Volatile.Read(ref admitted));
            Assert.False(waiting.IsCompleted);
            await queue.StopAcceptingAndDrainAsync(limit.Token);
            Assert.Equal(BreakpointWaitStatus.Cancelled, await waiting);
        }

        [Fact]
        public async Task LegacyStageIsUnavailableForAMultiStagePlan()
        {
            var spec = new BreakpointPlanSpec(
                1,
                BreakpointTargetScope.LoopbackOnly,
                new(
                    new(Url, "GET", HttpRequestMatchMode.Exact, HttpRequestMatchComparison.Native),
                    BreakpointCheckpointFlags.Request | BreakpointCheckpointFlags.ForwardedResponse));
            OperationResult<BreakpointPlan> compiled = await new CompileBreakpointPlanOperation().ExecuteAsync(
                spec,
                OperationContext.None,
                CancellationToken.None);
            Assert.True(compiled.Succeeded);
            await using var queue = new BreakpointCoordinator(compiled.Value);
            await using var target = new BreakpointOperator(queue, Guid.NewGuid());

            Assert.Null(target.Target);
            Assert.Equal(
                BreakpointCheckpointFlags.Request | BreakpointCheckpointFlags.ForwardedResponse,
                target.Stages);
            Assert.Throws<InvalidOperationException>(() => _ = target.Stage);
        }

        [Fact]
        public async Task DecisionOperationReportsEveryRefusalWithItsStatus()
        {
            await using var queue = new BreakpointCoordinator(Url, capacity: 2);
            await using var target = new BreakpointOperator(queue, Guid.NewGuid());
            var operation = new BreakpointDecisionOperation();
            var context = new OperationContext();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Task<BreakpointWaitStatus> first = queue.PauseAsync(new ClientRequest { RequestNumber = 1 }, Target, limit.Token);
            Task<BreakpointWaitStatus> second = queue.PauseAsync(new ClientRequest { RequestNumber = 2 }, Target, limit.Token);
            BreakpointOperatorView view = target.Snapshot();

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            var unmade = await operation.ExecuteAsync(new(target, target.Generation, view.Pending[0].Id, Resume: true), context, cancelled.Token);
            Assert.Equal(OperationOutcome.Cancelled, unmade.Outcome);
            Assert.Equal(BreakpointDecisionStatus.NotMade, unmade.Value);
            Assert.Equal(BreakpointDecisionOperation.CancelledCode, Assert.Single(unmade.Diagnostics).Code);
            Assert.False(first.IsCompleted);

            var accepted = await operation.ExecuteAsync(new(target, target.Generation, view.Pending[0].Id, Resume: false), context, limit.Token);
            Assert.Equal((OperationOutcome.Succeeded, BreakpointDecisionStatus.Accepted), (accepted.Outcome, accepted.Value));
            Assert.Empty(accepted.Diagnostics);
            Assert.Equal(BreakpointWaitStatus.Aborted, await first);

            var again = await operation.ExecuteAsync(new(target, target.Generation, view.Pending[0].Id, Resume: true), context, limit.Token);
            Assert.Equal((OperationOutcome.Conflict, BreakpointDecisionStatus.NotPending), (again.Outcome, again.Value));
            Assert.Equal(BreakpointDecisionOperation.NotPendingCode, Assert.Single(again.Diagnostics).Code);

            foreach (BreakpointDecisionRequest ended in new BreakpointDecisionRequest[]
            {
                new(target, target.Generation - 1, view.Pending[1].Id, Resume: true),
                new(null, target.Generation, view.Pending[1].Id, Resume: true),
            })
            {
                var refused = await operation.ExecuteAsync(ended, context, limit.Token);
                Assert.Equal((OperationOutcome.PrerequisiteMissing, BreakpointDecisionStatus.RunEnded), (refused.Outcome, refused.Value));
                Assert.Equal(BreakpointDecisionOperation.RunEndedCode, Assert.Single(refused.Diagnostics).Code);
            }
            Assert.False(second.IsCompleted);
            await queue.StopAcceptingAndDrainAsync(limit.Token);
            Assert.Equal(BreakpointWaitStatus.Cancelled, await second);
        }

        [Fact]
        public async Task BatchDecisionUsesOnlySnapshotIdsAndReportsEachOutcome()
        {
            await using var queue = new BreakpointCoordinator(Url, capacity: 3);
            await using var target = new BreakpointOperator(queue, Guid.NewGuid());
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Task<BreakpointWaitStatus> first = queue.PauseAsync(
                new ClientRequest { RequestNumber = 1 }, Target, limit.Token);
            Task<BreakpointWaitStatus> second = queue.PauseAsync(
                new ClientRequest { RequestNumber = 2 }, Target, limit.Token);
            BreakpointOperatorView snapshot = target.Snapshot();
            Assert.Equal(2, snapshot.Pending.Count);

            Assert.Equal(
                BreakpointDecisionStatus.Accepted,
                target.TryDecide(target.Generation, snapshot.Pending[0].Id, resume: true));
            Assert.Equal(BreakpointWaitStatus.Resumed, await first);
            Task<BreakpointWaitStatus> later = queue.PauseAsync(
                new ClientRequest { RequestNumber = 3 }, Target, limit.Token);

            var result = await new BreakpointBatchDecisionOperation().ExecuteAsync(
                new(target, snapshot, Resume: false),
                OperationContext.None,
                limit.Token);

            Assert.True(result.Succeeded);
            Assert.Equal(snapshot.Generation, result.Value.Generation);
            Assert.Equal(snapshot.Version, result.Value.SnapshotVersion);
            Assert.Equal(snapshot.Pending.Select(pause => pause.Id), result.Value.Items.Select(item => item.PauseId));
            Assert.Equal(
                [BreakpointDecisionStatus.NotPending, BreakpointDecisionStatus.Accepted],
                result.Value.Items.Select(item => item.Status));
            Assert.Equal(BreakpointWaitStatus.Aborted, await second);
            Assert.False(later.IsCompleted);

            await queue.StopAcceptingAndDrainAsync(limit.Token);
            Assert.Equal(BreakpointWaitStatus.Cancelled, await later);
        }

        [Fact]
        public async Task BatchDecisionRejectsUnavailableRunsWithoutAcceptingSnapshotItems()
        {
            await using var queue = new BreakpointCoordinator(Url);
            await using var target = new BreakpointOperator(queue, Guid.NewGuid());
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Task<BreakpointWaitStatus> waiting =
                queue.PauseAsync(new ClientRequest { RequestNumber = 1 }, Target, limit.Token);
            BreakpointOperatorView snapshot = target.Snapshot();
            BreakpointBatchDecisionRequest[] unavailable =
            [
                new(null, snapshot, Resume: true),
                new(target, snapshot with { Generation = snapshot.Generation - 1 }, Resume: true),
            ];

            foreach (BreakpointBatchDecisionRequest request in unavailable)
            {
                OperationResult<BreakpointBatchDecisionResult> result =
                    await new BreakpointBatchDecisionOperation().ExecuteAsync(
                        request,
                        OperationContext.None,
                        limit.Token);
                Assert.Equal(OperationOutcome.PrerequisiteMissing, result.Outcome);
                Assert.Equal(BreakpointDecisionOperation.RunEndedCode, Assert.Single(result.Diagnostics).Code);
                Assert.All(result.Value.Items, item => Assert.Equal(BreakpointDecisionStatus.RunEnded, item.Status));
                Assert.False(waiting.IsCompleted);
            }

            await target.DisposeAsync();
            OperationResult<BreakpointBatchDecisionResult> ended =
                await new BreakpointBatchDecisionOperation().ExecuteAsync(
                    new(target, snapshot, Resume: false),
                    OperationContext.None,
                    limit.Token);
            Assert.Equal(OperationOutcome.PrerequisiteMissing, ended.Outcome);
            Assert.Equal(BreakpointDecisionOperation.RunEndedCode, Assert.Single(ended.Diagnostics).Code);
            Assert.All(ended.Value.Items, item => Assert.Equal(BreakpointDecisionStatus.RunEnded, item.Status));
            Assert.False(waiting.IsCompleted);

            await queue.StopAcceptingAndDrainAsync(limit.Token);
            Assert.Equal(BreakpointWaitStatus.Cancelled, await waiting);
        }

        [Fact]
        public async Task BatchDecisionDistinguishesAValidEmptySnapshotFromUnavailableEmptyRuns()
        {
            await using var queue = new BreakpointCoordinator(Url);
            await using var target = new BreakpointOperator(queue, Guid.NewGuid());
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            BreakpointOperatorView empty = target.Snapshot();
            Assert.Empty(empty.Pending);

            OperationResult<BreakpointBatchDecisionResult> valid =
                await new BreakpointBatchDecisionOperation().ExecuteAsync(
                    new(target, empty, Resume: true),
                    OperationContext.None,
                    limit.Token);
            Assert.True(valid.Succeeded);
            Assert.Empty(valid.Diagnostics);
            Assert.Empty(valid.Value.Items);

            foreach (BreakpointBatchDecisionRequest request in new BreakpointBatchDecisionRequest[]
            {
                new(null, empty, Resume: true),
                new(target, empty with { Generation = empty.Generation - 1 }, Resume: true),
            })
            {
                OperationResult<BreakpointBatchDecisionResult> unavailable =
                    await new BreakpointBatchDecisionOperation().ExecuteAsync(
                        request,
                        OperationContext.None,
                        limit.Token);
                Assert.Equal(OperationOutcome.PrerequisiteMissing, unavailable.Outcome);
                Assert.Equal(BreakpointDecisionOperation.RunEndedCode, Assert.Single(unavailable.Diagnostics).Code);
                Assert.Empty(unavailable.Value.Items);
            }

            await queue.StopAcceptingAndDrainAsync(limit.Token);
            OperationResult<BreakpointBatchDecisionResult> unavailableRun =
                await new BreakpointBatchDecisionOperation().ExecuteAsync(
                    new(target, empty, Resume: true),
                    OperationContext.None,
                    limit.Token);
            Assert.Equal(OperationOutcome.PrerequisiteMissing, unavailableRun.Outcome);
            Assert.Equal(BreakpointDecisionOperation.RunEndedCode, Assert.Single(unavailableRun.Diagnostics).Code);
            Assert.Empty(unavailableRun.Value.Items);

            await target.DisposeAsync();
            OperationResult<BreakpointBatchDecisionResult> ended =
                await new BreakpointBatchDecisionOperation().ExecuteAsync(
                    new(target, empty, Resume: false),
                    OperationContext.None,
                    limit.Token);
            Assert.Equal(OperationOutcome.PrerequisiteMissing, ended.Outcome);
            Assert.Equal(BreakpointDecisionOperation.RunEndedCode, Assert.Single(ended.Diagnostics).Code);
            Assert.Empty(ended.Value.Items);
        }

        [Fact]
        public async Task CancellingBatchBeforeCommitChangesNoneOfItsSnapshot()
        {
            await using var queue = new BreakpointCoordinator(Url, capacity: 2);
            await using var target = new BreakpointOperator(queue, Guid.NewGuid());
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Task<BreakpointWaitStatus>[] waiting =
            [
                queue.PauseAsync(new ClientRequest { RequestNumber = 1 }, Target, limit.Token),
                queue.PauseAsync(new ClientRequest { RequestNumber = 2 }, Target, limit.Token),
            ];
            BreakpointOperatorView snapshot = target.Snapshot();
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();

            var result = await new BreakpointBatchDecisionOperation().ExecuteAsync(
                new(target, snapshot, Resume: true),
                OperationContext.None,
                cancelled.Token);

            Assert.Equal(OperationOutcome.Cancelled, result.Outcome);
            Assert.Equal(snapshot.Generation, result.Value.Generation);
            Assert.Equal(snapshot.Version, result.Value.SnapshotVersion);
            Assert.Equal(snapshot.Pending.Select(pause => pause.Id), result.Value.Items.Select(item => item.PauseId));
            Assert.All(result.Value.Items, item => Assert.Equal(BreakpointDecisionStatus.NotMade, item.Status));
            Assert.All(waiting, pause => Assert.False(pause.IsCompleted));
            Assert.Equal(
                snapshot.Pending.Select(pause => pause.Id),
                target.Snapshot().Pending.Select(pause => pause.Id));

            await queue.StopAcceptingAndDrainAsync(limit.Token);
            Assert.Equal([BreakpointWaitStatus.Cancelled, BreakpointWaitStatus.Cancelled], await Task.WhenAll(waiting));
        }

        [Fact]
        public async Task BatchDecisionReportsAnExpiredSnapshotItemWithoutDecidingIt()
        {
            var clock = new BreakpointCoordinatorTests.ManualClock();
            await using var queue = new BreakpointCoordinator(Url, clock: clock);
            await using var target = new BreakpointOperator(queue, Guid.NewGuid());
            using var client = new CancellationTokenSource();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Task<BreakpointWaitStatus> waiting =
                queue.PauseAsync(new ClientRequest { RequestNumber = 1 }, Target, client.Token);
            BreakpointOperatorView snapshot = target.Snapshot();
            clock.Advance(BreakpointCoordinator.MaximumPauseDuration);

            var result = await new BreakpointBatchDecisionOperation().ExecuteAsync(
                new(target, snapshot, Resume: true),
                OperationContext.None,
                limit.Token);

            Assert.True(result.Succeeded);
            BreakpointBatchDecisionItem item = Assert.Single(result.Value.Items);
            Assert.Equal(snapshot.Pending[0].Id, item.PauseId);
            Assert.Equal(BreakpointDecisionStatus.NotPending, item.Status);
            Assert.False(waiting.IsCompleted);

            client.Cancel();
            Assert.Equal(BreakpointWaitStatus.Cancelled, await waiting);
        }

        [Fact]
        public async Task UpdatesKeepOneActionWaitingThatAppliesTheLatestView()
        {
            await using var queue = new BreakpointCoordinator(Url, capacity: 5);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var target = new BreakpointOperator(queue, Guid.NewGuid());
            var posted = new ManualQueue();
            var views = new List<BreakpointOperatorView>();
            var losses = new List<Exception>();

            // A pause admitted before the updates start is in the first view.
            Task<BreakpointWaitStatus> first = queue.PauseAsync(new ClientRequest { RequestNumber = 1 }, Target, limit.Token);
            target.StartUpdates(posted.Post, views.Add, losses.Add);
            Assert.Throws<InvalidOperationException>(() => target.StartUpdates(posted.Post, views.Add, losses.Add));

            (Action initial, _) = await posted.NextAsync(limit.Token);
            Task<BreakpointWaitStatus> second = queue.PauseAsync(new ClientRequest { RequestNumber = 2 }, Target, limit.Token);
            Task<BreakpointWaitStatus> third = queue.PauseAsync(new ClientRequest { RequestNumber = 3 }, Target, limit.Token);
            await Task.Delay(200, limit.Token);
            Assert.Equal(1, posted.Accepted);
            Assert.Empty(views);

            initial();
            BreakpointOperatorView view = Assert.Single(views);
            Assert.Equal(target.Generation, view.Generation);
            Assert.Equal([1, 2, 3], view.Pending.Select(pause => pause.RequestNumber));
            Assert.Equal(queue.Version, view.Version);

            // A change after the action ran posts another.
            Assert.Equal(BreakpointDecisionStatus.Accepted, target.TryDecide(target.Generation, view.Pending[0].Id, resume: true));
            (Action next, _) = await posted.NextAsync(limit.Token);
            Assert.Equal(BreakpointWaitStatus.Resumed, await first);
            next();
            Assert.Equal([2, 3], views[^1].Pending.Select(pause => pause.RequestNumber));
            Assert.True(views[^1].Version > view.Version);

            // An action still waiting when the operator is disposed neither applies nor reports a loss.
            Assert.Equal(BreakpointDecisionStatus.Accepted, target.TryDecide(target.Generation, views[^1].Pending[0].Id, resume: false));
            (Action late, Action lateDiscarded) = await posted.NextAsync(limit.Token);
            await target.DisposeAsync();
            int applied = views.Count;
            late();
            lateDiscarded();
            Assert.Equal(applied, views.Count);
            Assert.Empty(losses);
            Assert.False(target.IsLost);

            // Nor does a change after disposal post anything.
            Task<BreakpointWaitStatus> fourth = queue.PauseAsync(new ClientRequest { RequestNumber = 4 }, Target, limit.Token);
            await Task.Delay(200, limit.Token);
            Assert.Empty(posted.Drain());

            await queue.StopAcceptingAndDrainAsync(limit.Token);
            Assert.Equal(BreakpointWaitStatus.Aborted, await second);
            Assert.Equal(BreakpointWaitStatus.Cancelled, await third);
            Assert.Equal(BreakpointWaitStatus.Cancelled, await fourth);
        }

        [Fact]
        public async Task TheCaptureEndingShowsNoPausesAndRefusesDecisionsWithoutALoss()
        {
            await using var queue = new BreakpointCoordinator(Url);
            using var ending = new CancellationTokenSource();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            queue.ClaimForRun(System.Net.IPAddress.Loopback, ending.Token);
            await using var target = new BreakpointOperator(queue, Guid.NewGuid());
            var posted = new ManualQueue();
            var views = new List<BreakpointOperatorView>();
            var losses = new List<Exception>();
            Task<BreakpointWaitStatus> waiting = queue.PauseAsync(new ClientRequest { RequestNumber = 4 }, Target, limit.Token);
            target.StartUpdates(posted.Post, views.Add, losses.Add);
            (Action initial, _) = await posted.NextAsync(limit.Token);
            initial();
            BreakpointPause pause = Assert.Single(views[^1].Pending);

            ending.Cancel();
            (Action ended, _) = await posted.NextAsync(limit.Token);
            ended();
            Assert.Empty(views[^1].Pending);
            Assert.Equal(BreakpointDecisionStatus.RunEnded, target.TryDecide(target.Generation, pause.Id, resume: true));
            Assert.Empty(losses);
            Assert.False(target.IsLost);
            Assert.False(waiting.IsCompleted);

            await queue.StopAcceptingAndDrainAsync(limit.Token);
            Assert.Equal(BreakpointWaitStatus.Cancelled, await waiting);
        }

        [Theory]
        [InlineData("refused")]
        [InlineData("post-throws")]
        [InlineData("discarded")]
        [InlineData("apply-throws")]
        public async Task AnUpdateNobodyCanSeeLosesTheOperatorOnce(string failure)
        {
            await using var queue = new BreakpointCoordinator(Url, capacity: 2);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task<BreakpointWaitStatus> waiting = queue.PauseAsync(new ClientRequest { RequestNumber = 8 }, Target, limit.Token);
            var target = new BreakpointOperator(queue, Guid.NewGuid());
            var posted = new ManualQueue
            {
                Accept = _ => failure switch
                {
                    "refused" => false,
                    "post-throws" => throw new InvalidOperationException("The queue is not accepting work."),
                    _ => true,
                },
            };
            var views = new List<BreakpointOperatorView>();
            var lost = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
            int losses = 0;
            target.StartUpdates(
                posted.Post,
                view =>
                {
                    if (failure == "apply-throws")
                        throw new InvalidOperationException("The view failed.");
                    views.Add(view);
                },
                reason =>
                {
                    Interlocked.Increment(ref losses);
                    lost.TrySetResult(reason);
                });

            Action apply = null, discarded = null;
            if (failure is "discarded" or "apply-throws")
                (apply, discarded) = await posted.NextAsync(limit.Token);
            if (failure == "discarded")
                discarded();
            else
                apply?.Invoke();

            Assert.NotNull(await lost.Task.WaitAsync(limit.Token));
            Assert.True(target.IsLost);
            BreakpointPause pause = Assert.Single(queue.SnapshotForOperator().Pending);
            Assert.Equal(BreakpointDecisionStatus.RunEnded, target.TryDecide(target.Generation, pause.Id, resume: true));

            // The updates end: a later change posts nothing, and a late action neither applies nor reports again.
            int attempts = posted.Attempts;
            Task<BreakpointWaitStatus> later = queue.PauseAsync(new ClientRequest { RequestNumber = 9 }, Target, limit.Token);
            await Task.Delay(200, limit.Token);
            Assert.Equal(attempts, posted.Attempts);
            apply?.Invoke();
            discarded?.Invoke();
            Assert.Empty(views);
            Assert.Equal(1, Volatile.Read(ref losses));

            // Losing the operator does not end the pauses: the capture that owns the queue does.
            await target.DisposeAsync();
            Assert.False(waiting.IsCompleted);
            await queue.StopAcceptingAndDrainAsync(limit.Token);
            Assert.Equal(BreakpointWaitStatus.Cancelled, await waiting);
            Assert.Equal(BreakpointWaitStatus.Cancelled, await later);
            Assert.Equal(1, Volatile.Read(ref losses));
        }

        // Stands in for the desktop's update queue: it keeps posted actions until the test runs them.
        private sealed class ManualQueue
        {
            private readonly object _gate = new();
            private readonly Queue<(Action Apply, Action Discarded)> _actions = new();
            private TaskCompletionSource _posted = new(TaskCreationOptions.RunContinuationsAsynchronously);

            internal Func<int, bool> Accept { get; init; } = _ => true;
            internal int Attempts { get { lock (_gate) return _attempts; } }
            internal int Accepted { get { lock (_gate) return _accepted; } }
            private int _attempts;
            private int _accepted;

            internal bool Post(Action action, Action discarded)
            {
                lock (_gate)
                {
                    if (!Accept(++_attempts)) return false;
                    _accepted++;
                    _actions.Enqueue((action, discarded));
                    _posted.TrySetResult();
                    return true;
                }
            }

            internal async Task<(Action Apply, Action Discarded)> NextAsync(CancellationToken cancellation)
            {
                while (true)
                {
                    Task posted;
                    lock (_gate)
                    {
                        if (_actions.TryDequeue(out var action)) return action;
                        if (_posted.Task.IsCompleted) _posted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                        posted = _posted.Task;
                    }
                    await posted.WaitAsync(cancellation);
                }
            }

            internal (Action Apply, Action Discarded)[] Drain()
            {
                lock (_gate)
                {
                    var actions = _actions.ToArray();
                    _actions.Clear();
                    return actions;
                }
            }
        }
    }
}
