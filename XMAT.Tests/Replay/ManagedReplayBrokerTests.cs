// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipelines;
using System.IO.Pipes;
using System.Text;
using Microsoft.AspNetCore.Connections;
using XMAT.AgentConnection;
using XMAT.Logic.Replay;
using XMAT.Operations.Processes;
using XMAT.Operations.Replay;
using XMAT.Tests.Fixtures;
using XMAT.Tests.Proxy;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Proxy;
using PipeOptions = System.IO.Pipes.PipeOptions;

namespace XMAT.Tests.Replay
{
    // The route broker over its real local pipes: a CLI acquires a route and replays through it into a capture's
    // pipeline in memory; connections open only for the granted process, run, holder and limits. Loopback hops only.
    [Collection(IsolatedProxyTests.Name)]
    public sealed class ManagedReplayBrokerTests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
        private const string HopOrigin = "http://127.0.0.1:8081/";

        private const string ListJson = "{\"version\":2,\"operation\":\"list\"}";

        // On the route's run; the whole response comes back, past the frame size, until the capture closes it.
        [Fact]
        public async Task ACliReplay_ReachesTheCaptureAsItsOwnProcess_AndItsWholeResponseComesBack()
        {
            const string RequestText = "GET http://127.0.0.1:8081/managed HTTP/1.1\r\nHost: 127.0.0.1:8081\r\n\r\n";
            byte[] response = Response("HTTP/1.1 200 OK\r\nConnection: close\r\n\r\n", 3 * ManagedReplayPipeProtocol.MaximumDataBytes + 7);
            var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            ManagedReplayConnectionFeature feature = null;
            await using var host = new BrokerHost(pipeline: async connection =>
            {
                feature = connection.Features.Get<ManagedReplayConnectionFeature>();
                received.SetResult(await ReadHeadAsync(connection.Transport.Input));
                await connection.Transport.Output.WriteAsync(response);
            });
            using ManagedReplayRouteSession session = await host.AcquireSessionAsync();
            ManagedReplayHop hop = Hop();

            using ManagedReplayStream stream = await session.Lease.OpenStreamAsync(hop, client: null, CancellationToken.None);
            await stream.WriteAsync(Encoding.ASCII.GetBytes(RequestText));

            Assert.Equal(RequestText, await received.Task.WaitAsync(Wait));
            Assert.Equal(response, await ReadToEndAsync(stream));
            Assert.Equal(0, await stream.ReadAsync(new byte[1]));
            Assert.Null(stream.Refusal);
            Assert.Equal(
                (host.RunId, hop.Method, hop.Origin, hop.SendId, hop.Hop),
                (feature.RunId, feature.Hop.Method, feature.Hop.Origin, feature.Hop.SendId, feature.Hop.Hop));
            Assert.Equal(
                (ClientProcessStatus.Local, Environment.ProcessId),
                (feature.Client.Status, feature.Client.ProcessId));
            Assert.Equal(
                (host.InstanceId, host.CaptureId, host.RunId),
                (session.InstanceId, session.Lease.CaptureId, session.Lease.RunId));
        }

        // The broker reads and drops the rest of the CLI's request, which then finds the refusal before any response byte.
        [Fact]
        public async Task TheCapturesRefusal_ReachesTheCliBeforeItsResponse_AfterTheCliWroteItsWholeRequest()
        {
            const string Head = "POST http://127.0.0.1:8081/upload HTTP/1.1\r\nHost: 127.0.0.1:8081\r\nContent-Length: 4194304\r\n\r\n";
            const string Refusal = "HTTP/1.1 431 Request Header Fields Too Large\r\nConnection: close\r\nContent-Length: 0\r\n\r\n";
            await using var host = new BrokerHost(pipeline: async connection =>
            {
                await ReadHeadAsync(connection.Transport.Input);
                Assert.True(connection.Features.Get<ManagedReplayConnectionFeature>().Outcome.TryRefuse(ManagedReplayRefusal.Rejected));
                await connection.Transport.Output.WriteAsync(Encoding.ASCII.GetBytes(Refusal));
            });
            using ManagedReplayRouteSession session = await host.AcquireSessionAsync();
            using ManagedReplayStream stream = await session.Lease.OpenStreamAsync(Hop("POST"), client: null, CancellationToken.None);

            await stream.WriteAsync(Encoding.ASCII.GetBytes(Head)).AsTask().WaitAsync(Wait);
            byte[] chunk = new byte[64 * 1024];
            for (int written = 0; written < 4 * 1024 * 1024; written += chunk.Length)
            {
                await stream.WriteAsync(chunk).AsTask().WaitAsync(Wait);
            }

            byte[] first = new byte[1];
            Assert.Equal(1, await stream.ReadAsync(first).AsTask().WaitAsync(Wait));
            Assert.Equal(ManagedReplayRefusal.Rejected, stream.Refusal);
            Assert.Equal(Refusal, "H" + Encoding.ASCII.GetString(await ReadToEndAsync(stream)));
        }

