// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.IO.Pipelines;
using System.Net.Http;
using System.Text;
using Microsoft.AspNetCore.Connections;
using XMAT.DataAbstractionLayer;
using XMAT.Operations.Processes;
using XMAT.Operations.Replay;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Proxy
{
    // The seam carrying a managed replay request into a capture's pipeline without a socket: hop checks, the verdict,
    // one run's admission with its capacity and drain, and the replay's end of a connection. In memory only.
    public sealed class ManagedReplayConnectionTests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
        private static readonly ClientProcessInfo Client = ManagedReplayClients.Unresolved;

        private static readonly ConnectionDelegate UntilClosed = async connection =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, connection.ConnectionClosed);
            }
            catch (OperationCanceledException)
            {
            }
        };

        [Theory]
        [InlineData("http://127.0.0.1/", true)]
        [InlineData("http://127.0.0.1:8081/path?query", true)]
        [InlineData("http://127.255.255.254:1/", true)]
        [InlineData("http://[::1]:8081/", true)]
        [InlineData("https://127.0.0.1/", false)]
        [InlineData("ftp://127.0.0.1/", false)]
        [InlineData("http://localhost/", false)]
        [InlineData("http://example.test/", false)]
        [InlineData("http://10.0.0.1/", false)]
        [InlineData("http://[::ffff:127.0.0.1]/", false)]
        [InlineData("http://[fe80::1]/", false)]
        [InlineData("http://[::1%251]:8081/", false)]
        [InlineData("http://user@127.0.0.1/", false)]
        public void AHop_ReachesOnlyHttpOriginsNamedByALoopbackAddress(string url, bool inScope)
        {
            bool parsed = Uri.TryCreate(url, UriKind.Absolute, out Uri uri);

            Assert.Equal(inScope, parsed && ManagedReplayHop.IsManagedScope(uri));
            if (inScope)
            {
                _ = new ManagedReplayHop("GET", uri, Guid.NewGuid(), 0);
            }
            else if (parsed)
            {
                Assert.Throws<ArgumentException>(() => new ManagedReplayHop("GET", uri, Guid.NewGuid(), 0));
            }
        }

        [Fact]
        public void AHop_NeedsAMethodOtherThanConnect_ASendIdentity_AndAHopNumber()
        {
            var url = new Uri("http://127.0.0.1:8081/");

            Assert.Throws<ArgumentNullException>(() => new ManagedReplayHop(null, url, Guid.NewGuid(), 0));
            Assert.Throws<ArgumentNullException>(() => new ManagedReplayHop("GET", null, Guid.NewGuid(), 0));
            Assert.Throws<ArgumentException>(() => new ManagedReplayHop("CONNECT", url, Guid.NewGuid(), 0));
            Assert.Throws<ArgumentException>(() => new ManagedReplayHop("connect", url, Guid.NewGuid(), 0));
            Assert.Throws<ArgumentException>(() => new ManagedReplayHop(string.Empty, url, Guid.NewGuid(), 0));
            Assert.Throws<ArgumentException>(() => new ManagedReplayHop("GE T", url, Guid.NewGuid(), 0));
            Assert.Throws<ArgumentException>(() => new ManagedReplayHop("GET", url, Guid.Empty, 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => new ManagedReplayHop("GET", url, Guid.NewGuid(), -1));
        }

        [Fact]
        public void AHop_IsItsMethodOriginAndHost_AndIsStoredAsItsSendAndNumber()
        {
            Guid send = Guid.NewGuid();
            var hop = new ManagedReplayHop("POST", new Uri("http://[::1]:8081/a?b"), send, 2);

            Assert.Equal(
                ("POST", "http://[::1]:8081/", "[::1]:8081", send, 2),
                (hop.Method, hop.Origin.ToString(), hop.Authority, hop.SendId, hop.Hop));
            Assert.Equal($"send:{send:N};hop:2", hop.Provenance.ToStoredValue());
            Assert.True(ManagedReplayProvenance.TryParse(hop.Provenance.ToStoredValue(), out ManagedReplayProvenance read));
            Assert.Equal(hop.Provenance, read);
        }

        // Exactly its method, its origin wherever the path goes, and one Host that names it; anything else is changed.
        [Theory]
        [InlineData("GET", "http://127.0.0.1:8081/other?q=1", "127.0.0.1:8081", null)]
        [InlineData("GET", "http://127.0.0.1:8081/", "127.0.0.1:8081", null)]
        [InlineData("POST", "http://127.0.0.1:8081/", "127.0.0.1:8081", "changed")]
        [InlineData("get", "http://127.0.0.1:8081/", "127.0.0.1:8081", "changed")]
        [InlineData("GET", "http://127.0.0.2:8081/", "127.0.0.2:8081", "changed")]
        [InlineData("GET", "http://127.0.0.1:8082/", "127.0.0.1:8082", "changed")]
        [InlineData("GET", "http://127.0.0.1:8081/", "127.0.0.2:8081", "changed")]
        [InlineData("GET", "http://127.0.0.1:8081/", "127.0.0.1", "changed")]
        [InlineData("GET", "http://127.0.0.1:8081/", "127.0.0.1:8081, 127.0.0.1:8081", "changed")]
        [InlineData("GET", "http://localhost:8081/", "localhost:8081", "scope")]
        [InlineData("GET", "https://127.0.0.1:8081/", "127.0.0.1:8081", "scope")]
        public void AHop_ChecksARequestsMethodTargetAndHost(string method, string url, string authority, string code)
        {
            Assert.Equal(code, Code(Hop().Check(method, new Uri(url), authority)));
        }

        // Before its policy: one plain HTTP/1.1 request in absolute form with one Host; CONNECT, other versions and
        // upgrades are unsupported, and an origin-form target, no Host or two Hosts are changed.
        [Theory]
        [InlineData("GET", "http://127.0.0.1:8081/a", "HTTP/1.1", "Host: 127.0.0.1:8081", null)]
        [InlineData("CONNECT", "127.0.0.1:8081", "HTTP/1.1", "Host: 127.0.0.1:8081", "unsupported")]
        [InlineData("GET", "http://127.0.0.1:8081/a", "HTTP/1.0", "Host: 127.0.0.1:8081", "unsupported")]
        [InlineData("GET", "http://127.0.0.1:8081/a", "HTTP/1.1", "Host: 127.0.0.1:8081|Upgrade: websocket", "unsupported")]
        [InlineData("GET", "http://127.0.0.1:8081/a", "HTTP/1.1", "Host: 127.0.0.1:8081|Connection: keep-alive, Upgrade", "unsupported")]
        [InlineData("GET", "/a", "HTTP/1.1", "Host: 127.0.0.1:8081", "changed")]
        [InlineData("GET", "http://127.0.0.1:8081/a", "HTTP/1.1", "", "changed")]
        [InlineData("GET", "http://127.0.0.1:8081/a", "HTTP/1.1", "Host: 127.0.0.1:8081|Host: 127.0.0.1:8081", "changed")]
        [InlineData("GET", "http://127.0.0.1:8081/a", "HTTP/1.1", "Host: 127.0.0.2:8081", "changed")]
        [InlineData("POST", "http://127.0.0.1:8081/a", "HTTP/1.1", "Host: 127.0.0.1:8081", "changed")]
        [InlineData("GET", "http://localhost:8081/a", "HTTP/1.1", "Host: localhost:8081", "scope")]
        public void BeforeItsPolicy_TheCaptureTakesOnlyAPlainRequestForTheHop(
            string method, string target, string version, string headers, string code)
        {
            Assert.Equal(code, Code(ManagedReplayPolicy.CheckReceived(Hop(), Request(method, target, version, headers))));
        }

        // After the policy, before answering or forwarding: the computed target and request; no Host takes the target's.
        [Theory]
        [InlineData("GET", "http://127.0.0.1:8081/b", "", null)]
        [InlineData("GET", "http://127.0.0.1:8081/b", "Host: 127.0.0.1:8081", null)]
        [InlineData("GET", "http://127.0.0.1:9/b", "", "changed")]
        [InlineData("GET", "http://127.0.0.1:8081/b", "Host: 127.0.0.1:9", "changed")]
        [InlineData("GET", "http://127.0.0.1:8081/b", "Host: 127.0.0.1:8081|Host: 127.0.0.1:8081", "changed")]
        [InlineData("DELETE", "http://127.0.0.1:8081/b", "", "changed")]
        [InlineData("GET", "http://10.0.0.1:8081/b", "", "scope")]
        [InlineData("GET", "http://127.0.0.1:8081/b", "Upgrade: h2c", "unsupported")]
        public void AfterItsPolicy_TheCaptureChecksTheTargetThatItComputed(
            string method, string target, string headers, string code)
        {
            ClientRequest request = Request(method, "http://127.0.0.1:8081/a", "HTTP/1.1", headers);

            Assert.Equal(code, Code(ManagedReplayPolicy.CheckTarget(Hop(), request, new Uri(target))));
        }

        // Immediately before it sends, after any breakpoint, the capture checks the outbound request once more.
        [Theory]
        [InlineData("GET", "http://127.0.0.1:8081/c", null, null, null)]
        [InlineData("GET", "http://127.0.0.1:8081/c", "Host", "127.0.0.1:8081", null)]
        [InlineData("GET", "http://127.0.0.1:8081/c", "Host", "127.0.0.1:9", "changed")]
        [InlineData("GET", "http://127.0.0.1:9/c", null, null, "changed")]
        [InlineData("PUT", "http://127.0.0.1:8081/c", null, null, "changed")]
        [InlineData("GET", "http://[::1]:8081/c", null, null, "changed")]
        [InlineData("GET", "http://192.0.2.1:8081/c", null, null, "scope")]
        [InlineData("GET", "http://127.0.0.1:8081/c", "Upgrade", "websocket", "unsupported")]
        [InlineData("GET", "http://127.0.0.1:8081/c", "Connection", "Upgrade", "unsupported")]
        public void BeforeItSends_TheCaptureChecksTheOutboundRequest(
            string method, string url, string header, string value, string code)
        {
            using var message = new HttpRequestMessage(new HttpMethod(method), url);
            if (header != null)
            {
                Assert.True(message.Headers.TryAddWithoutValidation(header, value));
            }

            Assert.Equal(code, Code(ManagedReplayPolicy.CheckOutbound(Hop(), message)));
        }

        [Fact]
        public void TheVerdict_IsTheFirstRefusal()
        {
            var outcome = new ManagedReplayOutcome();

            Assert.Null(outcome.Refusal);
            Assert.True(outcome.TryRefuse(ManagedReplayRefusal.Changed));
            Assert.False(outcome.TryRefuse(ManagedReplayRefusal.Rejected));
            Assert.Equal(ManagedReplayRefusal.Changed, outcome.Refusal);
        }

        [Fact]
        public void ASealedVerdict_TakesNoLaterRefusal_AndKeepsAnEarlierOne()
        {
            var unset = new ManagedReplayOutcome();
            unset.Seal();
            var refused = new ManagedReplayOutcome();
            Assert.True(refused.TryRefuse(ManagedReplayRefusal.Changed));
            refused.Seal();

            Assert.False(unset.TryRefuse(ManagedReplayRefusal.Rejected));
            Assert.Null(unset.Refusal);
            Assert.False(refused.TryRefuse(ManagedReplayRefusal.Rejected));
            Assert.Equal(ManagedReplayRefusal.Changed, refused.Refusal);
        }

        // An abort fails the pipeline's pending read, which the proxy may take for a failed read before ConnectionClosed;
        // the refusal that follows is not the capture's verdict, and a verdict set before the abort stays.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AnAbort_SealsTheVerdict_SoTheRequestThatItCutShortIsNeverRefused(bool refusedBefore)
        {
            var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var refusedAfter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var connections = new ManagedReplayConnections();
            Guid run = Guid.NewGuid();
            connections.Open(
                run,
                async connection =>
                {
                    ManagedReplayOutcome outcome = connection.Features.Get<ManagedReplayConnectionFeature>().Outcome;
                    if (refusedBefore)
                    {
                        outcome.TryRefuse(ManagedReplayRefusal.Changed);
                    }

                    PipeReader input = connection.Transport.Input;
                    reading.SetResult();
                    try
                    {
                        while (true)
                        {
                            ReadResult result = await input.ReadAsync();
                            input.AdvanceTo(result.Buffer.End);
                            if (result.IsCompleted)
                            {
                                break;
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        // The abort completed the request with ConnectionAbortedException.
                    }

                    refusedAfter.SetResult(outcome.TryRefuse(ManagedReplayRefusal.Rejected));
                },
                CancellationToken.None);
            using ManagedReplayClientStream client = connections.Connect(run, Hop(), Client);
            await client.WriteAsync("POST http://127.0.0.1:8081/ HTTP/1.1\r\n"u8.ToArray());
            await reading.Task.WaitAsync(Wait);

            client.Abort();

            Assert.False(await refusedAfter.Task.WaitAsync(Wait));
            await client.ServerCompletion.WaitAsync(Wait);
            Assert.Equal(refusedBefore ? ManagedReplayRefusal.Changed : (ManagedReplayRefusal?)null, client.Refusal);
        }

        [Fact]
        public void EachRefusal_HasOneCode()
        {
            ManagedReplayRefusal[] refusals = Enum.GetValues<ManagedReplayRefusal>();

            Assert.Equal(
                new[] { "unsupported", "scope", "changed", "loop", "rejected" },
                refusals.Select(ManagedReplayRefusals.ToCode));
            Assert.All(refusals, refusal =>
            {
                Assert.True(ManagedReplayRefusals.TryParse(ManagedReplayRefusals.ToCode(refusal), out ManagedReplayRefusal parsed));
                Assert.Equal(refusal, parsed);
            });
            Assert.False(ManagedReplayRefusals.TryParse("Changed", out _));
            Assert.False(ManagedReplayRefusals.TryParse(null, out _));
        }

        [Fact]
        public void Admission_IsOnlyForTheRunThatOpenedIt_UntilItStopsOrCloses()
        {
            var connections = new ManagedReplayConnections();
            Guid run = Guid.NewGuid();
            AssertRefused(ReplayOperation.ManagedRouteClosedCode, () => connections.Connect(run, Hop(), Client));
            Assert.Throws<ArgumentNullException>(() => connections.Open(run, null, CancellationToken.None));

            using var stopping = new CancellationTokenSource();
            connections.Open(run, UntilClosed, stopping.Token);
            Assert.Throws<ArgumentNullException>(() => connections.Connect(run, null, Client));
            Assert.Throws<ArgumentNullException>(() => connections.Connect(run, Hop(), null));
            AssertRefused(ReplayOperation.ManagedRouteClosedCode, () => connections.Connect(Guid.NewGuid(), Hop(), Client));
            Assert.Throws<InvalidOperationException>(() => connections.Open(Guid.NewGuid(), UntilClosed, CancellationToken.None));
            stopping.Cancel();
            AssertRefused(ReplayOperation.ManagedRouteClosedCode, () => connections.Connect(run, Hop(), Client));

            var reopened = new ManagedReplayConnections();
            reopened.Open(run, UntilClosed, CancellationToken.None);
            reopened.Close();
            AssertRefused(ReplayOperation.ManagedRouteClosedCode, () => reopened.Connect(run, Hop(), Client));
            Assert.Equal((0, 0), (connections.ActiveCount, reopened.ActiveCount));
        }

        // One more is refused, never queued, and a connection that ended frees its place.
        [Fact]
        public async Task Admission_ServesItsCapacityAtATime_AndRefusesMore()
        {
            var connections = new ManagedReplayConnections();
            Guid run = Guid.NewGuid();
            connections.Open(run, UntilClosed, CancellationToken.None);
            var clients = new List<ManagedReplayClientStream>();
            try
            {
                for (int index = 0; index < ManagedReplayConnections.Capacity; index++)
                {
                    clients.Add(connections.Connect(run, Hop(), Client));
                }

                AssertRefused(ReplayOperation.ManagedRouteBusyCode, () => connections.Connect(run, Hop(), Client));
                Assert.Equal(ManagedReplayConnections.Capacity, connections.ActiveCount);

                clients[0].Abort();
                await clients[0].ServerCompletion.WaitAsync(Wait);
                clients.Add(connections.Connect(run, Hop(), Client));
                Assert.Equal(ManagedReplayConnections.Capacity, connections.ActiveCount);

                using var deadline = new CancellationTokenSource(Wait);
                Assert.True(await connections.AbortAndDrainAsync(deadline.Token));
                Assert.Equal(0, connections.ActiveCount);
                Assert.All(clients, client => Assert.True(client.IsClosed));
                AssertRefused(ReplayOperation.ManagedRouteClosedCode, () => connections.Connect(run, Hop(), Client));
            }
            finally
            {
                clients.ForEach(client => client.Dispose());
            }
        }

        // It aborts every connection, and admission can't reopen, for any run, until the running pipeline has returned.
        [Fact]
        public async Task TheDrain_ClosesAdmissionFirst_AndIsFalseWhileAPipelineStillRuns()
        {
            var connections = new ManagedReplayConnections();
            Guid run = Guid.NewGuid();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            connections.Open(run, Signalling(started, _ => release.Task), CancellationToken.None);
            using ManagedReplayClientStream client = connections.Connect(run, Hop(), Client);
            await started.Task.WaitAsync(Wait);

            using (var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(200)))
            {
                Assert.False(await connections.AbortAndDrainAsync(deadline.Token));
            }

            Assert.True(client.IsClosed);
            AssertRefused(ReplayOperation.ManagedRouteClosedCode, () => connections.Connect(run, Hop(), Client));
            Assert.Equal(1, connections.ActiveCount);
            Assert.Throws<InvalidOperationException>(() => connections.Open(Guid.NewGuid(), UntilClosed, CancellationToken.None));

            release.SetResult();
            await client.ServerCompletion.WaitAsync(Wait);
            Assert.Equal(0, connections.ActiveCount);
            connections.Open(Guid.NewGuid(), UntilClosed, CancellationToken.None);
        }

        // The pipeline finds the run, hop and client that the connection was admitted with.
        [Fact]
        public async Task AConnection_CarriesTheRequestIn_AndTheResponseOut_ThenItsEnd()
        {
            const string RequestText = "GET http://127.0.0.1:8081/ HTTP/1.1\r\nHost: 127.0.0.1:8081\r\n\r\n";
            const string ResponseText = "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok";
            var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            ManagedReplayConnectionFeature feature = null;
            var connections = new ManagedReplayConnections();
            Guid run = Guid.NewGuid();
            connections.Open(
                run,
                async connection =>
                {
                    feature = connection.Features.Get<ManagedReplayConnectionFeature>();
                    received.SetResult(await ReadHeadAsync(connection.Transport.Input));
                    await connection.Transport.Output.WriteAsync(Encoding.ASCII.GetBytes(ResponseText));
                },
                CancellationToken.None);
            ManagedReplayHop hop = Hop();
            using ManagedReplayClientStream client = connections.Connect(run, hop, Client);

            await client.WriteAsync(Encoding.ASCII.GetBytes(RequestText));

            Assert.Equal(RequestText, await received.Task.WaitAsync(Wait));
            Assert.Equal(ResponseText, await ReadToEndAsync(client));
            Assert.Equal(0, await client.ReadAsync(new byte[1]));
            await client.ServerCompletion.WaitAsync(Wait);
            Assert.Equal(0, connections.ActiveCount);
            Assert.Equal((run, hop, Client), (feature.RunId, feature.Hop, feature.Client));
            Assert.Null(client.Refusal);
            Assert.False(client.IsClosed);
        }

        [Fact]
        public async Task AZeroByteRead_WaitsForTheResponse_WithoutTakingAnyOfIt()
        {
            var respond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var connections = new ManagedReplayConnections();
            Guid run = Guid.NewGuid();
            connections.Open(
                run,
                async connection =>
                {
                    await respond.Task;
                    await connection.Transport.Output.WriteAsync("ok"u8.ToArray());
                },
                CancellationToken.None);
            using ManagedReplayClientStream client = connections.Connect(run, Hop(), Client);

            Task<int> waiting = client.ReadAsync(Memory<byte>.Empty).AsTask();
            await Task.Delay(50);
            Assert.False(waiting.IsCompleted);
            respond.SetResult();

            Assert.Equal(0, await waiting.WaitAsync(Wait));
            Assert.Equal("ok", await ReadToEndAsync(client));
        }

        [Fact]
        public async Task AnAbort_FailsThePendingRead_AndClosesThePipelinesConnection()
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var connections = new ManagedReplayConnections();
            Guid run = Guid.NewGuid();
            connections.Open(
                run,
                Signalling(started, async connection =>
                {
                    await UntilClosed(connection);
                    closed.SetResult();
                }),
                CancellationToken.None);
            using ManagedReplayClientStream client = connections.Connect(run, Hop(), Client);
            await started.Task.WaitAsync(Wait);
            Task<int> pending = client.ReadAsync(new byte[1]).AsTask();

            client.Abort();

            await Assert.ThrowsAsync<IOException>(() => pending.WaitAsync(Wait));
            await closed.Task.WaitAsync(Wait);
            Assert.True(client.IsClosed);
            await Assert.ThrowsAsync<IOException>(() => client.ReadAsync(new byte[1]).AsTask());
            await Assert.ThrowsAsync<IOException>(() => client.WriteAsync(new byte[1]).AsTask());
            await client.ServerCompletion.WaitAsync(Wait);
            Assert.Equal(0, connections.ActiveCount);
        }

        // What a pipeline still produces after the grace has nobody to read it.
        [Fact]
        public async Task ClosingTheReplaysEnd_EndsTheRequest_AndClosesAPipelineThatOutlivesItsGrace()
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var requestEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var connections = new ManagedReplayConnections { ClientCloseGrace = TimeSpan.FromMilliseconds(100) };
            Guid run = Guid.NewGuid();
            connections.Open(
                run,
                Signalling(started, async connection =>
                {
                    while (true)
                    {
                        ReadResult result = await connection.Transport.Input.ReadAsync();
                        connection.Transport.Input.AdvanceTo(result.Buffer.End);
                        if (result.IsCompleted)
                        {
                            break;
                        }
                    }

                    requestEnded.SetResult();
                    await UntilClosed(connection);
                    closed.SetResult();
                }),
                CancellationToken.None);
            ManagedReplayClientStream client = connections.Connect(run, Hop(), Client);
            await started.Task.WaitAsync(Wait);
            await client.WriteAsync("GET"u8.ToArray());

            client.Dispose();

            await requestEnded.Task.WaitAsync(Wait);
            await closed.Task.WaitAsync(Wait);
            await client.ServerCompletion.WaitAsync(Wait);
            Assert.True(client.IsClosed);
            Assert.Equal(0, connections.ActiveCount);
            Assert.Throws<ObjectDisposedException>(() => client.Write(new byte[1], 0, 1));
        }

        // The response, empty here, still ends.
        [Fact]
        public async Task AWrite_AfterThePipelineReturned_Fails()
        {
            var connections = new ManagedReplayConnections();
            Guid run = Guid.NewGuid();
            connections.Open(run, _ => Task.CompletedTask, CancellationToken.None);
            using ManagedReplayClientStream client = connections.Connect(run, Hop(), Client);
            await client.ServerCompletion.WaitAsync(Wait);

            await Assert.ThrowsAsync<IOException>(async () => await client.WriteAsync("GET"u8.ToArray()));
            Assert.Equal(0, await client.ReadAsync(new byte[1]));
            Assert.Equal(0, connections.ActiveCount);
        }

        private static ManagedReplayHop Hop() => new("GET", new Uri("http://127.0.0.1:8081/"), Guid.NewGuid(), 0);

        // A connection aborted before its pipeline starts never runs it, so tests wait for STARTED before ending one.
        private static ConnectionDelegate Signalling(TaskCompletionSource started, ConnectionDelegate pipeline) =>
            connection =>
            {
                started.SetResult();
                return pipeline(connection);
            };

        // A request as the proxy's reader gives it; HEADERS are NAME: VALUE fields separated by "|".
        private static ClientRequest Request(string method, string target, string version, string headers)
        {
            var request = new ClientRequest { Method = method, Path = target, Version = version };
            foreach (string field in headers.Split('|', StringSplitOptions.RemoveEmptyEntries))
            {
                int colon = field.IndexOf(':', StringComparison.Ordinal);
                request.Headers.Add(field[..colon], field[(colon + 1)..].Trim());
            }

            return request;
        }

        private static string Code(ManagedReplayRefusal? refusal) =>
            refusal is ManagedReplayRefusal value ? ManagedReplayRefusals.ToCode(value) : null;

        private static void AssertRefused(string code, Action connect) =>
            Assert.Equal(code, Assert.Throws<ManagedReplayRouteException>(connect).Code);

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

        private static async Task<string> ReadToEndAsync(Stream stream)
        {
            using var content = new MemoryStream();
            var buffer = new byte[256];
            for (int read; (read = await stream.ReadAsync(buffer).AsTask().WaitAsync(Wait)) > 0;)
            {
                content.Write(buffer, 0, read);
            }

            return Encoding.ASCII.GetString(content.ToArray());
        }
    }
}
