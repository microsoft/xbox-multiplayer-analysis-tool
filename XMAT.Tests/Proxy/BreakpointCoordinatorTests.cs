// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Proxy
{
    public sealed class BreakpointCoordinatorTests
    {
        private const string Url = "http://127.0.0.1/test";
        private static readonly Uri Target = new(Url);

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
            Assert.False(coordinator.TryDecide(pause.Id, resume: true));
            Assert.Equal(BreakpointWaitStatus.Stopped, await coordinator.PauseAsync(new ClientRequest(), Target, limit.Token));
            await coordinator.StopAcceptingAndDrainAsync(limit.Token);
            Assert.Equal(BreakpointWaitStatus.Cancelled, await waiting);
        }

        [Fact]
        public async Task PauseCanBeResumedExactlyOnce()
        {
            await using var coordinator = new BreakpointCoordinator(
                Url, capacity: 1, maximumPause: TimeSpan.FromSeconds(2));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            Task<BreakpointWaitStatus> waiting =
                coordinator.PauseAsync(new ClientRequest(), Target, timeout.Token);
            BreakpointPause pause = await coordinator.ReadNextAsync(timeout.Token);

            Assert.NotNull(pause);
            Assert.Equal(1, coordinator.ActiveCount);
            Assert.True(coordinator.TryDecide(pause.Id, resume: true));
            Assert.False(coordinator.TryDecide(pause.Id, resume: false));
            Assert.Equal(BreakpointWaitStatus.Resumed, await waiting);
            Assert.Equal(0, coordinator.ActiveCount);
        }

        [Fact]
        public async Task CapacityAndPauseDurationAreBounded()
        {
            await using var coordinator = new BreakpointCoordinator(
                Url, capacity: 1, maximumPause: TimeSpan.FromMilliseconds(250));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            Task<BreakpointWaitStatus> first =
                coordinator.PauseAsync(new ClientRequest(), Target, timeout.Token);
            BreakpointPause pause = await coordinator.ReadNextAsync(timeout.Token);
            Assert.NotNull(pause);
            Assert.Equal(
                BreakpointWaitStatus.QueueFull,
                await coordinator.PauseAsync(new ClientRequest(), Target, timeout.Token));
            Assert.Equal(BreakpointWaitStatus.TimedOut, await first);
            Assert.False(coordinator.TryDecide(pause.Id, resume: true));
            Assert.Equal(0, coordinator.ActiveCount);
        }

        [Fact]
        public async Task CaptureShutdownCancelsAndDrainsPausedRequests()
        {
            var coordinator = new BreakpointCoordinator(
                Url, capacity: 2, maximumPause: TimeSpan.FromSeconds(5));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            Task<BreakpointWaitStatus> waiting =
                coordinator.PauseAsync(new ClientRequest(), Target, timeout.Token);
            BreakpointPause pause = await coordinator.ReadNextAsync(timeout.Token);
            Assert.NotNull(pause);

            await coordinator.StopAcceptingAndDrainAsync(timeout.Token);

            Assert.Equal(BreakpointWaitStatus.Cancelled, await waiting);
            Assert.False(coordinator.TryDecide(pause.Id, resume: true));
            Assert.Equal(0, coordinator.ActiveCount);
            Assert.Equal(
                BreakpointWaitStatus.Stopped,
                await coordinator.PauseAsync(new ClientRequest(), Target, timeout.Token));
            Assert.Null(await coordinator.ReadNextAsync(timeout.Token));
            await coordinator.DisposeAsync();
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
            Assert.Equal(BreakpointWaitStatus.Cancelled, await first);

            var next = coordinator.PauseAsync(request, Target, timeout.Token);
            var pause = await coordinator.ReadNextAsync(timeout.Token);
            Assert.Equal(7, pause.RequestNumber);
            Assert.Equal(2048, pause.BodyBytes);
            Assert.True(coordinator.TryDecide(pause.Id, resume: false));
            Assert.Equal(BreakpointWaitStatus.Aborted, await next);
        }
    }
}