        // Each open connection closes with Closed, the holder hears on the control pipe, and its token opens nothing more.
        [Fact]
        public async Task TheEndOfTheRoute_ClosesItsConnections_AndTellsItsHolder()
        {
            await using var host = new BrokerHost(pipeline: UntilClosed);
            (NamedPipeClientStream control, string token) = await AcquireAsync(host);
            using (control)
            {
                NamedPipeClientStream data = await OpenDataAsync(host);
                Assert.Equal("stream", (await ExchangeAsync(data, StreamRequest(host, token))).Type);
                using var stream = new ManagedReplayPipeStream(data);
                await stream.WriteAsync(Encoding.ASCII.GetBytes("GET / HTTP/1.1\r\nHost: 127.0.0.1:8081\r\n\r\n"));
                Task<int> pending = stream.ReadAsync(new byte[1]).AsTask();

                host.State.Invalidate();

                ManagedReplayRouteException closed = await Assert.ThrowsAsync<ManagedReplayRouteException>(
                    () => pending.WaitAsync(Wait));
                Assert.Equal(ReplayOperation.ManagedRouteClosedCode, closed.Code);
                using var deadline = new CancellationTokenSource(Wait);
                ManagedReplayPipeResponse notice =
                    await ManagedReplayPipeProtocol.ReadAsync<ManagedReplayPipeResponse>(control, deadline.Token);
                Assert.Equal((ManagedReplayPipeProtocol.Version, "invalidated"), (notice.Version, notice.Type));
                Assert.Equal(ReplayOperation.ManagedRouteClosedCode, await RefusalAsync(host, StreamRequest(host, token)));
            }

            await UntilAsync(() => host.Capture.ActiveCount == 0);
        }

        // Whichever pipe tells it first: the read fails, the route is no longer current, and it opens nothing more.
        [Fact]
        public async Task ASession_LearnsThatItsRouteEnded()
        {
            await using var host = new BrokerHost(pipeline: UntilClosed);
            using ManagedReplayRouteSession session = await host.AcquireSessionAsync();
            using ManagedReplayStream stream = await session.Lease.OpenStreamAsync(Hop(), client: null, CancellationToken.None);
            Task<int> pending = stream.ReadAsync(new byte[1]).AsTask();

            host.State.Invalidate();

            await Assert.ThrowsAnyAsync<IOException>(() => pending.WaitAsync(Wait));
            Assert.False(session.Lease.IsCurrent);
            ManagedReplayRouteException closed = await Assert.ThrowsAsync<ManagedReplayRouteException>(
                async () => await session.Lease.OpenStreamAsync(Hop(), client: null, CancellationToken.None));
            Assert.Equal(ReplayOperation.ManagedRouteClosedCode, closed.Code);
        }

        // Only while the control pipe it was granted on stays open; the capture is asked for nothing else.
        [Fact]
        public async Task AToken_OpensConnectionsOnlyOnItsRun_ForAHop_WhileItsRouteIsHeld()
        {
            var opened = new HeldStreams();
            await using var host = new BrokerHost(opener: opened.Open);
            (NamedPipeClientStream control, string token) = await AcquireAsync(host);
            string unknown = ManagedReplayPipeProtocol.NewToken();

            Assert.Equal(ReplayOperation.ManagedRouteClosedCode, await RefusalAsync(host, StreamRequest(host, token) with { RunId = Guid.NewGuid() }));
            Assert.Equal(ReplayOperation.ManagedRouteClosedCode, await RefusalAsync(host, StreamRequest(host, token) with { CaptureId = Guid.NewGuid() }));
            Assert.Equal(ReplayOperation.ManagedRouteClosedCode, await RefusalAsync(host, StreamRequest(host, unknown)));
            Assert.Equal(ManagedReplayRouteClient.InvalidRequestCode, await RefusalAsync(host, StreamRequest(host, token + "x")));
            Assert.Equal(ManagedReplayRouteClient.InvalidRequestCode, await RefusalAsync(host, StreamRequest(host, token) with { Origin = HopOrigin + "path" }));
            Assert.Equal(ManagedReplayRouteClient.InvalidRequestCode, await RefusalAsync(host, StreamRequest(host, token) with { Origin = "http://10.0.0.1:8081/" }));
            Assert.Equal(ManagedReplayRouteClient.InvalidRequestCode, await RefusalAsync(host, StreamRequest(host, token) with { Method = "CONNECT" }));
            Assert.Equal(ManagedReplayRouteClient.InvalidRequestCode, await RefusalAsync(host, StreamRequest(host, token) with { Operation = "list" }));
            Assert.Equal(ManagedReplayRouteClient.IncompatibleCode, await RefusalAsync(host, StreamRequest(host, token) with { Version = 1 }));
            Assert.Equal(0, opened.Count);

            using (NamedPipeClientStream data = await OpenDataAsync(host))
            {
                Assert.Equal("stream", (await ExchangeAsync(data, StreamRequest(host, token))).Type);
            }

            control.Dispose();
            await UntilAsync(() => !host.Leases.Single().IsCurrent);
            Assert.Equal(ReplayOperation.ManagedRouteClosedCode, await RefusalAsync(host, StreamRequest(host, token)));
            Assert.Equal(1, opened.Count);
        }

        [Fact]
        public async Task AToken_OpensNothingForAnotherProcess()
        {
            var opened = new HeldStreams();
            int identified = 0;
            await using var host = new BrokerHost(
                opener: opened.Open,
                identifyPeer: pipe =>
                {
                    ManagedReplayPeer peer = ManagedReplayRouteBroker.IdentifyPeer(pipe);
                    return Interlocked.Increment(ref identified) == 1 || peer == null
                        ? peer
                        : peer with { Process = new ProcessIdentity(peer.Process.ProcessId, peer.Process.CreationTime + 1) };
                });
            (NamedPipeClientStream control, string token) = await AcquireAsync(host);
            using (control)
            {
                Assert.Equal(ReplayOperation.ManagedRouteClosedCode, await RefusalAsync(host, StreamRequest(host, token)));
            }

            Assert.Equal(0, opened.Count);
        }

        // Not this user's at this elevation: the broker closes either pipe without reading its request.
        [Fact]
        public async Task AnUnidentifiedProcess_IsNotAnswered()
        {
            var opened = new HeldStreams();
            await using var host = new BrokerHost(opener: opened.Open, identifyPeer: _ => null);

            Assert.False(await AnsweredAsync(
                ManagedReplayPipeProtocol.PipeName(host.InstanceId),
                new ManagedReplayPipeRequest(ManagedReplayPipeProtocol.Version, ManagedReplayPipeProtocol.ListOperation)));
            Assert.False(await AnsweredAsync(
                ManagedReplayPipeProtocol.DataPipeName(host.InstanceId),
                StreamRequest(host, ManagedReplayPipeProtocol.NewToken())));
            Assert.Equal(0, opened.Count);
        }

