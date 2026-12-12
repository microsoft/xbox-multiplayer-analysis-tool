// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Pipes;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using XMAT.AgentAccess;
using XMAT.DataAbstractionLayer;
using XMAT.Logic.Replay;
using XMAT.Operations;
using XMAT.Operations.Processes;
using XMAT.Operations.Replay;
using XMAT.SharedInterfaces;
using XMAT.Tests.Fixtures;
using XMAT.Tests.Operations.Analysis;
using XMAT.Tests.Proxy;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Replay
{
    // Broker gates: its connection limit starves neither the control pipe nor Stop, a process that reads nothing keeps
    // its connection only for a bounded time, and a route token never leaves the broker's pipes. Loopback only.
    [Collection(IsolatedProxyTests.Name)]
    public sealed class ManagedReplayGateBrokerTests
    {
        // Listing and acquiring still answer; Stop ends within its budget, ends every connection, which the CLI learns, and
        // leaves none, so the next run can take the full limit again.
        [Fact]
        public async Task TheBrokersLimitOfHeldConnections_StarvesNeitherListAcquireNorStop_WhichFreesEveryPlace()
        {
            const string Held = "GET http://127.0.0.1:9/held HTTP/1.1\r\nHost: 127.0.0.1:9\r\n\r\n";
            var origin = GateOrigin.Holding();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler);
            await using GateBroker broker = GateBroker.ForCapture(capture.Controller);
            Assert.True(capture.Controller.TryGetManagedReplayRoute(out ManagedReplayRouteDescriptor route));
            var streams = new List<ManagedReplayStream>();
            try
            {
                using ManagedReplayRouteSession session = await broker.AcquireSessionAsync(route.CaptureId);
                var pending = new List<Task<int>>();
                for (int index = 0; index < ManagedReplayRouteBroker.MaximumStreams; index++)
                {
                    ManagedReplayStream stream = await session.Lease.OpenStreamAsync(
                        GateCapture.Hop(), client: null, CancellationToken.None);
                    streams.Add(stream);
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(Held)).AsTask().WaitAsync(GateCapture.Wait);
                    pending.Add(stream.ReadAsync(new byte[1]).AsTask());
                }

                await GateCapture.UntilAsync(() => origin.Requests == ManagedReplayRouteBroker.MaximumStreams);
                IReadOnlyList<ManagedReplayRouteInfo> listed = await ManagedReplayRouteClient
                    .ListAsync(broker.Instances, broker.InstanceId, CancellationToken.None)
                    .WaitAsync(GateCapture.Wait);
                Assert.Equal(route.RunId, Assert.Single(listed).RunId);
                using (ManagedReplayRouteSession other = await broker.AcquireSessionAsync(route.CaptureId))
                {
                    Assert.True(other.Lease.IsCurrent);
                }

                await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

                foreach (Task<int> read in pending)
                {
                    await Assert.ThrowsAnyAsync<IOException>(() => read.WaitAsync(GateCapture.Wait));
                }

                Assert.All(streams, stream => Assert.True(stream.IsClosed));
                Assert.False(session.Lease.IsCurrent);
                Assert.Equal(0, capture.Proxy.ManagedConnections.ActiveCount);
            }
            finally
            {
                streams.ForEach(stream => stream.Dispose());
            }

            await capture.Controller.StartProxyAsync(false);
            using ManagedReplayRouteSession next = await broker.AcquireSessionAsync(route.CaptureId);
            var reopened = new List<ManagedReplayStream>();
            try
            {
                using var deadline = new CancellationTokenSource(GateCapture.Wait);
                while (reopened.Count < ManagedReplayRouteBroker.MaximumStreams)
                {
                    try
                    {
                        reopened.Add(await next.Lease.OpenStreamAsync(GateCapture.Hop(), client: null, deadline.Token));
                    }
                    catch (ManagedReplayRouteException exception) when (exception.Code == ReplayOperation.ManagedRouteBusyCode)
                    {
                        await Task.Delay(10, deadline.Token);
                    }
                }

                Assert.NotEqual(route.RunId, next.Lease.RunId);
            }
            finally
            {
                reopened.ForEach(stream => stream.Dispose());
            }
        }

        // The broker writes the whole response, reads and drops what the process may still write for the drain timeout,
        // then ends the connection and frees its place, though the route is still current.
        [Fact]
        public async Task APeerThatReadsNothing_IsClosedAtTheDrainDeadline_OnceItsResponseEnded()
        {
            var answering = new AnsweringStream("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"u8.ToArray());
            ManagedReplayRouteState route = GateBroker.Route((_, _, _) => ValueTask.FromResult<ManagedReplayStream>(answering));
            await using GateBroker broker = GateBroker.ForRoute(route, drainTimeout: TimeSpan.FromMilliseconds(500));
            (NamedPipeClientStream control, ManagedReplayPipeResponse granted) = await broker.AcquireOnPipeAsync(route.CaptureId);
            using (control)
            using (NamedPipeClientStream data = await broker.OpenDataAsync())
            {
                Assert.Equal(
                    ManagedReplayPipeProtocol.StreamOperation,
                    (await GateBroker.ExchangeAsync(data, GateBroker.StreamRequest(route, granted.Token))).Type);
                await data.WriteAsync(Encoding.ASCII.GetBytes(GateBroker.Request)).AsTask().WaitAsync(GateCapture.Wait);

                await answering.Disposed.WaitAsync(GateCapture.Wait);

                Assert.False(answering.Aborted);
                Assert.True(route.IsCurrent);
            }
        }

        // A slow reader may keep its connection while the route lasts, but not after: the route's end aborts the capture's
        // side at once, so Stop never waits, and the broker must give up its blocked write in bounded time and free the
        // place. Each frame, 64 KiB plus header, overfills the pipe's 64 KiB buffer, so a non-reader soon blocks the write.
        [Fact]
        public async Task APeerThatStopsReading_IsClosedOnceItsRouteEnds_AndItsPlaceIsFreed()
        {
            var flood = new FloodStream();
            ManagedReplayRouteState route = GateBroker.Route((_, _, _) => ValueTask.FromResult<ManagedReplayStream>(flood));
            await using GateBroker broker = GateBroker.ForRoute(route);
            (NamedPipeClientStream control, ManagedReplayPipeResponse granted) = await broker.AcquireOnPipeAsync(route.CaptureId);
            using (control)
            using (NamedPipeClientStream data = await broker.OpenDataAsync())
            {
                Assert.Equal(
                    ManagedReplayPipeProtocol.StreamOperation,
                    (await GateBroker.ExchangeAsync(data, GateBroker.StreamRequest(route, granted.Token))).Type);
                await data.WriteAsync(Encoding.ASCII.GetBytes(GateBroker.Request)).AsTask().WaitAsync(GateCapture.Wait);
                await flood.FirstRead.WaitAsync(GateCapture.Wait);

                await Task.Run(route.Invalidate).WaitAsync(GateCapture.Wait);
                Assert.True(flood.Aborted);

                await flood.Disposed.WaitAsync(GateCapture.Wait);
            }
        }

        // A holder that stopped reading as its route ended, then reads the rest but never closes its pipe, keeps the
        // connection only NoticeTimeout past the route's end; the later end of the response extends nothing.
        [Fact]
        public async Task AResponseThatEndsAfterItsRoute_GivesItsHolderNoMoreTimeThanTheRoutesEndLeft()
        {
            var clock = new BreakpointCoordinatorTests.ManualClock();
            var flood = new FloodStream();
            ManagedReplayRouteState route = GateBroker.Route((_, _, _) => ValueTask.FromResult<ManagedReplayStream>(flood));
            await using GateBroker broker = GateBroker.ForRoute(route, relayClock: clock);
            (NamedPipeClientStream control, ManagedReplayPipeResponse granted) = await broker.AcquireOnPipeAsync(route.CaptureId);
            using (control)
            using (NamedPipeClientStream data = await broker.OpenDataAsync())
            {
                Assert.Equal(
                    ManagedReplayPipeProtocol.StreamOperation,
                    (await GateBroker.ExchangeAsync(data, GateBroker.StreamRequest(route, granted.Token))).Type);
                await data.WriteAsync(Encoding.ASCII.GetBytes(GateBroker.Request)).AsTask().WaitAsync(GateCapture.Wait);
                await flood.FirstRead.WaitAsync(GateCapture.Wait);

                await Task.Run(route.Invalidate).WaitAsync(GateCapture.Wait);
                TimeSpan deadline = Assert.Single(clock.DueTimes());
                Assert.Equal(ManagedReplayRouteBroker.NoticeTimeout, deadline);

                // Halfway to that deadline the holder reads on, to the response's end, which starts its drain time.
                TimeSpan halfway = deadline / 2;
                clock.Advance(halfway);
                Assert.Equal(ManagedReplayPipeProtocol.ClosedFrame, await ReadToTheEndFrameAsync(data));
                await GateCapture.UntilAsync(() => clock.DueTimes().Contains(halfway + broker.Server.DrainTimeout));

                clock.Advance(deadline - halfway);
                Assert.False(flood.Disposed.IsCompleted);
                Assert.Equal(1, clock.FireDueTimers());
                await flood.Disposed.WaitAsync(GateCapture.Wait);
                Assert.Equal(0, await data.ReadAsync(new byte[1]).AsTask().WaitAsync(GateCapture.Wait));
            }
        }

        // The token, granted on acquire, reaches no origin request, replay record, stored row, SAZ (ordinary or sanitized),
        // agent projection, warning or log; the send reached the capture as the CLI's own process, without TCP.
        [Fact]
        public async Task ARouteToken_ReachesNoRequestRowArchiveProjectionOrLog()
        {
            var origin = GateOrigin.Answering("token-free");
            var senders = new GateSenders();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler);
            var accepted = new ConcurrentQueue<IPEndPoint>();
            capture.Proxy.ReceivedInitialConnection += (_, connection) =>
            {
                if (connection.ProcessContext?.ClientEndPoint is IPEndPoint endpoint)
                {
                    accepted.Enqueue(endpoint);
                }
            };
            await using GateBroker broker = GateBroker.ForCapture(capture.Controller);
            Assert.True(capture.Controller.TryGetManagedReplayRoute(out ManagedReplayRouteDescriptor route));
            var draft = new RequestReplayDraft
            {
                Method = "POST",
                Url = GateCapture.OriginUrl + "/token-check",
                HeadersText = "X-Gate: header\r\nContent-Type: text/plain",
                BodyText = "gate body",
            };
            var exchanges = new GateExchanges();

            (ManagedReplayRouteSession session, string token) =
                await broker.AcquireSessionAndTokenAsync(route.CaptureId, route.RunId);
            OperationResult<ReplayResult> run;
            using (session)
            {
                run = await senders.Operation().ExecuteAsync(
                    GateCapture.Managed(draft, session.Lease, allowUnsafeMethods: true, sink: exchanges),
                    OperationContext.None,
                    CancellationToken.None).WaitAsync(GateCapture.Wait);
            }

            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);

            ReplayItemResult item = Assert.Single(run.Value.Items);
            Assert.Equal((ReplayOutcome.Completed, 200, 10L), (item.Outcome, item.StatusCode, item.ResponseBytes));
            Assert.True(ManagedReplayPipeProtocol.IsToken(token));
            Assert.Empty(accepted);
            IReadOnlyList<IDataRecord> rows = capture.RowsFor(string.Empty);
            var row = new ProxyConnectionModel(Assert.Single(rows));
            Assert.Equal(
                (ClientProcessStatus.Local, Environment.ProcessId),
                (row.ClientProcess.Status, row.ClientProcess.ProcessId));
            Assert.Equal(new ManagedReplayProvenance(item.ManagedSendId.Value, 0), row.ManagedReplay);

            ReplayExchange exchange = exchanges[item.Id];
            var surfaces = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["the request that reached the origin"] = Assert.Single(origin.Arrivals).Text,
                ["the replay's record of the send"] =
                    item + "\n" + Encoding.Latin1.GetString(exchange.Request.ToBytes()) + "\n" +
                    Encoding.Latin1.GetString(exchange.Response.ToBytes()),
                ["the capture's rows"] = RowsText(rows),
                ["a SAZ archive of the rows"] = SazText(rows, sanitized: false),
                ["a sanitized SAZ archive of the rows"] = SazText(rows, sanitized: true),
                ["the agent's projection of the rows"] = await ProjectionTextAsync(rows),
                ["the capture's warnings"] = string.Join("\n", capture.Warnings),
                ["the logs"] = LogsText(),
            };

            // Each surface holds what the send carried, so a token there would have been found.
            Assert.Contains("gate body", surfaces["the request that reached the origin"], StringComparison.Ordinal);
            Assert.Contains("X-Gate: header", surfaces["the replay's record of the send"], StringComparison.Ordinal);
            Assert.Contains("gate body", surfaces["the capture's rows"], StringComparison.Ordinal);
            Assert.Contains("/token-check", surfaces["a SAZ archive of the rows"], StringComparison.Ordinal);
            Assert.Contains(
                row.ManagedReplay.Value.ToStoredValue(), surfaces["the agent's projection of the rows"], StringComparison.Ordinal);
            string[] reached = surfaces
                .Where(surface => surface.Value.Contains(token, StringComparison.Ordinal))
                .Select(surface => surface.Key)
                .ToArray();
            Assert.Empty(reached);
        }

        // As a CLI does, up to the frame that ends the response; returns that frame's type.
        private static async Task<byte> ReadToTheEndFrameAsync(Stream data)
        {
            using var deadline = new CancellationTokenSource(GateCapture.Wait);
            byte[] header = new byte[ManagedReplayPipeProtocol.FrameHeaderBytes];
            byte[] payload = new byte[ManagedReplayPipeProtocol.MaximumDataBytes];
            while (true)
            {
                await data.ReadExactlyAsync(header, deadline.Token);
                int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1));
                await data.ReadExactlyAsync(payload.AsMemory(0, length), deadline.Token);
                if (header[0] is not (ManagedReplayPipeProtocol.DataFrame or ManagedReplayPipeProtocol.OutcomeFrame))
                {
                    return header[0];
                }
            }
        }

        // Every stored text field of ROWS, with what their Base64 bodies encode.
        private static string RowsText(IEnumerable<IDataRecord> rows)
        {
            IField[] texts = WebProxyCaptureSchema.Fields.Where(candidate => candidate.ValueType == typeof(string)).ToArray();
            var text = new StringBuilder();
            foreach (IDataRecord row in rows)
            {
                foreach (IField field in texts)
                {
                    text.Append(Searchable(row.Str(field.Name))).Append('\n');
                }
            }

            return text.ToString();
        }

        private static string SazText(IEnumerable<IDataRecord> rows, bool sanitized)
        {
            string folder = Path.Join(
                AppContext.BaseDirectory, "HeadlessTestArtifacts", "ManagedReplayGate-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                string path = Path.Join(folder, "run.saz");
                SazArchive.Write(path, rows.Select(row => new ProxyConnectionModel(row)), sanitized);
                return string.Concat(ProcessCaptures.Entries(path)
                    .Select(entry => entry.Key + "\n" + Encoding.Latin1.GetString(entry.Value) + "\n"));
            }
            finally
            {
                TestFolderCleanup.Delete(folder);
            }
        }

        private static async Task<string> ProjectionTextAsync(IEnumerable<IDataRecord> rows)
        {
            await using var runtime = new AgentRuntime();
            var projection = new AgentCaptureProjection(new AgentDataPolicy(runtime), 1024 * 1024);
            QuerySchemaColumn[] columns = WebProxyCaptureSchema.Fields
                .Select((field, index) => new QuerySchemaColumn(
                    index, field.Name, field.ValueType == typeof(string) ? "TEXT" : "INTEGER", true, false, false))
                .ToArray();
            var table = new QueryTable(WebServiceCaptureMethod.TableName, "table", columns);
            var text = new StringBuilder();
            foreach (IDataRecord row in rows)
            {
                Dictionary<string, object> stored = SazArchive.Values(new ProxyConnectionModel(row));
                object[] values = WebProxyCaptureSchema.Fields.Select(field => stored[field.Name]).ToArray();
                foreach (object value in projection.Project(table, values, CancellationToken.None))
                {
                    text.Append(Searchable(value)).Append('\n');
                }
            }

            return text.ToString();
        }

        // The log of the capture proxy's last run, which its stop closed, and the application's log as far as it was written.
        private static string LogsText()
        {
            string logs = Path.Join(PublicUtilities.StorageDirectoryPath, "Logs");
            string proxyLog = Path.Join(logs, "live-capture-wspe.log");
            Assert.True(File.Exists(proxyLog), proxyLog);
            var text = new StringBuilder();
            foreach (string path in new[] { proxyLog, Path.Join(logs, "application.log") }.Where(File.Exists))
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(file);
                text.Append(reader.ReadToEnd()).Append('\n');
            }

            return text.ToString();
        }

        // VALUE as text, followed by what it encodes when it is Base64, as stored bodies are.
        private static string Searchable(object value)
        {
            if (value is byte[] bytes)
            {
                return Encoding.Latin1.GetString(bytes);
            }

            string text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
            byte[] decoded = new byte[text.Length];
            return Convert.TryFromBase64String(text, decoded, out int length)
                ? text + "\n" + Encoding.Latin1.GetString(decoded, 0, length)
                : text;
        }
    }
}
