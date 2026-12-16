// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using XMAT.AgentConnection;
using XMAT.Logic.Replay;
using XMAT.Operations;
using XMAT.Operations.Replay;
using XMAT.Scripting;
using XMAT.Tests.Fixtures;
using XMAT.Tests.Proxy;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Replay
{
    // Shared gate helpers: 127.0.0.1-only captures with an in-memory origin, managed runs and sends, and their waits.
    internal static class GateCapture
    {
        internal static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

        // A capture script compiles in process, which a slow runner with coverage takes long to do the first time.
        private static readonly TimeSpan CompileBudget = TimeSpan.FromMinutes(2);

        // The synthetic origin that every draft names; the capture's upstream answers for it in memory.
        internal const string OriginUrl = "http://127.0.0.1:9";

        // As XMAT starts a local test capture that never pauses, so it binds 127.0.0.1 only; UPSTREAM makes its handlers.
        internal static async Task<LiveProxyCapture> StartAsync(X509Certificate2 certificate, Func<HttpMessageHandler> upstream)
        {
            LiveProxyCapture capture = LiveProxyCapture.Create(certificate, upstream);
            try
            {
                capture.Controller.ApplyBreakpointConfiguration(
                    new BreakpointConfiguration(LocalTestCapture: true, PauseEnabled: false, Target: null));
                await capture.Controller.StartProxyAsync(false);
                return capture;
            }
            catch
            {
                await capture.DisposeAsync();
                throw;
            }
        }

        internal static RequestReplayDraft Draft(string path) => new() { Url = OriginUrl + path };

        internal static ManagedReplayHop Hop() => new("GET", new Uri(OriginUrl + "/"), Guid.NewGuid(), 0);

        // With the consent that a managed route needs.
        internal static ReplayRequest Managed(
            RequestReplayDraft draft, ManagedReplayRouteLease lease, bool allowUnsafeMethods = false, IReplayExchangeSink sink = null) =>
            Managed(ReplaySource.FromDraft(draft), lease, new ReplayOptions(AllowUnsafeMethods: allowUnsafeMethods), sink);

        internal static ReplayRequest Managed(
            ReplaySource source, ManagedReplayRouteLease lease, ReplayOptions options, IReplayExchangeSink sink = null)
        {
            Assert.NotNull(lease);
            return new ReplayRequest(
                source,
                options with { AllowManagedProxy = true, Transport = new ReplayTransportOptions(ManagedRoute: lease) },
                Sink: sink);
        }

        internal static async Task<ReplayItemResult> SendAsync(
            ReplayOperation operation, ManagedReplayRouteLease lease, RequestReplayDraft draft)
        {
            OperationResult<ReplayResult> run = await operation
                .ExecuteAsync(Managed(draft, lease), OperationContext.None, CancellationToken.None)
                .WaitAsync(Wait);
            Assert.True(run.Succeeded, run.Diagnostics.FirstOrDefault()?.Code);
            return Assert.Single(run.Value.Items);
        }

        // As the run makes it after its checks: the hop's connection opens only now, whatever happened to the route.
        internal static async Task<ReplayExchange> SendAdmittedAsync(ManagedReplayRouteLease lease, RequestReplayDraft draft)
        {
            using var sender = new ReplaySender(new ReplaySenderSetup(ManagedRoute: lease));
            return await sender.SendAsync(draft, ReplaySendOptions.Default, CancellationToken.None).WaitAsync(Wait);
        }

        // It runs on every request before the capture records it.
        internal static async Task EnableRequestScriptAsync(LiveProxyCapture capture, string script)
        {
            ScriptModel model = capture.Controller.Scripts[WebServiceCaptureScriptableEventType.WebRequest];
            model.Script = script;
            Assert.Equal(
                ScriptActivationResult.Enabled,
                await model.EnableScriptAsync<WebServiceCaptureScriptParams>().WaitAsync(CompileBudget));
        }

        // As the capture tab does: stop, queue the new port and apply it, which starts a new run there.
        internal static async Task<int> ChangePortAsync(LiveProxyCapture capture)
        {
            await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
            int port;
            do
            {
                port = ProxyTestHarness.GetAvailableProxyPort();
            }
            while (port == capture.Controller.Port);

            await capture.Controller.QueuePortChangeAsync((ushort)port, () => Task.CompletedTask).WaitAsync(Wait);
            await capture.Controller.ApplyPortChangeAsync("127.0.0.1", () => { }, manualUpdateConfirmed: true)
                .WaitAsync(LiveProxyCapture.StopBudget);
            Assert.True(capture.Controller.IsRunning);
            Assert.Equal(port, (int)capture.Controller.Port);
            return port;
        }

        // A recorded GET PATH on the origin, with HEADER if given and a RESPONSE of STATUS, as the GUI selects rows.
        internal static ProxyConnectionModel Captured(
            long number,
            string path,
            string header = null,
            string status = "200",
            string response = "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n")
        {
            string head = $"GET {path} HTTP/1.1\r\nHost: 127.0.0.1:9\r\n" + (header == null ? string.Empty : header + "\r\n");
            return new ProxyConnectionModel(
                number, status, DateTime.UtcNow, TimeSpan.Zero, "http", "127.0.0.1:9", "GET", path, head, [], response, [],
                "127.0.0.1");
        }

        internal static async Task<string> ExchangeRawAsync(ManagedReplayStream stream, string request)
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(request)).AsTask().WaitAsync(Wait);
            return Encoding.ASCII.GetString(await ReadToEndAsync(stream));
        }

        internal static async Task<byte[]> ReadToEndAsync(Stream stream)
        {
            using var content = new MemoryStream();
            byte[] buffer = new byte[16 * 1024];
            for (int read; (read = await stream.ReadAsync(buffer).AsTask().WaitAsync(Wait)) > 0;)
            {
                content.Write(buffer, 0, read);
            }

            return content.ToArray();
        }

        internal static async Task UntilAsync(Func<bool> condition)
        {
            using var deadline = new CancellationTokenSource(Wait);
            while (!condition())
            {
                await Task.Delay(10, deadline.Token);
            }
        }
    }

    // Every handler that the capture makes records each request that reaches it, then ANSWER answers it, in memory.
    internal sealed class GateOrigin
    {
        internal const string MarkerHeader = "X-Marker";

        private readonly Func<GateArrival, CancellationToken, Task<HttpResponseMessage>> _answer;
        private readonly ConcurrentQueue<GateArrival> _arrivals = new();
        private int _requests;

        internal GateOrigin(Func<GateArrival, CancellationToken, Task<HttpResponseMessage>> answer) => _answer = answer;

        internal int Requests => Volatile.Read(ref _requests);

        internal IReadOnlyCollection<GateArrival> Arrivals => _arrivals;

        internal static GateOrigin Answering(string body = "managed") =>
            new((_, _) => Task.FromResult(Response(HttpStatusCode.OK, body)));

        // Holds every request until its send is cancelled.
        internal static GateOrigin Holding() =>
            new(async (_, cancellationToken) =>
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return Response(HttpStatusCode.OK, string.Empty);
            });

        // Holds each request until COUNT requests are held together, then answers each with the marker that it carried.
        internal static GateOrigin EchoingMarkersTogether(int count)
        {
            var together = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int arrived = 0;
            return new GateOrigin(async (arrival, cancellationToken) =>
            {
                if (Interlocked.Increment(ref arrived) >= count)
                {
                    together.TrySetResult();
                }

                await together.Task.WaitAsync(cancellationToken);
                return Response(HttpStatusCode.OK, arrival.Headers[MarkerHeader]);
            });
        }

        internal static HttpResponseMessage Response(HttpStatusCode status, string body, string reason = null)
        {
            var response = new HttpResponseMessage(status)
            {
                Version = HttpVersion.Version11,
                Content = new ByteArrayContent(Encoding.ASCII.GetBytes(body)),
            };
            if (reason != null)
            {
                response.ReasonPhrase = reason;
            }

            return response;
        }

        internal HttpMessageHandler Handler() => new Server(this);

        private sealed class Server(GateOrigin origin) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                GateArrival arrival = await GateArrival.ReadAsync(request, cancellationToken);
                origin._arrivals.Enqueue(arrival);
                Interlocked.Increment(ref origin._requests);
                return await origin._answer(arrival, cancellationToken);
            }
        }
    }

    internal sealed record GateArrival(string Method, Uri Url, IReadOnlyDictionary<string, string> Headers, byte[] Body)
    {
        internal string Text =>
            $"{Method} {Url}\r\n" +
            string.Concat(Headers.Select(header => $"{header.Key}: {header.Value}\r\n")) +
            "\r\n" +
            Encoding.Latin1.GetString(Body);

        internal static async Task<GateArrival> ReadAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in request.Headers.NonValidated)
            {
                headers[header.Key] = string.Join(", ", header.Value);
            }

            byte[] body = Array.Empty<byte>();
            if (request.Content != null)
            {
                foreach (var header in request.Content.Headers.NonValidated)
                {
                    headers[header.Key] = string.Join(", ", header.Value);
                }

                body = await request.Content.ReadAsByteArrayAsync(cancellationToken);
            }

            return new GateArrival(request.Method.Method, request.RequestUri, headers, body);
        }
    }

    // Direct senders, which a managed run must never make, and its own transport's; a direct one answers in memory.
    internal sealed class GateSenders
    {
        private int _direct;
        private int _own;

        internal int Direct => Volatile.Read(ref _direct);

        internal int Own => Volatile.Read(ref _own);

        internal ReplayOperation Operation() => new()
        {
            SenderFactory = () =>
            {
                Interlocked.Increment(ref _direct);
                return new ReplaySender(new HttpMessageInvoker(GateOrigin.Answering().Handler()), ownsInvoker: true);
            },
            OwnSenderFactory = setup =>
            {
                Interlocked.Increment(ref _own);
                return new ReplaySender(setup);
            },
        };
    }

    internal sealed class GateExchanges : IReplayExchangeSink
    {
        private readonly ConcurrentDictionary<int, ReplayExchange> _exchanges = new();

        internal ReplayExchange this[int id] => _exchanges[id];

        public void Add(ReplayItemResult result, ReplayExchange exchange) => _exchanges[result.Id] = exchange;
    }

    // Stands in for another program taking a port the capture gave up; it counts connections and bytes and closes each.
    internal sealed class ReplacementListener : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _stopping = new();
        private readonly Task _accepting;
        private int _connections;
        private long _bytes;

        // PORT 0 takes any free port.
        internal ReplacementListener(int port)
        {
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _accepting = AcceptAsync();
        }

        internal int Port { get; }

        internal int Connections => Volatile.Read(ref _connections);

        internal long Bytes => Interlocked.Read(ref _bytes);

        public async ValueTask DisposeAsync()
        {
            _stopping.Cancel();
            _listener.Stop();
            await _accepting.WaitAsync(GateCapture.Wait);
            _stopping.Dispose();
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    using TcpClient client = await _listener.AcceptTcpClientAsync(_stopping.Token);
                    Interlocked.Increment(ref _connections);
                    using var reading = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
                    reading.CancelAfter(TimeSpan.FromSeconds(1));
                    try
                    {
                        byte[] buffer = new byte[16 * 1024];
                        int read = await client.GetStream().ReadAsync(buffer, reading.Token);
                        Interlocked.Add(ref _bytes, read);
                    }
                    catch (Exception exception) when (exception is OperationCanceledException or IOException)
                    {
                        // The connection brought nothing in time, or ended.
                    }
                }
            }
            catch (Exception exception) when (
                exception is OperationCanceledException or SocketException or InvalidOperationException)
            {
                // The listener stopped. Accepting then fails with an InvalidOperationException, an ObjectDisposedException
                // being one.
            }
        }
    }

    // Serves this process's routes over real local pipes from its own instance directory: a capture's or a test's.
    internal sealed class GateBroker : IAsyncDisposable
    {
        // A request on a test route's hop.
        internal const string Request = "GET http://127.0.0.1:8081/ HTTP/1.1\r\nHost: 127.0.0.1:8081\r\n\r\n";

        private readonly string _folder = Path.Join(
            AppContext.BaseDirectory, "HeadlessTestArtifacts", "ManagedReplayGate-" + Guid.NewGuid().ToString("N"));

        private GateBroker(
            Func<Task<ManagedReplayRouteDescriptor[]>> list,
            Func<Guid, Task<ManagedReplayRouteLease>> acquire,
            TimeSpan? drainTimeout,
            TimeProvider relayClock = null)
        {
            using var process = Process.GetCurrentProcess();
            Instances = new AgentInstanceDirectory(process.MainModule.FileName, Path.Join(_folder, "instances"));
            Instances.Publish(AgentInstanceRecord.ForCurrentProcess(InstanceId, "desktop", "ready", true));
            TimeProvider clock = relayClock ?? TimeProvider.System;
            Server = drainTimeout is TimeSpan drain
                ? new ManagedReplayRouteBroker(InstanceId, list, acquire) { DrainTimeout = drain, RelayClock = clock }
                : new ManagedReplayRouteBroker(InstanceId, list, acquire) { RelayClock = clock };
            Server.Start();
        }

        internal Guid InstanceId { get; } = Guid.NewGuid();

        internal AgentInstanceDirectory Instances { get; }

        internal ManagedReplayRouteBroker Server { get; }

        internal static GateBroker ForCapture(WebServiceDeviceCaptureController controller) =>
            new(
                () => Task.FromResult(controller.TryGetManagedReplayRoute(out ManagedReplayRouteDescriptor route)
                    ? new[] { route }
                    : Array.Empty<ManagedReplayRouteDescriptor>()),
                captureId =>
                {
                    ManagedReplayRouteLease lease = controller.AcquireManagedReplayRoute();
                    if (lease != null && lease.CaptureId != captureId)
                    {
                        lease.Dispose();
                        lease = null;
                    }

                    return Task.FromResult(lease);
                },
                drainTimeout: null);

        // DRAINTIMEOUT and RELAYCLOCK, when given, are the broker's.
        internal static GateBroker ForRoute(
            ManagedReplayRouteState route, TimeSpan? drainTimeout = null, TimeProvider relayClock = null) =>
            new(
                () => Task.FromResult(route.IsCurrent
                    ? new[]
                    {
                        new ManagedReplayRouteDescriptor(
                            route.CaptureId, route.RunId, route.Proxy.ToString(), route.ListenAddress.ToString()),
                    }
                    : Array.Empty<ManagedReplayRouteDescriptor>()),
                captureId => Task.FromResult(captureId == route.CaptureId && route.IsCurrent ? route.Acquire() : null),
                drainTimeout,
                relayClock);

        internal static ManagedReplayRouteState Route(ManagedReplayOpener opener)
        {
            Assert.True(ReplayProxy.TryParse("http://127.0.0.1:8080", out ReplayProxy proxy));
            return new ManagedReplayRouteState(Guid.NewGuid(), Guid.NewGuid(), proxy, opener);
        }

        internal static ManagedReplayStreamRequest StreamRequest(ManagedReplayRouteState route, string token) =>
            new(
                ManagedReplayPipeProtocol.Version, ManagedReplayPipeProtocol.StreamOperation, route.CaptureId, route.RunId,
                token, "GET", "http://127.0.0.1:8081/", Guid.NewGuid(), 0);

        internal Task<ManagedReplayRouteSession> AcquireSessionAsync(Guid captureId) =>
            ManagedReplayRouteClient.AcquireAsync(Instances, captureId, CancellationToken.None).WaitAsync(GateCapture.Wait);

        // The pipe stays the caller's, and the answer carries the granted token.
        internal async Task<(NamedPipeClientStream Control, ManagedReplayPipeResponse Route)> AcquireOnPipeAsync(
            Guid captureId)
        {
            NamedPipeClientStream control = await ConnectAsync(ManagedReplayPipeProtocol.PipeName(InstanceId));
            try
            {
                ManagedReplayPipeResponse route = await ManagedReplayRouteClient.ExchangeAsync(
                    control,
                    new ManagedReplayPipeRequest(
                        ManagedReplayPipeProtocol.Version, ManagedReplayPipeProtocol.AcquireOperation, captureId),
                    GateCapture.Wait,
                    CancellationToken.None);
                Assert.Equal("route", route.Type);
                return (control, route);
            }
            catch
            {
                control.Dispose();
                throw;
            }
        }

        // Made as ManagedReplayRouteClient.AcquireAsync makes it, with the token that the broker granted.
        internal async Task<(ManagedReplayRouteSession Session, string Token)> AcquireSessionAndTokenAsync(
            Guid captureId, Guid runId)
        {
            (NamedPipeClientStream control, ManagedReplayPipeResponse route) = await AcquireOnPipeAsync(captureId);
            try
            {
                ManagedReplayRouteClient.ReadRoute(
                    route, captureId, runId, out ReplayProxy proxy, out IPAddress listen, out string token);
                var session = new ManagedReplayRouteSession(
                    control,
                    InstanceId,
                    captureId,
                    runId,
                    proxy,
                    listen,
                    token,
                    async cancellationToken => await ConnectAsync(
                        ManagedReplayPipeProtocol.DataPipeName(InstanceId), cancellationToken));
                return (session, token);
            }
            catch
            {
                control.Dispose();
                throw;
            }
        }

        internal Task<NamedPipeClientStream> OpenDataAsync() =>
            ConnectAsync(ManagedReplayPipeProtocol.DataPipeName(InstanceId));

        internal static async Task<ManagedReplayPipeResponse> ExchangeAsync<T>(Stream pipe, T request)
        {
            using var deadline = new CancellationTokenSource(GateCapture.Wait);
            await ManagedReplayPipeProtocol.WriteAsync(pipe, request, deadline.Token);
            return await ManagedReplayPipeProtocol.ReadAsync<ManagedReplayPipeResponse>(pipe, deadline.Token);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await Server.DisposeAsync().AsTask().WaitAsync(GateCapture.Wait);
            }
            finally
            {
                TestFolderCleanup.Delete(_folder);
            }
        }

        private static async Task<NamedPipeClientStream> ConnectAsync(
            string pipeName, CancellationToken cancellationToken = default)
        {
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(GateCapture.Wait);
                await pipe.ConnectAsync(deadline.Token);
                return pipe;
            }
            catch
            {
                pipe.Dispose();
                throw;
            }
        }
    }

    // The capture's side of one managed connection: takes the request, answers with Next's bytes, and records its first
    // read, its abort by the route's end, and its disposal.
    internal abstract class GateStream : ManagedReplayStream
    {
        private readonly TaskCompletionSource _firstRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Set once the request's first bytes arrived, or the connection was aborted: reads wait for it.
        private readonly TaskCompletionSource _readable = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _aborted;

        internal Task FirstRead => _firstRead.Task;

        internal Task Disposed => _disposed.Task;

        internal bool Aborted => Volatile.Read(ref _aborted) != 0;

        internal override ManagedReplayRefusal? Refusal => null;

        internal override bool IsClosed => Aborted || _disposed.Task.IsCompleted;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        internal override void Abort()
        {
            Volatile.Write(ref _aborted, 1);
            _readable.TrySetResult();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        // As a capture's connection: it answers once it has the request, and once aborted, every read fails.
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await _readable.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (Aborted)
            {
                throw new IOException("The managed replay connection was aborted.");
            }

            int read = Next(buffer.Span);
            _firstRead.TrySetResult();
            return read;
        }

        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Aborted)
            {
                return ValueTask.FromException(new IOException("The managed replay connection was aborted."));
            }

            if (!buffer.IsEmpty)
            {
                _readable.TrySetResult();
            }

            return ValueTask.CompletedTask;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        // The response's next bytes, into BUFFER; 0 at its end.
        protected abstract int Next(Span<byte> buffer);

        protected override void Dispose(bool disposing)
        {
            _disposed.TrySetResult();
            base.Dispose(disposing);
        }
    }

    // A response that never ends: each read fills the reader's buffer at once.
    internal sealed class FloodStream : GateStream
    {
        protected override int Next(Span<byte> buffer)
        {
            buffer.Fill((byte)'f');
            return buffer.Length;
        }
    }

    internal sealed class AnsweringStream(byte[] response) : GateStream
    {
        private int _offset;

        protected override int Next(Span<byte> buffer)
        {
            int count = Math.Min(buffer.Length, response.Length - _offset);
            response.AsSpan(_offset, count).CopyTo(buffer);
            _offset += count;
            return count;
        }
    }
}