        // One more is refused as busy without asking the capture; a closed connection frees its place.
        [Fact]
        public async Task TheBroker_RelaysItsLimitOfConnections_AndStillListsAndAcquires()
        {
            var opened = new HeldStreams();
            await using var host = new BrokerHost(opener: opened.Open);
            using ManagedReplayRouteSession session = await host.AcquireSessionAsync();
            using var streams = new DisposableList<ManagedReplayStream>();
            for (int index = 0; index < ManagedReplayRouteBroker.MaximumStreams; index++)
            {
                streams.Add(await session.Lease.OpenStreamAsync(Hop(), client: null, CancellationToken.None));
            }

            ManagedReplayRouteException busy = await Assert.ThrowsAsync<ManagedReplayRouteException>(
                async () => await session.Lease.OpenStreamAsync(Hop(), client: null, CancellationToken.None));
            Assert.Equal(ReplayOperation.ManagedRouteBusyCode, busy.Code);
            Assert.Equal(ManagedReplayRouteBroker.MaximumStreams, opened.Count);
            Assert.Single(await ManagedReplayRouteClient.ListAsync(host.Instances, host.InstanceId, CancellationToken.None));
            using (ManagedReplayRouteSession other = await host.AcquireSessionAsync())
            {
                Assert.True(other.Lease.IsCurrent);
            }

            streams[0].Dispose();
            using var deadline = new CancellationTokenSource(Wait);
            while (true)
            {
                try
                {
                    streams.Add(await session.Lease.OpenStreamAsync(Hop(), client: null, deadline.Token));
                    break;
                }
                catch (ManagedReplayRouteException exception) when (exception.Code == ReplayOperation.ManagedRouteBusyCode)
                {
                    await Task.Delay(10, deadline.Token);
                }
            }

            Assert.Equal(ManagedReplayRouteBroker.MaximumStreams + 1, opened.Count);
        }

        // On either pipe, freeing its place.
        [Fact]
        public async Task APipeThatSaysNothing_IsClosedAtTheHandshakeDeadline()
        {
            await using var host = new BrokerHost(opener: new HeldStreams().Open, handshakeTimeout: TimeSpan.FromMilliseconds(200));
            using NamedPipeClientStream control = await ConnectAsync(ManagedReplayPipeProtocol.PipeName(host.InstanceId));
            using NamedPipeClientStream data = await OpenDataAsync(host);

            Assert.Equal(0, await control.ReadAsync(new byte[1]).AsTask().WaitAsync(Wait));
            Assert.Equal(0, await data.ReadAsync(new byte[1]).AsTask().WaitAsync(Wait));
            Assert.Single(await ManagedReplayRouteClient.ListAsync(host.Instances, host.InstanceId, CancellationToken.None));
        }

        // Only requests of its version, with only known members; it acquires only a capture that it serves.
        [Fact]
        public async Task TheControlPipe_RefusesWhatTheProtocolDoesNotAllow()
        {
            await using var host = new BrokerHost(opener: new HeldStreams().Open);

            Assert.Equal(ManagedReplayRouteClient.IncompatibleCode, await ControlRefusalAsync(host, "{\"version\":1,\"operation\":\"list\"}"));
            Assert.Equal(ManagedReplayRouteClient.InvalidRequestCode, await ControlRefusalAsync(host, "{\"version\":2,\"operation\":\"list\",\"extra\":1}"));
            Assert.Equal(ManagedReplayRouteClient.InvalidRequestCode, await ControlRefusalAsync(host, "{\"version\":2,\"operation\":\"remove\"}"));
            Assert.Equal(ManagedReplayRouteClient.InvalidRequestCode, await ControlRefusalAsync(host, "null"));
            Assert.Equal(
                ManagedReplayRouteClient.InvalidRequestCode,
                await ControlRefusalAsync(host, $"{{\"version\":2,\"operation\":\"list\",\"captureId\":\"{host.CaptureId}\"}}"));
            Assert.Equal(
                ManagedReplayRouteClient.NotFoundCode,
                await ControlRefusalAsync(host, $"{{\"version\":2,\"operation\":\"acquire\",\"captureId\":\"{Guid.NewGuid()}\"}}"));
            Assert.Empty(host.Leases);
        }

        // Whether it lists the routes, acquires one or opens a connection.
        [Fact]
        public async Task ACaptureSideFailure_IsAnsweredAsFailed()
        {
            await using (var failing = new BrokerHost(
                opener: new HeldStreams().Open, failure: new InvalidOperationException("A synthetic capture failure.")))
            {
                ManagedReplayRouteException listing = await Assert.ThrowsAsync<ManagedReplayRouteException>(
                    () => ManagedReplayRouteClient.ListAsync(failing.Instances, failing.InstanceId, CancellationToken.None));
                Assert.Equal(ManagedReplayRouteClient.FailedCode, listing.Code);
                Assert.Equal(
                    ManagedReplayRouteClient.FailedCode,
                    await ControlRefusalAsync(
                        failing, $"{{\"version\":2,\"operation\":\"acquire\",\"captureId\":\"{failing.CaptureId}\"}}"));
            }

            await using var host = new BrokerHost(
                opener: (_, _, _) => throw new InvalidOperationException("A synthetic capture failure."));
            (NamedPipeClientStream control, string token) = await AcquireAsync(host);
            using (control)
            {
                Assert.Equal(ManagedReplayRouteClient.FailedCode, await RefusalAsync(host, StreamRequest(host, token)));
            }
        }

