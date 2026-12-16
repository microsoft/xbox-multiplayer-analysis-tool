// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using XMAT.Operations;
using XMAT.Operations.Captures;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Proxy
{
    public sealed class BreakpointOperatorTests
    {
        private const string Url = "http://127.0.0.1/test";
        private static readonly Uri Target = new(Url);

        [Fact]
        public async Task DecisionsReachOnlyTheRunTheyWereMadeFor()
        {
            await using var earlier = new BreakpointCoordinator(Url);
            await using var queue = new BreakpointCoordinator(Url);
            var previous = new BreakpointOperator(earlier);
            var target = new BreakpointOperator(queue);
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
            await using var current = new BreakpointOperator(queue);
            Assert.Equal(BreakpointDecisionStatus.RunEnded, current.TryDecide(current.Generation, next.Id, resume: true));
        }

        [Fact]
        public async Task DecisionOperationReportsEveryRefusalWithItsStatus()
        {
            await using var queue = new BreakpointCoordinator(Url, capacity: 2);
            await using var target = new BreakpointOperator(queue);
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
        public async Task UpdatesKeepOneActionWaitingThatAppliesTheLatestView()
        {
            await using var queue = new BreakpointCoordinator(Url, capacity: 5);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var target = new BreakpointOperator(queue);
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
            await using var target = new BreakpointOperator(queue);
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
            var target = new BreakpointOperator(queue);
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
