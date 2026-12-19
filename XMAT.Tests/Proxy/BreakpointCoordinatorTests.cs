// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using XMAT.DataAbstractionLayer;
using XMAT.Operations.Captures;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Proxy
{
    public sealed class BreakpointCoordinatorTests
    {
        private const string Url = "http://127.0.0.1/test";
        private static readonly Uri Target = new(Url);

        [Theory]
        [InlineData(Url, null, true)]
        [InlineData(Url, "127.0.0.1:80", true)]
        [InlineData("https://127.0.0.1/test", "127.0.0.1", true)]
        [InlineData("https://127.0.0.1:8443/test", "127.0.0.1:8443", true)]
        [InlineData("https://127.0.0.1:8443/test", "127.0.0.1", false)]
        [InlineData(Url, "other.test", false)]
        [InlineData(Url, "127.0.0.1:8080", false)]
        [InlineData(Url, "127.0.0.1 :80", false)]
        [InlineData("http://[::1]/test", "[0:0:0:0:0:0:0:1]:80", true)]
        public async Task OriginPauseRequiresTheOutboundAuthority(string url, string host, bool matches)
        {
            await using var coordinator = new BreakpointCoordinator(url, stage: BreakpointStage.OriginResponse);
            using var outbound = new HttpRequestMessage(HttpMethod.Get, url);
            if (host != null)
                Assert.True(outbound.Headers.TryAddWithoutValidation("Host", host));
            Assert.Equal(matches, coordinator.MatchesOriginResponse(outbound));
        }

        [Fact]
        public async Task BreakpointMatchesTheEffectiveHttpTargetWithoutDecodingPathDelimiters()
        {
            await using var coordinator = new BreakpointCoordinator(Url);
            Assert.True(coordinator.Matches("GET", new UriBuilder(Target) { Fragment = "section" }.Uri));
            Assert.False(coordinator.Matches("GET", new Uri(Url + "%23section")));
            Assert.False(coordinator.Matches("GET", new UriBuilder(Target) { Query = "page=2" }.Uri));
        }

        [Fact]
        public async Task CaptureEndingRevokesDecisionEvenBeforeRequestCancellationOrDrain()
        {
            await using var coordinator = new BreakpointCoordinator(Url);
            using var ending = new CancellationTokenSource();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            coordinator.ClaimForRun(System.Net.IPAddress.Loopback, ending.Token);
            var waiting = coordinator.PauseAsync(new ClientRequest(), Target, limit.Token);
            var pause = await coordinator.ReadNextAsync(limit.Token);
            ending.Cancel();
            Assert.Empty(coordinator.SnapshotPending());
            Assert.Equal(BreakpointDecisionStatus.RunEnded, coordinator.Decide(pause.Id, resume: true));
            Assert.Equal(BreakpointWaitStatus.Stopped, await coordinator.PauseAsync(new ClientRequest(), Target, limit.Token));
            await coordinator.StopAcceptingAndDrainAsync(limit.Token);
            Assert.Equal(BreakpointWaitStatus.Cancelled, await waiting);
        }

        [Fact]
        public async Task ReadingQueueMetadataDoesNotConsumeAnOperatorNoticeOrChangeAnEarlierSnapshot()
        {
            await using var coordinator = new BreakpointCoordinator(Url);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            const int number = 17;
            var waiting = coordinator.PauseAsync(new ClientRequest { RequestNumber = number, BodyBytes = [1, 2, 3] },
                Target, limit.Token);

            var before = coordinator.SnapshotPending();
            BreakpointPauseSummary summary = Assert.Single(before);
            Assert.Equal((number, 3, BreakpointStage.Request), (summary.RequestNumber, summary.BodyBytes, summary.Stage));
            Assert.InRange(summary.ExpiresInSeconds, 1, 30);
            var notice = await coordinator.ReadNextAsync(limit.Token);
            Assert.Equal(number, notice.RequestNumber);
            Assert.Equal(number, Assert.Single(coordinator.SnapshotPending()).RequestNumber);
            Assert.False(waiting.IsCompleted);

            Assert.Equal(BreakpointDecisionStatus.Accepted, coordinator.Decide(notice.Id, resume: false));
            Assert.Empty(coordinator.SnapshotPending());
            Assert.Equal(summary, Assert.Single(before));
            Assert.Equal(BreakpointWaitStatus.Aborted, await waiting);
        }

        [Fact]
        public async Task SnapshotHidesExpiredEntriesBeforeTheirWaitCompletesAndCannotSeeAnotherCapture()
        {
            var clock = new ManualClock();
            await using var coordinator = new BreakpointCoordinator(Url, clock: clock);
            await using var other = new BreakpointCoordinator(Url);
            using var client = new CancellationTokenSource();
            var waiting = coordinator.PauseAsync(new ClientRequest(), Target, client.Token);
            Assert.Single(coordinator.SnapshotPending());
            Assert.Empty(other.SnapshotPending());

            clock.Advance(BreakpointCoordinator.MaximumPauseDuration);
            Assert.Empty(coordinator.SnapshotPending());
            Assert.False(waiting.IsCompleted);
            client.Cancel();
            Assert.Equal(BreakpointWaitStatus.Cancelled, await waiting);
        }

        // Moves only when the test moves it; its one-shot timers fire only when the test fires them.
        internal sealed class ManualClock : TimeProvider
        {
            private readonly object _gate = new();
            private readonly List<ManualTimer> _timers = [];
            private long _timestamp;

            public override long TimestampFrequency => TimeSpan.TicksPerSecond;

            public override long GetTimestamp()
            {
                lock (_gate) return _timestamp;
            }

            internal void Advance(TimeSpan by)
            {
                lock (_gate) _timestamp += by.Ticks;
            }

            internal TimeSpan[] DueTimes()
            {
                lock (_gate) return _timers.Select(timer => TimeSpan.FromTicks(timer.Due)).ToArray();
            }

            public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
            {
                if (period != Timeout.InfiniteTimeSpan)
                    throw new NotSupportedException("The manual clock has one-shot timers only.");
                var timer = new ManualTimer(this, callback, state);
                timer.Change(dueTime, period);
                return timer;
            }

            // Outside the clock's lock.
            internal int FireDueTimers()
            {
                ManualTimer[] due;
                lock (_gate)
                {
                    due = _timers.Where(timer => timer.Due <= _timestamp).ToArray();
                    foreach (ManualTimer timer in due)
                        _timers.Remove(timer);
                }
                foreach (ManualTimer timer in due)
                    timer.Fire();
                return due.Length;
            }

            private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object state) : ITimer
            {
                internal long Due { get; private set; }

                public bool Change(TimeSpan dueTime, TimeSpan period)
                {
                    lock (clock._gate)
                    {
                        clock._timers.Remove(this);
                        if (dueTime != Timeout.InfiniteTimeSpan)
                        {
                            Due = clock._timestamp + dueTime.Ticks;
                            clock._timers.Add(this);
                        }
                    }
                    return true;
                }

                internal void Fire() => callback(state);

                public void Dispose()
                {
                    lock (clock._gate) clock._timers.Remove(this);
                }

                public ValueTask DisposeAsync()
                {
                    Dispose();
                    return ValueTask.CompletedTask;
                }
            }
        }

        [Fact]
        public async Task MockPauseChargesBothMessagesAndReportsOnlyResponseBytes()
        {
            await using var queue = new BreakpointCoordinator(Url, byteLimit: 7000, stage: BreakpointStage.MockResponse);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var request = new ClientRequest { BodyBytes = new byte[1500] };
            var response = new ServerResponse { BodyBytes = new byte[1800] };
            Assert.Equal(BreakpointWaitStatus.QueueFull, await queue.PauseAsync(request, Target, limit.Token, response));
            Assert.Empty(queue.SnapshotPending());
            response.BodyBytes = [1, 2, 3];
            var waiting = queue.PauseAsync(request, Target, limit.Token, response);
            BreakpointPauseSummary summary = Assert.Single(queue.SnapshotPending());
            Assert.Equal((request.RequestNumber, 3, BreakpointStage.MockResponse), (summary.RequestNumber, summary.BodyBytes, summary.Stage));
            var pause = await queue.ReadNextAsync(limit.Token);
            Assert.Equal(BreakpointDecisionStatus.Accepted, queue.Decide(pause.Id, resume: false));
            Assert.Equal(BreakpointWaitStatus.Aborted, await waiting);
        }

        [Fact]
        public async Task LegacyOriginPauseUsesUnknownRatherThanNotForwardedProvenance()
        {
            await using var coordinator = new BreakpointCoordinator(Url, stage: BreakpointStage.OriginResponse);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var response = new ServerResponse { Status = "200" };
            Task<BreakpointWaitStatus> waiting =
                coordinator.PauseAsync(new ClientRequest(), Target, limit.Token, response);
            BreakpointPause pause = await coordinator.ReadNextAsync(limit.Token);

            Assert.Equal(BreakpointStage.OriginResponse, pause.Stage);
            Assert.Equal(EgressProvenance.Unknown, pause.Provenance);
            Assert.Equal(BreakpointDecisionStatus.Accepted, coordinator.Decide(pause.Id, resume: true));
            Assert.Equal(BreakpointWaitStatus.Resumed, await waiting);
        }

        [Fact]
        public async Task ResponsePauseWithNoBodyDoesNotReportTheRequestBodySize()
        {
            await using var coordinator = new BreakpointCoordinator(Url, stage: BreakpointStage.OriginResponse);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var request = new ClientRequest
            {
                Method = "POST",
                BodyBytes = [1, 2, 3, 4, 5],
            };
            var response = new ServerResponse { Status = "204", BodyBytes = null };
            Task<BreakpointWaitStatus> waiting = coordinator.PauseAsync(request, Target, limit.Token, response);

            BreakpointPauseSummary summary = Assert.Single(coordinator.SnapshotPending());
            Assert.Equal(0, summary.BodyBytes);
            BreakpointPause pause = await coordinator.ReadNextAsync(limit.Token);
            Assert.Equal(BreakpointDecisionStatus.Accepted, coordinator.Decide(pause.Id, resume: true));
            Assert.Equal(BreakpointWaitStatus.Resumed, await waiting);
        }

        [Fact]
        public async Task BatchAdmittedBeforeCaptureEndingKeepsTruthfulPerItemOutcomes()
        {
            using var ending = new CancellationTokenSource();
            await using var coordinator = new BreakpointCoordinator(Url, capacity: 2);
            coordinator.ClaimForRun(System.Net.IPAddress.Loopback, ending.Token);
            Task<BreakpointWaitStatus>[] waiting =
            [
                coordinator.PauseAsync(new ClientRequest { RequestNumber = 1 }, Target, CancellationToken.None),
                coordinator.PauseAsync(new ClientRequest { RequestNumber = 2 }, Target, CancellationToken.None),
            ];
            Guid[] ids = coordinator.SnapshotForOperator().Pending.Select(pause => pause.Id).ToArray();
            var endingIds = new EndingIds(ids, ending);

            bool admitted = coordinator.TryDecide(
                endingIds,
                resume: true,
                out IReadOnlyList<BreakpointBatchDecisionItem> items);

            Assert.True(admitted);
            Assert.Equal(
                [BreakpointDecisionStatus.Accepted, BreakpointDecisionStatus.RunEnded],
                items.Select(item => item.Status));
            await endingIds.Cancellation;
            Assert.Equal(BreakpointWaitStatus.Resumed, await waiting[0]);
            await coordinator.StopAcceptingAndDrainAsync();
            Assert.Equal(BreakpointWaitStatus.Cancelled, await waiting[1]);
        }

        [Fact]
        public async Task PauseCanBeResumedExactlyOnce()
        {
            await using var coordinator = new BreakpointCoordinator(Url, capacity: 1);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            Task<BreakpointWaitStatus> waiting =
                coordinator.PauseAsync(new ClientRequest(), Target, timeout.Token);
            BreakpointPause pause = await coordinator.ReadNextAsync(timeout.Token);

            Assert.NotNull(pause);
            Assert.Equal(1, coordinator.ActiveCount);
            Assert.Equal(BreakpointDecisionStatus.Accepted, coordinator.Decide(pause.Id, resume: true));
            Assert.Equal(BreakpointDecisionStatus.NotPending, coordinator.Decide(pause.Id, resume: false));
            Assert.Equal(BreakpointWaitStatus.Resumed, await waiting);
            Assert.Equal(0, coordinator.ActiveCount);
        }

        [Fact]
        public async Task CapacityAndPauseDurationAreBounded()
        {
            var clock = new ManualClock();
            await using var coordinator = new BreakpointCoordinator(Url, capacity: 1, clock: clock);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            Task<BreakpointWaitStatus> first =
                coordinator.PauseAsync(new ClientRequest(), Target, timeout.Token);
            BreakpointPause pause = await coordinator.ReadNextAsync(timeout.Token);
            Assert.NotNull(pause);
            Assert.Equal(
                BreakpointWaitStatus.QueueFull,
                await coordinator.PauseAsync(new ClientRequest(), Target, timeout.Token));
            clock.Advance(BreakpointCoordinator.MaximumPauseDuration);
            clock.FireDueTimers();
            Assert.Equal(BreakpointWaitStatus.TimedOut, await first);
            Assert.Equal(BreakpointDecisionStatus.NotPending, coordinator.Decide(pause.Id, resume: true));
            Assert.Equal(0, coordinator.ActiveCount);
        }

        [Fact]
        public async Task CaptureShutdownCancelsAndDrainsPausedRequests()
        {
            var coordinator = new BreakpointCoordinator(Url, capacity: 2);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            Task<BreakpointWaitStatus> waiting =
                coordinator.PauseAsync(new ClientRequest(), Target, timeout.Token);
            BreakpointPause pause = await coordinator.ReadNextAsync(timeout.Token);
            Assert.NotNull(pause);

            await coordinator.StopAcceptingAndDrainAsync(timeout.Token);

            // The drain ends only after the pause has ended.
            Assert.True(pause.Ended.IsCompleted);
            Assert.Equal(BreakpointWaitStatus.Cancelled, await pause.Ended);
            Assert.Equal(BreakpointWaitStatus.Cancelled, await waiting);
            Assert.Equal(BreakpointDecisionStatus.RunEnded, coordinator.Decide(pause.Id, resume: true));
            Assert.Equal(0, coordinator.ActiveCount);
            Assert.Equal(
                BreakpointWaitStatus.Stopped,
                await coordinator.PauseAsync(new ClientRequest(), Target, timeout.Token));
            Assert.Null(await coordinator.ReadNextAsync(timeout.Token));
            await coordinator.DisposeAsync();
        }

        private sealed class EndingIds(Guid[] ids, CancellationTokenSource ending) : IReadOnlyList<Guid>
        {
            private Task _cancellation = Task.CompletedTask;

            public int Count => ids.Length;

            public Guid this[int index]
            {
                get
                {
                    if (index == 1)
                    {
                        _cancellation = Task.Run(ending.Cancel);
                        Assert.True(SpinWait.SpinUntil(() => ending.IsCancellationRequested, TimeSpan.FromSeconds(5)));
                    }
                    return ids[index];
                }
            }

            internal Task Cancellation => _cancellation;

            public IEnumerator<Guid> GetEnumerator() => ((IEnumerable<Guid>)ids).GetEnumerator();

            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => ids.GetEnumerator();
        }

        [Fact]
        public async Task ARevocationEndsPausesAsRevokedAndRefusesLaterWaitsAsRevokedUntilTheCaptureEnds()
        {
            await using var coordinator = new BreakpointCoordinator(Url);
            using var ending = new CancellationTokenSource();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            coordinator.ClaimForRun(System.Net.IPAddress.Loopback, ending.Token);
            Task<BreakpointWaitStatus> waiting = coordinator.PauseAsync(new ClientRequest(), Target, limit.Token);
            BreakpointPause pause = await coordinator.ReadNextAsync(limit.Token);

            await coordinator.RevokeAndDrainAsync().WaitAsync(limit.Token);

            Assert.Equal(BreakpointWaitStatus.Revoked, await waiting);
            Assert.Equal(BreakpointWaitStatus.Revoked, await pause.Ended);
            Assert.Equal(BreakpointDecisionStatus.RunEnded, coordinator.Decide(pause.Id, resume: true));
            Assert.Equal(BreakpointWaitStatus.Revoked, await coordinator.PauseAsync(new ClientRequest(), Target, limit.Token));

            // Closing the queue again changes nothing while the capture goes on; once it ends, later waits read as stopped.
            await coordinator.StopAcceptingAndDrainAsync(limit.Token);
            Assert.Equal(BreakpointWaitStatus.Revoked, await coordinator.PauseAsync(new ClientRequest(), Target, limit.Token));
            ending.Cancel();
            Assert.Equal(BreakpointWaitStatus.Stopped, await coordinator.PauseAsync(new ClientRequest(), Target, limit.Token));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ARevocationAfterAStopOrTheEndOfTheCaptureChangesNothing(bool captureEnded)
        {
            await using var coordinator = new BreakpointCoordinator(Url);
            using var ending = new CancellationTokenSource();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            coordinator.ClaimForRun(System.Net.IPAddress.Loopback, ending.Token);
            Task<BreakpointWaitStatus> waiting = coordinator.PauseAsync(new ClientRequest(), Target, limit.Token);
            BreakpointPause pause = await coordinator.ReadNextAsync(limit.Token);
            if (captureEnded)
            {
                ending.Cancel();
            }
            else
            {
                await coordinator.StopAcceptingAndDrainAsync(limit.Token);
            }

            await coordinator.RevokeAndDrainAsync().WaitAsync(limit.Token);

            Assert.Equal(BreakpointWaitStatus.Cancelled, await waiting);
            Assert.Equal(BreakpointWaitStatus.Cancelled, await pause.Ended);
            Assert.Equal(BreakpointWaitStatus.Stopped, await coordinator.PauseAsync(new ClientRequest(), Target, limit.Token));
        }

        [Fact]
        public async Task UndeliveredCancellationReleasesQueueSlotAndByteReservation()
        {
            await using var coordinator = new BreakpointCoordinator(Url, capacity: 2, byteLimit: 7000);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var client = new CancellationTokenSource();
            var request = new ClientRequest { BodyBytes = new byte[2048], RequestNumber = 7 };
            Task<BreakpointWaitStatus> first = coordinator.PauseAsync(request, Target, client.Token);
            Assert.Equal(BreakpointWaitStatus.QueueFull, await coordinator.PauseAsync(request, Target, timeout.Token));
            client.Cancel();
            Assert.Empty(coordinator.SnapshotPending());
            Assert.Equal(BreakpointWaitStatus.Cancelled, await first);

            var next = coordinator.PauseAsync(request, Target, timeout.Token);
            var pause = await coordinator.ReadNextAsync(timeout.Token);
            Assert.Equal(7, pause.RequestNumber);
            Assert.Equal(2048, pause.BodyBytes);
            Assert.Equal(BreakpointDecisionStatus.Accepted, coordinator.Decide(pause.Id, resume: false));
            Assert.Equal(BreakpointWaitStatus.Aborted, await next);
        }

        [Fact]
        public async Task PauseEndsOnceAfterItGivesBackItsSlotAndBytes()
        {
            // The byte limit, not the capacity, refuses a second paused request of this size.
            await using var coordinator = new BreakpointCoordinator(Url, capacity: 2, byteLimit: 7000);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var row = new CaptureRowKey(Guid.NewGuid(), 3, 41, 2);
            var request = new ClientRequest { RequestNumber = 4, Method = "PUT", BodyBytes = new byte[2048], RowKey = row };
            Task<BreakpointWaitStatus> waiting = coordinator.PauseAsync(request, Target, limit.Token);
            BreakpointPause pause = await coordinator.ReadNextAsync(limit.Token);
            Assert.Equal((4, 2048, BreakpointStage.Request, "PUT", row), (pause.RequestNumber, pause.BodyBytes, pause.Stage, pause.Method, pause.Row));
            Assert.Equal(BreakpointWaitStatus.QueueFull, await coordinator.PauseAsync(request, Target, limit.Token));
            Assert.False(pause.Ended.IsCompleted);

            Assert.Equal(BreakpointDecisionStatus.Accepted, coordinator.Decide(pause.Id, resume: true));
            Assert.Equal(BreakpointWaitStatus.Resumed, await pause.Ended);
            Task<BreakpointWaitStatus> next = coordinator.PauseAsync(request, Target, limit.Token);
            BreakpointPause second = await coordinator.ReadNextAsync(limit.Token);
            Assert.Equal(BreakpointDecisionStatus.NotPending, coordinator.Decide(pause.Id, resume: false));
            Assert.Equal(BreakpointWaitStatus.Resumed, await pause.Ended);
            Assert.Equal(BreakpointWaitStatus.Resumed, await waiting);

            Assert.Equal(BreakpointDecisionStatus.Accepted, coordinator.Decide(second.Id, resume: false));
            Assert.Equal(BreakpointWaitStatus.Aborted, await second.Ended);
            Assert.Equal(BreakpointWaitStatus.Aborted, await next);
        }

        [Fact]
        public async Task ObserversOfAnEndedPauseNeverRunUnderTheQueueLock()
        {
            await using var coordinator = new BreakpointCoordinator(Url);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task<BreakpointWaitStatus> waiting = coordinator.PauseAsync(new ClientRequest(), Target, limit.Token);
            BreakpointPause pause = await coordinator.ReadNextAsync(limit.Token);

            // A synchronous observer still runs outside the queue's lock, so another thread can read the queue meanwhile.
            Task<bool> observed = pause.Ended.ContinueWith(ended =>
            {
                var reader = new Thread(() => _ = coordinator.Version) { IsBackground = true };
                reader.Start();
                return reader.Join(TimeSpan.FromSeconds(5));
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

            Assert.Equal(BreakpointDecisionStatus.Accepted, coordinator.Decide(pause.Id, resume: true));
            Assert.True(await observed.WaitAsync(limit.Token));
            Assert.Equal(BreakpointWaitStatus.Resumed, await waiting);
        }

        [Fact]
        public async Task PendingPausesKeepTheOrderTheyWereAdmittedIn()
        {
            await using var coordinator = new BreakpointCoordinator(Url, capacity: 3);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var waits = new List<Task<BreakpointWaitStatus>>();
            foreach (int number in new[] { 30, 10, 20 })
                waits.Add(coordinator.PauseAsync(new ClientRequest { RequestNumber = number }, Target, limit.Token));
            BreakpointQueueSnapshot admitted = coordinator.SnapshotForOperator();
            Assert.Equal([30, 10, 20], admitted.Pending.Select(pause => pause.RequestNumber));

            // The first pause's slot is reused by the next one, which still comes last.
            Assert.Equal(BreakpointDecisionStatus.Accepted, coordinator.Decide(admitted.Pending[0].Id, resume: false));
            Assert.Equal(BreakpointWaitStatus.Aborted, await admitted.Pending[0].Ended);
            waits.Add(coordinator.PauseAsync(new ClientRequest { RequestNumber = 5 }, Target, limit.Token));
            Assert.Equal([10, 20, 5], coordinator.SnapshotForOperator().Pending.Select(pause => pause.RequestNumber));
            Assert.Equal([10, 20, 5], coordinator.SnapshotPending().Select(pause => pause.RequestNumber));
            Assert.Equal(10, (await coordinator.ReadNextAsync(limit.Token)).RequestNumber);
            Assert.Equal(20, (await coordinator.ReadNextAsync(limit.Token)).RequestNumber);
            BreakpointPause last = await coordinator.ReadNextAsync(limit.Token);
            Assert.Equal(5, last.RequestNumber);

            await coordinator.StopAcceptingAndDrainAsync(limit.Token);
            // The queue drains only once each of its pauses has ended.
            BreakpointPause[] drained = [admitted.Pending[1], admitted.Pending[2], last];
            Assert.All(drained, pause => Assert.True(pause.Ended.IsCompleted));
            Assert.Equal(
                [BreakpointWaitStatus.Cancelled, BreakpointWaitStatus.Cancelled, BreakpointWaitStatus.Cancelled],
                await Task.WhenAll(drained.Select(pause => pause.Ended)));
            Assert.Equal(
                [BreakpointWaitStatus.Aborted, BreakpointWaitStatus.Cancelled, BreakpointWaitStatus.Cancelled, BreakpointWaitStatus.Cancelled],
                await Task.WhenAll(waits));
        }

        [Fact]
        public async Task TheVersionChangesWheneverThePendingPausesDo()
        {
            await using var coordinator = new BreakpointCoordinator(Url, capacity: 2);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            BreakpointQueueSnapshot empty = coordinator.SnapshotForOperator();
            Assert.Empty(empty.Pending);
            Assert.Equal(empty.Version, await coordinator.WaitForChangeAsync(empty.Version - 1, limit.Token));
            Task<long> admission = coordinator.WaitForChangeAsync(empty.Version, limit.Token).AsTask();
            Assert.False(admission.IsCompleted);

            Task<BreakpointWaitStatus> first = coordinator.PauseAsync(new ClientRequest { RequestNumber = 1 }, Target, limit.Token);
            Task<BreakpointWaitStatus> second = coordinator.PauseAsync(new ClientRequest { RequestNumber = 2 }, Target, limit.Token);
            Assert.True(await admission > empty.Version);
            BreakpointQueueSnapshot paused = coordinator.SnapshotForOperator();
            Assert.Equal(2, paused.Pending.Count);
            Assert.Equal(paused.Version, coordinator.Version);

            // A refused decision changes nothing an operator can see.
            Assert.Equal(BreakpointDecisionStatus.NotPending, coordinator.Decide(Guid.NewGuid(), resume: true));
            Assert.Equal(paused.Version, coordinator.Version);

            // A decided pause stops being pending at once, before its request goes on.
            Assert.Equal(BreakpointDecisionStatus.Accepted, coordinator.Decide(paused.Pending[0].Id, resume: true));
            BreakpointQueueSnapshot decided = coordinator.SnapshotForOperator();
            Assert.Equal(2, Assert.Single(decided.Pending).RequestNumber);
            Assert.NotEqual(paused.Version, decided.Version);
            Assert.Equal(BreakpointWaitStatus.Resumed, await first);

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => coordinator.WaitForChangeAsync(coordinator.Version, cancelled.Token).AsTask());

            Task<long> stop = coordinator.WaitForChangeAsync(coordinator.Version, limit.Token).AsTask();
            await coordinator.StopAcceptingAndDrainAsync(limit.Token);
            await stop;
            Assert.Empty(coordinator.SnapshotForOperator().Pending);
            Assert.Equal(BreakpointWaitStatus.Cancelled, await second);
        }

        [Fact]
        public async Task RemainingTimeUsesTheCoordinatorsClockAndStopsAtZero()
        {
            var clock = new ManualClock();
            await using var coordinator = new BreakpointCoordinator(Url, maximumPause: TimeSpan.FromSeconds(20), clock: clock);
            using var client = new CancellationTokenSource();
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            Task<BreakpointWaitStatus> waiting = coordinator.PauseAsync(new ClientRequest(), Target, client.Token);
            BreakpointPause pause = await coordinator.ReadNextAsync(limit.Token);
            Assert.Equal(TimeSpan.FromSeconds(20), coordinator.Remaining(pause));
            Assert.Equal(20, Assert.Single(coordinator.SnapshotPending()).ExpiresInSeconds);

            clock.Advance(TimeSpan.FromSeconds(15));
            Assert.Equal(TimeSpan.FromSeconds(5), coordinator.Remaining(pause));
            Assert.Same(pause, Assert.Single(coordinator.SnapshotForOperator().Pending));

            // A part of a second left still counts as a second.
            clock.Advance(TimeSpan.FromMilliseconds(500));
            Assert.Equal(5, Assert.Single(coordinator.SnapshotPending()).ExpiresInSeconds);

            clock.Advance(TimeSpan.FromSeconds(10));
            Assert.Equal(TimeSpan.Zero, coordinator.Remaining(pause));
            Assert.Empty(coordinator.SnapshotForOperator().Pending);
            Assert.Equal(BreakpointDecisionStatus.NotPending, coordinator.Decide(pause.Id, resume: true));
            client.Cancel();
            Assert.Equal(BreakpointWaitStatus.Cancelled, await waiting);
            Assert.Equal(BreakpointWaitStatus.Cancelled, await pause.Ended);
        }

        [Fact]
        public async Task ExpiryEndsThePauseAsTimedOut()
        {
            var clock = new ManualClock();
            await using var coordinator = new BreakpointCoordinator(Url, clock: clock);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            Task<BreakpointWaitStatus> waiting = coordinator.PauseAsync(new ClientRequest(), Target, limit.Token);
            BreakpointPause pause = await coordinator.ReadNextAsync(limit.Token);

            // Not before the full duration; its one timer reports expiry, and the wait may end the pause on another thread.
            clock.Advance(BreakpointCoordinator.MaximumPauseDuration - TimeSpan.FromTicks(1));
            Assert.Equal(0, clock.FireDueTimers());
            Assert.False(pause.Ended.IsCompleted);
            clock.Advance(TimeSpan.FromTicks(1));
            Assert.Equal(1, clock.FireDueTimers());
            Assert.Equal(BreakpointWaitStatus.TimedOut, await pause.Ended.WaitAsync(limit.Token));
            Assert.Equal(BreakpointWaitStatus.TimedOut, await waiting);
            Assert.Equal(0, coordinator.ActiveCount);
        }

        [Fact]
        public async Task CaptureEndingIsAChangeEvenWhenItEndedBeforeTheClaim()
        {
            await using var coordinator = new BreakpointCoordinator(Url);
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var ending = new CancellationTokenSource();
            coordinator.ClaimForRun(System.Net.IPAddress.Loopback, ending.Token);
            Task<BreakpointWaitStatus> waiting = coordinator.PauseAsync(new ClientRequest(), Target, limit.Token);
            BreakpointQueueSnapshot paused = coordinator.SnapshotForOperator();
            Assert.Single(paused.Pending);
            Assert.Equal(BreakpointDecisionStatus.NotPending, coordinator.Decide(Guid.NewGuid(), resume: true));
            Task<long> change = coordinator.WaitForChangeAsync(paused.Version, limit.Token).AsTask();
            Assert.False(change.IsCompleted);

            ending.Cancel();
            Assert.True(await change > paused.Version);
            Assert.Equal(BreakpointDecisionStatus.RunEnded, coordinator.Decide(paused.Pending[0].Id, resume: true));
            Assert.Empty(coordinator.SnapshotForOperator().Pending);
            await coordinator.StopAcceptingAndDrainAsync(limit.Token);
            Assert.Equal(BreakpointWaitStatus.Cancelled, await waiting);

            // Claiming with a token that already ended notifies on the claiming thread, which holds the gate.
            await using var late = new BreakpointCoordinator(Url);
            long before = late.Version;
            late.ClaimForRun(System.Net.IPAddress.Loopback, ending.Token);
            Assert.True(late.Version > before);
            Assert.Equal(BreakpointDecisionStatus.RunEnded, late.Decide(Guid.NewGuid(), resume: true));
            Assert.Equal(BreakpointWaitStatus.Stopped, await late.PauseAsync(new ClientRequest(), Target, limit.Token));
        }
    }
}