        // No failure of the broker's: the CLI is told before it stops waiting, nothing is logged as an error, and a late
        // lease is released.
        [Fact]
        public async Task AWindowThatDoesNotAnswerInTime_IsUnavailable_AndItsLateLeaseIsReleased()
        {
            var window = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var host = new BrokerHost(
                opener: new HeldStreams().Open, window: window.Task, controlTimeout: TimeSpan.FromMilliseconds(200));
            string marker = LogMarker();

            var listing = Stopwatch.StartNew();
            ManagedReplayRouteException refused = await Assert.ThrowsAsync<ManagedReplayRouteException>(
                () => ManagedReplayRouteClient.ListAsync(host.Instances, host.InstanceId, CancellationToken.None)
                    .WaitAsync(Wait));
            Assert.Equal(ManagedReplayRouteClient.UnavailableCode, refused.Code);
            Assert.True(listing.Elapsed < ManagedReplayRouteClient.ControlTimeout, listing.Elapsed.ToString());
            Assert.Equal(ManagedReplayRouteClient.UnavailableCode, await ControlRefusalAsync(host, AcquireJson(host)));

            window.SetResult();
            await UntilAsync(() => host.Leases.Length == 1 && !host.Leases[0].IsCurrent);
            Assert.True(host.State.IsCurrent);
            Assert.Empty(BrokerErrors(await LoggedSinceAsync(marker)));
        }

        // Observed, rather than reported as an unobserved task exception when the answer is collected.
        [Fact]
        public async Task AWindowsLateFailure_IsObserved()
        {
            string marker = "A synthetic late window failure " + Guid.NewGuid().ToString("N");
            int unobserved = 0;

            void OnUnobserved(object sender, UnobservedTaskExceptionEventArgs args)
            {
                if (args.Exception.Flatten().InnerExceptions.Any(
                    exception => exception.Message.Contains(marker, StringComparison.Ordinal)))
                {
                    Interlocked.Exchange(ref unobserved, 1);
                    args.SetObserved();
                }
            }

            TaskScheduler.UnobservedTaskException += OnUnobserved;
            try
            {
                await FailLateAsync(marker);

                // UnobservedTaskException is raised by finalization of a faulted, unobserved task. Force bounded
                // collection so that this assertion cannot pass only because finalization never ran.
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
                    GC.WaitForPendingFinalizers();
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
                    await Task.Delay(100);
                }

                Assert.Equal(0, Volatile.Read(ref unobserved));
            }
            finally
            {
                TaskScheduler.UnobservedTaskException -= OnUnobserved;
            }
        }

        // Even when it is there by the time the broker sees the wait ended: no lease is left held.
        [Fact]
        public async Task AnAnswerThatComesAsTheWaitForItEnds_IsUsedOrReleased()
        {
            Assert.True(ReplayProxy.TryParse("http://127.0.0.1:8080", out ReplayProxy proxy));
            var state = new ManagedReplayRouteState(Guid.NewGuid(), Guid.NewGuid(), proxy, new HeldStreams().Open);
            int late = 0;
            for (int attempt = 0; attempt < 100; attempt++)
            {
                ManagedReplayRouteLease lease = state.Acquire();
                var answer = new TaskCompletionSource<ManagedReplayRouteLease>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                using var exchange = new CancellationTokenSource();
                Task<ManagedReplayRouteLease> answered = ManagedReplayRouteBroker.AnswerAsync(answer.Task, exchange.Token);

                // The answer completes first, but the wait learns of it only on the thread pool, while the wait's end
                // reaches it at once.
                answer.SetResult(lease);
                exchange.Cancel();
                try
                {
                    Assert.Same(lease, await answered.WaitAsync(Wait));
                    lease.Dispose();
                }
                catch (OperationCanceledException)
                {
                    late++;
                    await UntilAsync(() => !lease.IsCurrent);
                }
            }

            Assert.True(late > 0);
            Assert.True(state.IsCurrent);
        }

        // No error is logged, and the lease that the window brings after the stop is released.
        [Fact]
        public async Task ABrokerThatStopsBeforeTheWindowAnswers_ClosesThePipe_AndReleasesTheLateLease()
        {
            var window = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var host = new BrokerHost(opener: new HeldStreams().Open, window: window.Task);
            string marker = LogMarker();
            using (NamedPipeClientStream control = await ConnectAsync(ManagedReplayPipeProtocol.PipeName(host.InstanceId)))
            {
                using var deadline = new CancellationTokenSource(Wait);
                await ManagedReplayPipeProtocol.WriteAsync(
                    control,
                    new ManagedReplayPipeRequest(
                        ManagedReplayPipeProtocol.Version, ManagedReplayPipeProtocol.AcquireOperation, host.CaptureId),
                    deadline.Token);
                await UntilAsync(() => host.Asked == 1);

                await host.Broker.DisposeAsync().AsTask().WaitAsync(Wait);
                Assert.Equal(0, await control.ReadAsync(new byte[1], deadline.Token));
            }

            window.SetResult();
            await UntilAsync(() => host.Leases.Length == 1 && !host.Leases[0].IsCurrent);
            Assert.True(host.State.IsCurrent);
            Assert.Empty(BrokerErrors(await LoggedSinceAsync(marker)));
        }

        // Each is given back once answered as unavailable, so with all of them taken the broker serves the next request
        // while the window still doesn't answer, and releases every late lease.
        [Fact]
        public async Task TheControlConnectionsThatAWindowDoesNotAnswer_AreGivenBack()
        {
            var window = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var host = new BrokerHost(
                opener: new HeldStreams().Open, window: window.Task, controlTimeout: TimeSpan.FromMilliseconds(200));
            string marker = LogMarker();
            const int Connections = ManagedReplayRouteBroker.MaximumControlConnections;

            string[] refusals = await Task.WhenAll(
                Enumerable.Range(0, Connections).Select(_ => ControlRefusalAsync(host, AcquireJson(host))));
            Assert.All(refusals, code => Assert.Equal(ManagedReplayRouteClient.UnavailableCode, code));
            Assert.Equal(ManagedReplayRouteClient.UnavailableCode, await ControlRefusalAsync(host, ListJson));
            Assert.Equal(Connections + 1, host.Asked);

            window.SetResult();
            await UntilAsync(() => host.Leases.Length == Connections && host.Leases.All(lease => !lease.IsCurrent));
            ManagedReplayRouteInfo route = Assert.Single(
                await ManagedReplayRouteClient.ListAsync(host.Instances, host.InstanceId, CancellationToken.None)
                    .WaitAsync(Wait));
            Assert.Equal((host.CaptureId, host.RunId), (route.CaptureId, route.RunId));
            Assert.Empty(BrokerErrors(await LoggedSinceAsync(marker)));
        }

        // Not a capture-side failure: as with a late request, the pipe just closes with no error logged, and the broker
        // lets go of the connection first, even one that the capture opens after all.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AConnectionNotOpenedByTheHandshakeDeadline_JustClosesItsPipe(bool openedLate)
        {
            var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var late = new FloodStream();
            await using var host = new BrokerHost(
                opener: async (_, _, cancellationToken) =>
                {
                    opening.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    }
                    catch (OperationCanceledException) when (openedLate)
                    {
                        return late;
                    }

                    return null;
                },
                handshakeTimeout: TimeSpan.FromSeconds(2));
            string marker = LogMarker();
            (NamedPipeClientStream control, string token) = await AcquireAsync(host);
            using (control)
            using (NamedPipeClientStream data = await OpenDataAsync(host))
            {
                using var deadline = new CancellationTokenSource(Wait);
                await ManagedReplayPipeProtocol.WriteAsync(data, StreamRequest(host, token), deadline.Token);
                await opening.Task.WaitAsync(Wait);
                Assert.Equal(0, await data.ReadAsync(new byte[1]).AsTask().WaitAsync(Wait));
            }

            // The broker closes the pipe only once it let the connection go.
            Assert.Equal(0, host.Broker.ActiveStreams);
            Assert.Equal(openedLate, late.Disposed.IsCompleted);
            Assert.Empty(BrokerErrors(await LoggedSinceAsync(marker)));
        }

        [Fact]
        public async Task TheClient_RefusesABrokerOfAnotherVersion()
        {
            (NamedPipeServerStream server, NamedPipeClientStream client) = await PipePairAsync();
            using (server)
            using (client)
            {
                Task answered = Task.Run(async () =>
                {
                    using var deadline = new CancellationTokenSource(Wait);
                    _ = await ManagedReplayPipeProtocol.ReadAsync<ManagedReplayPipeRequest>(server, deadline.Token);
                    await ManagedReplayPipeProtocol.WriteAsync(
                        server, new ManagedReplayPipeResponse(1, "routes", Routes: []), deadline.Token);
                });

                ManagedReplayRouteException refused = await Assert.ThrowsAsync<ManagedReplayRouteException>(() =>
                    ManagedReplayRouteClient.ExchangeAsync(
                        client,
                        new ManagedReplayPipeRequest(ManagedReplayPipeProtocol.Version, ManagedReplayPipeProtocol.ListOperation),
                        Wait,
                        CancellationToken.None));

                Assert.Equal(ManagedReplayRouteClient.IncompatibleCode, refused.Code);
                await answered.WaitAsync(Wait);
            }
        }

        // End after its bytes; Closed, ending the route first; Aborted; or nothing when cut. Anything else fails the read.
        [Fact]
        public async Task TheResponsesFrames_SayHowItEnded()
        {
            byte[] ok = "ok"u8.ToArray();
            using (ManagedReplayPipeStream ended = Frames(Frame(ManagedReplayPipeProtocol.DataFrame, ok), Frame(ManagedReplayPipeProtocol.EndFrame)))
            {
                Assert.Equal(ok, await ReadToEndAsync(ended));
                Assert.Equal(0, await ended.ReadAsync(new byte[1]));
            }

            using (ManagedReplayPipeStream refused = Frames(
                ManagedReplayPipeProtocol.OutcomeFrameOf(ManagedReplayRefusal.Changed),
                Frame(ManagedReplayPipeProtocol.DataFrame, ok),
                Frame(ManagedReplayPipeProtocol.EndFrame)))
            {
                Assert.Equal(1, await refused.ReadAsync(new byte[1]));
                Assert.Equal(ManagedReplayRefusal.Changed, refused.Refusal);
            }

            await Assert.ThrowsAsync<IOException>(() => ReadToEndAsync(Frames(Frame(ManagedReplayPipeProtocol.DataFrame, ok))));
            await Assert.ThrowsAsync<IOException>(() => ReadToEndAsync(Frames(Frame(ManagedReplayPipeProtocol.AbortedFrame))));

            int routeClosed = 0;
            using (var closing = new ManagedReplayPipeStream(
                new MemoryStream(Frame(ManagedReplayPipeProtocol.ClosedFrame)), () => routeClosed++))
            {
                ManagedReplayRouteException closed = await Assert.ThrowsAsync<ManagedReplayRouteException>(
                    () => ReadToEndAsync(closing));
                Assert.Equal((ReplayOperation.ManagedRouteClosedCode, 1, true), (closed.Code, routeClosed, closing.IsClosed));
            }

            byte[] oversized = Frame(ManagedReplayPipeProtocol.DataFrame);
            BinaryPrimitives.WriteInt32LittleEndian(oversized.AsSpan(1), ManagedReplayPipeProtocol.MaximumDataBytes + 1);
            byte[][] violations =
            [
                Frame(ManagedReplayPipeProtocol.DataFrame),
                oversized,
                Frame(ManagedReplayPipeProtocol.EndFrame, ok),
                Frame(9),
                Frame(ManagedReplayPipeProtocol.OutcomeFrame, "{\"reason\":\"teapot\"}"u8),
                Frame(ManagedReplayPipeProtocol.OutcomeFrame, "{\"reason\":\"changed\",\"more\":1}"u8),
                [.. ManagedReplayPipeProtocol.OutcomeFrameOf(ManagedReplayRefusal.Loop), .. ManagedReplayPipeProtocol.OutcomeFrameOf(ManagedReplayRefusal.Loop)],
            ];
            foreach (byte[] violation in violations)
            {
                await Assert.ThrowsAsync<ManagedReplayProtocolException>(() => ReadToEndAsync(Frames(violation)));
            }
        }

        [Fact]
        public async Task AnAbort_FailsAPendingRead_AtOnce()
        {
            (NamedPipeServerStream server, NamedPipeClientStream client) = await PipePairAsync();
            using (server)
            {
                var stream = new ManagedReplayPipeStream(client);
                Task<int> pending = stream.ReadAsync(new byte[1]).AsTask();

                stream.Abort();

                await Assert.ThrowsAnyAsync<IOException>(() => pending.WaitAsync(Wait));
                Assert.True(stream.IsClosed);
                await Assert.ThrowsAnyAsync<IOException>(() => stream.ReadAsync(new byte[1]).AsTask());
                await Assert.ThrowsAnyAsync<IOException>(() => stream.WriteAsync(new byte[1]).AsTask());
                stream.Dispose();
            }
        }

        [Fact]
        public void TheMessagesThatCarryAToken_NeverPrintIt()
        {
            string token = ManagedReplayPipeProtocol.NewToken();
            var request = new ManagedReplayStreamRequest(
                ManagedReplayPipeProtocol.Version, ManagedReplayPipeProtocol.StreamOperation, Guid.NewGuid(), Guid.NewGuid(),
                token, "GET", HopOrigin, Guid.NewGuid(), 0);
            var response = new ManagedReplayPipeResponse(ManagedReplayPipeProtocol.Version, "route", Token: token);

            Assert.DoesNotContain(token, request.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(token, response.ToString(), StringComparison.Ordinal);
        }

        private static readonly ConnectionDelegate UntilClosed = async connection =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, connection.ConnectionClosed);
            }
            catch (OperationCanceledException)
            {
                // The connection closed; the pipeline ends.
            }
        };

        private static ManagedReplayHop Hop(string method = "GET") => new(method, new Uri(HopOrigin), Guid.NewGuid(), 0);

        private static ManagedReplayStreamRequest StreamRequest(BrokerHost host, string token) =>
            new(
                ManagedReplayPipeProtocol.Version, ManagedReplayPipeProtocol.StreamOperation, host.CaptureId, host.RunId, token,
                "GET", HopOrigin, Guid.NewGuid(), 0);

        // HEAD, then LENGTH bytes that count up.
        private static byte[] Response(string head, int length)
        {
            byte[] bytes = new byte[head.Length + length];
            Encoding.ASCII.GetBytes(head, bytes);
            for (int index = 0; index < length; index++)
            {
                bytes[head.Length + index] = (byte)index;
            }

            return bytes;
        }

        private static byte[] Frame(byte type, ReadOnlySpan<byte> payload = default) => ManagedReplayPipeProtocol.Frame(type, payload);

        private static ManagedReplayPipeStream Frames(params byte[][] frames) =>
            new(new MemoryStream(frames.SelectMany(frame => frame).ToArray()));

        private static async Task<NamedPipeClientStream> ConnectAsync(string pipeName)
        {
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var deadline = new CancellationTokenSource(Wait);
            await pipe.ConnectAsync(deadline.Token);
            return pipe;
        }

        private static Task<NamedPipeClientStream> OpenDataAsync(BrokerHost host) =>
            ConnectAsync(ManagedReplayPipeProtocol.DataPipeName(host.InstanceId));

        private static async Task<ManagedReplayPipeResponse> ExchangeAsync<T>(Stream pipe, T request)
        {
            using var deadline = new CancellationTokenSource(Wait);
            await ManagedReplayPipeProtocol.WriteAsync(pipe, request, deadline.Token);
            return await ManagedReplayPipeProtocol.ReadAsync<ManagedReplayPipeResponse>(pipe, deadline.Token);
        }

        private static async Task<(NamedPipeClientStream Control, string Token)> AcquireAsync(BrokerHost host)
        {
            NamedPipeClientStream control = await ConnectAsync(ManagedReplayPipeProtocol.PipeName(host.InstanceId));
            ManagedReplayPipeResponse route = await ExchangeAsync(
                control,
                new ManagedReplayPipeRequest(
                    ManagedReplayPipeProtocol.Version, ManagedReplayPipeProtocol.AcquireOperation, host.CaptureId));
            Assert.Equal(("route", host.CaptureId, host.RunId), (route.Type, route.CaptureId, route.RunId));
            Assert.True(ManagedReplayPipeProtocol.IsToken(route.Token));
            return (control, route.Token);
        }

        private static async Task<string> RefusalAsync(BrokerHost host, ManagedReplayStreamRequest request)
        {
            using NamedPipeClientStream data = await OpenDataAsync(host);
            ManagedReplayPipeResponse response = await ExchangeAsync(data, request);
            Assert.Equal((ManagedReplayPipeProtocol.Version, "error"), (response.Version, response.Type));
            return response.Code;
        }

        // A broker that closed the pipe first may fail the write.
        private static async Task<bool> AnsweredAsync<T>(string pipeName, T request)
        {
            using NamedPipeClientStream pipe = await ConnectAsync(pipeName);
            using var deadline = new CancellationTokenSource(Wait);
            try
            {
                await ManagedReplayPipeProtocol.WriteAsync(pipe, request, deadline.Token);
            }
            catch (IOException)
            {
                // The broker closed the pipe first; the read below observes it.
            }

            return await pipe.ReadAsync(new byte[1], deadline.Token) > 0;
        }

        private static async Task<string> ControlRefusalAsync(BrokerHost host, string json)
        {
            using NamedPipeClientStream control = await ConnectAsync(ManagedReplayPipeProtocol.PipeName(host.InstanceId));
            byte[] payload = Encoding.UTF8.GetBytes(json);
            byte[] message = new byte[sizeof(int) + payload.Length];
            BinaryPrimitives.WriteInt32LittleEndian(message, payload.Length);
            payload.CopyTo(message, sizeof(int));
            using var deadline = new CancellationTokenSource(Wait);
            await control.WriteAsync(message, deadline.Token);
            ManagedReplayPipeResponse response =
                await ManagedReplayPipeProtocol.ReadAsync<ManagedReplayPipeResponse>(control, deadline.Token);
            Assert.Equal((ManagedReplayPipeProtocol.Version, "error"), (response.Version, response.Type));
            return response.Code;
        }

        private static string AcquireJson(BrokerHost host) =>
            $"{{\"version\":2,\"operation\":\"acquire\",\"captureId\":\"{host.CaptureId}\"}}";

        // After the broker stopped waiting for a list and an acquire; keeps no reference to the answers.
        private static async Task FailLateAsync(string marker)
        {
            var window = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var host = new BrokerHost(
                opener: new HeldStreams().Open,
                failure: new InvalidOperationException(marker),
                window: window.Task,
                controlTimeout: TimeSpan.FromMilliseconds(200));
            Assert.Equal(ManagedReplayRouteClient.UnavailableCode, await ControlRefusalAsync(host, ListJson));
            Assert.Equal(ManagedReplayRouteClient.UnavailableCode, await ControlRefusalAsync(host, AcquireJson(host)));

            window.SetResult();
            await UntilAsync(() => host.Answered == 2);
        }

        // Logs a line that no other call logs, and returns it, for LoggedSinceAsync.
        private static string LogMarker()
        {
            string marker = $"{nameof(ManagedReplayBrokerTests)} marker {Guid.NewGuid():N}";
            PublicUtilities.AppLog(LogLevel.INFO, marker);
            return marker;
        }

        // One writer logs in order, so once a second marker is in the file, so is every line logged before it.
        private static async Task<string> LoggedSinceAsync(string marker)
        {
            string end = LogMarker();
            string path = Path.Join(PublicUtilities.StorageDirectoryPath, "Logs", "application.log");
            var waited = Stopwatch.StartNew();
            while (true)
            {
                string text;
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(file))
                {
                    text = await reader.ReadToEndAsync();
                }

                int start = text.IndexOf(marker, StringComparison.Ordinal);
                int stop = start < 0 ? -1 : text.IndexOf(end, start, StringComparison.Ordinal);
                if (stop >= 0)
                {
                    return text[(start + marker.Length)..stop];
                }

                Assert.True(waited.Elapsed < Wait, $"{path} did not record {marker} and {end} in time.");
                await Task.Delay(10);
            }
        }

        private static string[] BrokerErrors(string log) =>
            log.Split('\n')
                .Where(line => line.Contains("[ERROR]", StringComparison.Ordinal) &&
                    line.Contains("managed replay route broker", StringComparison.OrdinalIgnoreCase))
                .ToArray();

        // Two ends of a local pipe that no broker serves.
        private static async Task<(NamedPipeServerStream Server, NamedPipeClientStream Client)> PipePairAsync()
        {
            string name = "XMAT.Tests.Replay." + Guid.NewGuid().ToString("N");
            var server = new NamedPipeServerStream(
                name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            Task accepted = server.WaitForConnectionAsync();
            NamedPipeClientStream client = await ConnectAsync(name);
            await accepted.WaitAsync(Wait);
            return (server, client);
        }

        private static async Task UntilAsync(Func<bool> condition)
        {
            using var deadline = new CancellationTokenSource(Wait);
            while (!condition())
            {
                await Task.Delay(10, deadline.Token);
            }
        }

        // Up to and including its empty line.
        private static async Task<string> ReadHeadAsync(PipeReader input)
        {
            while (true)
            {
                ReadResult result = await input.ReadAsync();
                ReadOnlySequence<byte> buffer = result.Buffer;
                string text = Encoding.ASCII.GetString(buffer.ToArray());
                int end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                if (end >= 0)
                {
                    input.AdvanceTo(buffer.GetPosition(end + 4));
                    return text[..(end + 4)];
                }

                if (result.IsCompleted)
                {
                    input.AdvanceTo(buffer.End);
                    return text;
                }

                input.AdvanceTo(buffer.Start, buffer.End);
            }
        }

        private static async Task<byte[]> ReadToEndAsync(Stream stream)
        {
            using var content = new MemoryStream();
            byte[] buffer = new byte[16 * 1024];
            for (int read; (read = await stream.ReadAsync(buffer).AsTask().WaitAsync(Wait)) > 0;)
            {
                content.Write(buffer, 0, read);
            }

            return content.ToArray();
        }

        // Published in its own instance directory as this process's window; connections go to a capture pipeline or OPENER.
        private sealed class BrokerHost : IAsyncDisposable
        {
            private readonly string _folder = Path.Join(Path.GetTempPath(), "XMAT.BrokerTests." + Guid.NewGuid().ToString("N"));
            private readonly List<ManagedReplayRouteLease> _leases = new();
            private readonly Exception _failure;
            private readonly Task _window;
            private int _asked;
            private int _answered;

            // FAILURE: how listing and acquiring fail; WINDOW: when the window answers a list or acquire.
            internal BrokerHost(
                ConnectionDelegate pipeline = null,
                ManagedReplayOpener opener = null,
                Func<NamedPipeServerStream, ManagedReplayPeer> identifyPeer = null,
                TimeSpan? handshakeTimeout = null,
                Exception failure = null,
                Task window = null,
                TimeSpan? controlTimeout = null)
            {
                _failure = failure;
                _window = window ?? Task.CompletedTask;
                Assert.True(ReplayProxy.TryParse("http://127.0.0.1:8080", out ReplayProxy proxy));
                if (pipeline != null)
                {
                    Capture.Open(RunId, pipeline, CancellationToken.None);
                    opener = (hop, client, _) => ValueTask.FromResult<ManagedReplayStream>(Capture.Connect(RunId, hop, client));
                }

                State = new ManagedReplayRouteState(CaptureId, RunId, proxy, opener);
                using var process = Process.GetCurrentProcess();
                Instances = new AgentInstanceDirectory(process.MainModule.FileName, Path.Join(_folder, "instances"));
                Instances.Publish(AgentInstanceRecord.ForCurrentProcess(InstanceId, "desktop", "ready", true));
                Broker = new ManagedReplayRouteBroker(InstanceId, ListAsync, AcquireAsync, identifyPeer)
                {
                    HandshakeTimeout = handshakeTimeout ?? ManagedReplayPipeProtocol.HandshakeTimeout,
                    ControlTimeout = controlTimeout ?? ManagedReplayRouteClient.ControlTimeout,
                };
                Broker.Start();
            }

            internal Guid InstanceId { get; } = Guid.NewGuid();

            internal Guid CaptureId { get; } = Guid.NewGuid();

            internal Guid RunId { get; } = Guid.NewGuid();

            internal ManagedReplayConnections Capture { get; } = new();

            internal ManagedReplayRouteState State { get; }

            internal AgentInstanceDirectory Instances { get; }

            internal ManagedReplayRouteBroker Broker { get; }

            // How many lists or acquires the broker asked the window for, and how many it answered, however.
            internal int Asked => Volatile.Read(ref _asked);

            internal int Answered => Volatile.Read(ref _answered);

            internal ManagedReplayRouteLease[] Leases
            {
                get
                {
                    lock (_leases)
                    {
                        return _leases.ToArray();
                    }
                }
            }

            internal Task<ManagedReplayRouteSession> AcquireSessionAsync() =>
                ManagedReplayRouteClient.AcquireAsync(Instances, CaptureId, CancellationToken.None).WaitAsync(Wait);

            public async ValueTask DisposeAsync()
            {
                // Each step runs even when one before it failed, and the folder always goes.
                try
                {
                    await Broker.DisposeAsync().AsTask().WaitAsync(Wait);
                }
                finally
                {
                    try
                    {
                        State.Invalidate();
                        using var deadline = new CancellationTokenSource(Wait);
                        Assert.True(await Capture.AbortAndDrainAsync(deadline.Token));
                    }
                    finally
                    {
                        TestFolderCleanup.Delete(_folder);
                    }
                }
            }

            private async Task<ManagedReplayRouteDescriptor[]> ListAsync()
            {
                Interlocked.Increment(ref _asked);
                try
                {
                    await _window;
                    if (_failure != null)
                    {
                        throw _failure;
                    }

                    ManagedReplayRouteDescriptor route = new(CaptureId, RunId, "http://127.0.0.1:8080", "127.0.0.1");
                    return State.IsCurrent ? new[] { route } : Array.Empty<ManagedReplayRouteDescriptor>();
                }
                finally
                {
                    Interlocked.Increment(ref _answered);
                }
            }

            private async Task<ManagedReplayRouteLease> AcquireAsync(Guid captureId)
            {
                Interlocked.Increment(ref _asked);
                try
                {
                    await _window;
                    if (_failure != null)
                    {
                        throw _failure;
                    }

                    if (captureId != CaptureId || !State.IsCurrent)
                    {
                        return null;
                    }

                    ManagedReplayRouteLease lease = State.Acquire();
                    lock (_leases)
                    {
                        _leases.Add(lease);
                    }

                    return lease;
                }
                finally
                {
                    Interlocked.Increment(ref _answered);
                }
            }
        }

        // Connections that take every request and hold responses until aborted or closed, counting how many opened.
        private sealed class HeldStreams
        {
            private int _count;

            internal int Count => Volatile.Read(ref _count);

            internal ValueTask<ManagedReplayStream> Open(ManagedReplayHop hop, ClientProcessInfo client, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _count);
                return ValueTask.FromResult<ManagedReplayStream>(new HeldStream());
            }
        }

        private sealed class HeldStream : ManagedReplayStream
        {
            private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _ended;

            internal override ManagedReplayRefusal? Refusal => null;

            internal override bool IsClosed => Volatile.Read(ref _ended) != 0;

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => true;

            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            internal override void Abort() => End();

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count) =>
                ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                await _closed.Task.WaitAsync(cancellationToken);
                throw new IOException("The held connection was closed.");
            }

            public override void Write(byte[] buffer, int offset, int count)
            {
            }

            public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
                ValueTask.CompletedTask;

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                End();
                base.Dispose(disposing);
            }

            private void End()
            {
                Volatile.Write(ref _ended, 1);
                _closed.TrySetResult();
            }
        }
    }
}
