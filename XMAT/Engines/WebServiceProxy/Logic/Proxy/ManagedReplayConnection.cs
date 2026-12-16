// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http.Features;
using XMAT.DataAbstractionLayer;
using XMAT.Operations.Processes;
using XMAT.Operations.Replay;

namespace XMAT.WebServiceCapture.Proxy
{
    // Refusal is out-of-band because an HTTP response can be imitated by policy or origin.
    internal enum ManagedReplayRefusal
    {
        Unsupported = 1,

        OutOfScope = 2,

        Changed = 3,

        Loop = 4,

        Rejected = 5,
    }

    internal static class ManagedReplayRefusals
    {
        internal static string ToCode(ManagedReplayRefusal refusal) =>
            refusal switch
            {
                ManagedReplayRefusal.Unsupported => "unsupported",
                ManagedReplayRefusal.OutOfScope => "scope",
                ManagedReplayRefusal.Changed => "changed",
                ManagedReplayRefusal.Loop => "loop",
                ManagedReplayRefusal.Rejected => "rejected",
                _ => throw new ArgumentOutOfRangeException(nameof(refusal)),
            };

        internal static bool TryParse(string code, out ManagedReplayRefusal refusal)
        {
            foreach (ManagedReplayRefusal candidate in Enum.GetValues<ManagedReplayRefusal>())
            {
                if (string.Equals(ToCode(candidate), code, StringComparison.Ordinal))
                {
                    refusal = candidate;
                    return true;
                }
            }

            refusal = default;
            return false;
        }
    }

    // Approved method, origin, Host, and recorded identity for one send hop.
    internal sealed class ManagedReplayHop
    {
        private const string TokenSymbols = "!#$%&'*+-.^_`|~";

        private readonly string _host;

        internal ManagedReplayHop(string method, Uri url, Guid sendId, int hop)
        {
            ArgumentNullException.ThrowIfNull(method);
            ArgumentNullException.ThrowIfNull(url);
            if (method.Length == 0 ||
                !method.All(character => char.IsAsciiLetterOrDigit(character) || TokenSymbols.Contains(character)) ||
                string.Equals(method, "CONNECT", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("A managed replay hop needs a request method other than CONNECT.", nameof(method));
            }

            if (!IsManagedScope(url) || !HostAuthority.TryNormalizeHost(url.IdnHost, out _host))
            {
                throw new ArgumentException(
                    "A managed replay hop must target an HTTP origin named by a loopback IP address.", nameof(url));
            }

            if (sendId == Guid.Empty)
            {
                throw new ArgumentException("A managed replay hop needs a send identity.", nameof(sendId));
            }

            ArgumentOutOfRangeException.ThrowIfNegative(hop);
            Method = method;
            Origin = new Uri(url.GetLeftPart(UriPartial.Authority), UriKind.Absolute);
            Authority = ReplayAuthority.Ascii(url);
            SendId = sendId;
            Hop = hop;
        }

        internal string Method { get; }

        internal Uri Origin { get; }

        internal string Authority { get; }

        internal Guid SendId { get; }

        internal int Hop { get; }

        internal ManagedReplayProvenance Provenance => new(SendId, Hop);

        // Scope is literal loopback HTTP only; names, zones, user info, and mapped forms are excluded.
        internal static bool IsManagedScope(Uri url)
        {
            if (url is not { IsAbsoluteUri: true } ||
                !string.Equals(url.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal) ||
                url.UserInfo.Length != 0 ||
                url.HostNameType is not (UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
                url.Port is < 1 or > IPEndPoint.MaxPort)
            {
                return false;
            }

            string host;
            try
            {
                host = url.IdnHost;
            }
            catch (Exception ex) when (ex is UriFormatException or ArgumentException or InvalidOperationException)
            {
                return false;
            }

            return !host.Contains('%') &&
                IPAddress.TryParse(host, out IPAddress address) &&
                !address.IsIPv4MappedToIPv6 &&
                IPAddress.IsLoopback(address);
        }

        // Returns the first mismatch from the approved hop.
        internal ManagedReplayRefusal? Check(string method, Uri url, string authority)
        {
            if (!IsManagedScope(url))
            {
                return ManagedReplayRefusal.OutOfScope;
            }

            return string.Equals(method, Method, StringComparison.Ordinal) &&
                ReplayAuthority.SameOrigin(url, Origin) &&
                NamesOrigin(authority)
                    ? null
                    : ManagedReplayRefusal.Changed;
        }

        private bool NamesOrigin(string authority) =>
            HostAuthority.TryParse(authority, out string host, out int? port) &&
            HostAuthority.TryNormalizeHost(host, out string canonical) &&
            string.Equals(canonical, _host, StringComparison.OrdinalIgnoreCase) &&
            (port ?? 80) == Origin.Port;
    }

    // Verdict is single-assignment before refusal bytes.
    // Abort seals it before pipeline shutdown can race a later verdict.
    internal sealed class ManagedReplayOutcome
    {
        private const int Sealed = -1;

        private int _refusal;

        internal ManagedReplayRefusal? Refusal =>
            Volatile.Read(ref _refusal) is int value and > 0 ? (ManagedReplayRefusal)value : null;

        internal bool TryRefuse(ManagedReplayRefusal refusal) =>
            Interlocked.CompareExchange(ref _refusal, (int)refusal, 0) == 0;

        // Seal preserves an existing verdict and rejects later ones.
        internal void Seal() => Interlocked.CompareExchange(ref _refusal, Sealed, 0);
    }

    // In-process marker binding a connection to its run, hop, process, and verdict.
    internal sealed record ManagedReplayConnectionFeature(
        Guid RunId,
        ManagedReplayHop Hop,
        ClientProcessInfo Client,
        ManagedReplayOutcome Outcome);

    // Replay-side bytes and verdict for one HTTP/1.1 exchange.
    internal abstract class ManagedReplayStream : Stream
    {
        internal abstract ManagedReplayRefusal? Refusal { get; }

        internal abstract bool IsClosed { get; }

        // Abort fails pending and later I/O and never throws.
        internal abstract void Abort();
    }

    // Process attribution is Local only when ID and verified start time still match.
    internal static class ManagedReplayClients
    {
        private static readonly Lazy<ClientProcessInfo> CurrentProcess = new(() =>
        {
            ProcessIdentity self = ProcessIdentity.Current;
            return Resolve(
                new WindowsProcessIdentityProvider(),
                self.ProcessId,
                DateTimeOffset.FromFileTime(self.CreationTime).ToUniversalTime());
        });

        internal static ClientProcessInfo Unresolved { get; } =
            new(string.Empty, 0, null, ClientProcessStatus.Unresolved);

        internal static ClientProcessInfo Current => CurrentProcess.Value;

        // Reused or unqueryable process IDs remain Unresolved.
        internal static ClientProcessInfo Resolve(IProcessIdentityProvider processes, int processId, DateTimeOffset started)
        {
            ArgumentNullException.ThrowIfNull(processes);
            ProcessIdentityData identity;
            try
            {
                if (processId <= 0 ||
                    processes.Query(processId, out identity) != ProcessIdentityQueryStatus.Found ||
                    identity == null ||
                    identity.ProcessId != processId ||
                    identity.StartTimeUtc != started)
                {
                    return Unresolved;
                }
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                return Unresolved;
            }

            ClientProcessInfo info = ClientProcessRecordCodec.FromValues(
                identity.Name,
                processId,
                identity.StartTimeUtc.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture),
                ClientProcessRecordCodec.StatusToken(ClientProcessStatus.Local));
            return info.Status == ClientProcessStatus.Local
                ? info
                : new ClientProcessInfo(string.Empty, processId, identity.StartTimeUtc, ClientProcessStatus.Local);
        }
    }

    // Kestrel-like in-memory connection through shaping and the normal proxy pipeline.
    internal sealed class ManagedReplayConnection : ConnectionContext
    {
        private static readonly PipeOptions BufferOptions = new(
            pauseWriterThreshold: 64 * 1024,
            resumeWriterThreshold: 32 * 1024,
            useSynchronizationContext: false);

        private static readonly ConnectionAbortedException ClientGone =
            new("The replay closed the managed connection.");

        private readonly ManagedReplayConnections _owner;
        private readonly Pipe _requests = new(BufferOptions);
        private readonly Pipe _responses = new(BufferOptions);
        private readonly CancellationTokenSource _closed = new();
        private readonly CancellationToken _closedToken;
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TimeSpan _clientCloseGrace;
        private int _aborted;
        private int _serverFinished;

        internal ManagedReplayConnection(
            ManagedReplayConnections owner,
            long id,
            ManagedReplayConnectionFeature feature,
            TimeSpan clientCloseGrace)
        {
            _owner = owner;
            _clientCloseGrace = clientCloseGrace;
            _closedToken = _closed.Token;
            ConnectionId = "managed-replay-" + id.ToString(CultureInfo.InvariantCulture);
            Feature = feature;
            Features.Set(feature);
            Transport = new DuplexPipe(_requests.Reader, _responses.Writer);
            Client = new ManagedReplayClientStream(this, _requests.Writer, _responses.Reader, feature.Outcome);

            _closedToken.UnsafeRegister(static state => ((ManagedReplayConnection)state).Abort(ClientGone), this);
        }

        internal ManagedReplayConnectionFeature Feature { get; }

        internal ManagedReplayClientStream Client { get; }

        internal Task Completion => _completion.Task;

        public override string ConnectionId { get; set; }

        public override IFeatureCollection Features { get; } = new FeatureCollection();

        public override IDictionary<object, object> Items { get; set; } = new Dictionary<object, object>();

        public override IDuplexPipe Transport { get; set; }

        public override CancellationToken ConnectionClosed => _closedToken;

        public override void Abort(ConnectionAbortedException abortReason)
        {
            if (Interlocked.Exchange(ref _aborted, 1) != 0)
            {
                return;
            }

            // Seal the verdict before aborting the replay end.
            Feature.Outcome.Seal();
            Client.Abort(abortReason ?? new ConnectionAbortedException());

            // ConnectionClosed callbacks run off the aborting thread, which may hold a lock.
            ThreadPool.UnsafeQueueUserWorkItem(static connection => connection.SignalClosed(), this, preferLocal: false);
        }

        internal void Start(ConnectionDelegate application) =>
            _ = Task.Run(() => RunAsync(application));

        // After client close, the grace period bounds an otherwise unread pipeline.
        internal void OnClientClosed()
        {
            if (Volatile.Read(ref _serverFinished) != 0)
            {
                return;
            }

            try
            {
                _closed.CancelAfter(_clientCloseGrace);
            }
            catch (ObjectDisposedException)
            {
                // The pipeline finished meanwhile; there is nothing left to bound.
            }
        }

        private async Task RunAsync(ConnectionDelegate application)
        {
            using (_closed)
            {
                try
                {
                    if (Volatile.Read(ref _aborted) == 0)
                    {
                        await application(this).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
                {
                    PublicUtilities.AppLog(LogLevel.ERROR, $"A managed replay connection failed: {ex}");
                }
                finally
                {
                    Interlocked.Exchange(ref _serverFinished, 1);
                    await _requests.Reader.CompleteAsync().ConfigureAwait(false);
                    await _responses.Writer.CompleteAsync().ConfigureAwait(false);
                    Client.OnServerFinished();
                    _owner.Remove(this);
                    _completion.TrySetResult();
                }
            }
        }

        private void SignalClosed()
        {
            try
            {
                _closed.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The pipeline already finished and released the signal; nothing is left to close.
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                PublicUtilities.AppLog(LogLevel.ERROR, $"A managed replay connection's close callback failed: {ex}");
            }
        }

        private sealed class DuplexPipe(PipeReader input, PipeWriter output) : IDuplexPipe
        {
            public PipeReader Input { get; } = input;

            public PipeWriter Output { get; } = output;
        }
    }

    // Replay-side stream; disposal ends the request and starts the pipeline grace period.
    internal sealed class ManagedReplayClientStream : ManagedReplayStream
    {
        private readonly ManagedReplayConnection _connection;
        private readonly PipeWriter _requests;
        private readonly PipeReader _responses;
        private readonly ManagedReplayOutcome _outcome;
        private readonly EndGate _readGate = new();
        private readonly EndGate _writeGate = new();
        private ConnectionAbortedException _abortReason;
        private int _disposed;
        private int _serverFinished;

        internal ManagedReplayClientStream(
            ManagedReplayConnection connection,
            PipeWriter requests,
            PipeReader responses,
            ManagedReplayOutcome outcome)
        {
            _connection = connection;
            _requests = requests;
            _responses = responses;
            _outcome = outcome;
        }

        internal override ManagedReplayRefusal? Refusal => _outcome.Refusal;

        internal override bool IsClosed =>
            Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _abortReason) != null;

        internal Task ServerCompletion => _connection.Completion;

        public override bool CanRead => true;

        public override bool CanWrite => true;

        public override bool CanSeek => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            cancellationToken.IsCancellationRequested ? Task.FromCanceled(cancellationToken) : Task.CompletedTask;

        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            return ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ValidateBufferArguments(buffer, offset, count);
            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_readGate.TryEnter())
            {
                throw Closed();
            }

            try
            {
                ReadResult result = await _responses.ReadAsync(cancellationToken).ConfigureAwait(false);
                if (result.IsCanceled)
                {
                    throw Closed();
                }

                ReadOnlySequence<byte> data = result.Buffer;
                if (buffer.IsEmpty || data.IsEmpty)
                {
                    // A zero-byte read waits for data without consuming it; at the end, every read returns 0.
                    _responses.AdvanceTo(data.Start);
                    return 0;
                }

                int count = (int)Math.Min(buffer.Length, data.Length);
                data.Slice(0, count).CopyTo(buffer.Span);
                _responses.AdvanceTo(data.GetPosition(count));
                return count;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (
                ex is not IOException and not ObjectDisposedException && !ExceptionUtilities.IsFatal(ex))
            {
                throw new IOException("The capture closed the managed replay connection.", ex);
            }
            finally
            {
                if (_readGate.Exit())
                {
                    await _responses.CompleteAsync().ConfigureAwait(false);
                }
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);
            WriteAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ValidateBufferArguments(buffer, offset, count);
            return WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override async ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (!_writeGate.TryEnter())
            {
                throw Closed();
            }

            try
            {
                FlushResult result = await _requests.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (result.IsCanceled)
                {
                    throw Closed();
                }

                if (result.IsCompleted)
                {
                    throw new IOException("The capture closed the managed replay connection.");
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (
                ex is not IOException and not ObjectDisposedException && !ExceptionUtilities.IsFatal(ex))
            {
                throw new IOException("The capture closed the managed replay connection.", ex);
            }
            finally
            {
                if (_writeGate.Exit())
                {
                    await _requests.CompleteAsync(Volatile.Read(ref _abortReason)).ConfigureAwait(false);
                }
            }
        }

        // Route end aborts both replay and capture pipeline.
        internal override void Abort() =>
            _connection.Abort(new ConnectionAbortedException("The managed replay route closed."));

        // Abort fails pending operations on both ends.
        internal void Abort(ConnectionAbortedException reason)
        {
            Interlocked.CompareExchange(ref _abortReason, reason, null);
            _requests.CancelPendingFlush();
            _responses.CancelPendingRead();
            if (_writeGate.Release())
            {
                CompleteRequests();
            }

            if (_readGate.Release())
            {
                _responses.Complete();
            }
        }

        // Pipeline return preserves the completed response until disposal.
        internal void OnServerFinished()
        {
            Interlocked.Exchange(ref _serverFinished, 1);
            if (Volatile.Read(ref _disposed) != 0 && _readGate.Release())
            {
                _responses.Complete();
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _requests.CancelPendingFlush();
                _responses.CancelPendingRead();
                if (_writeGate.Release())
                {
                    CompleteRequests();
                }

                // Keep the response end open until the pipeline's final write returns.
                if (Volatile.Read(ref _serverFinished) != 0 && _readGate.Release())
                {
                    _responses.Complete();
                }

                _connection.OnClientClosed();
            }

            base.Dispose(disposing);
        }

        private void CompleteRequests() => _requests.Complete(Volatile.Read(ref _abortReason));

        private Exception Closed() =>
            Volatile.Read(ref _disposed) != 0
                ? new ObjectDisposedException(GetType().FullName)
                : new IOException("The managed replay connection was aborted.", Volatile.Read(ref _abortReason));

        // Release defers completion to any operation currently using this pipe end.
        // Exit/Release returning true means that caller transitioned to Released and must complete the pipe end.
        private sealed class EndGate
        {
            private const int Busy = 1;
            private const int Releasing = 2;
            private const int Released = 4;

            private int _state;

            internal bool TryEnter()
            {
                while (true)
                {
                    int state = Volatile.Read(ref _state);
                    if ((state & (Releasing | Released)) != 0)
                    {
                        return false;
                    }

                    if ((state & Busy) != 0)
                    {
                        throw new InvalidOperationException("The managed replay stream does not allow concurrent reads or writes.");
                    }

                    if (Interlocked.CompareExchange(ref _state, state | Busy, state) == state)
                    {
                        return true;
                    }
                }
            }

            internal bool Exit()
            {
                while (true)
                {
                    int state = Volatile.Read(ref _state);
                    int next = (state & Releasing) != 0 ? Released : state & ~Busy;
                    if (Interlocked.CompareExchange(ref _state, next, state) == state)
                    {
                        return next == Released;
                    }
                }
            }

            internal bool Release()
            {
                while (true)
                {
                    int state = Volatile.Read(ref _state);
                    if ((state & (Releasing | Released)) != 0)
                    {
                        return false;
                    }

                    int next = (state & Busy) != 0 ? state | Releasing : Released;
                    if (Interlocked.CompareExchange(ref _state, next, state) == state)
                    {
                        return next == Released;
                    }
                }
            }
        }
    }

    // Run-bound registry; Stop closes admission, aborts connections, then drains pipelines before their services stop.
    internal sealed class ManagedReplayConnections
    {
        // The most managed replay connections that one capture serves at a time; more are refused, never queued.
        internal const int Capacity = 16;

        private static readonly ConnectionAbortedException Stopping = new("The capture is stopping.");

        private readonly object _gate = new();
        private readonly HashSet<ManagedReplayConnection> _active = new();
        private ConnectionDelegate _application;
        private Guid _runId;
        private CancellationToken _runStopping;
        private long _lastId;

        // Test seam.
        [TestSeam]
        internal TimeSpan ClientCloseGrace { get; set; } = TimeSpan.FromSeconds(2);

        internal int ActiveCount
        {
            get
            {
                lock (_gate)
                {
                    return _active.Count;
                }
            }
        }

        internal void Open(Guid runId, ConnectionDelegate application, CancellationToken runStopping)
        {
            ArgumentNullException.ThrowIfNull(application);
            lock (_gate)
            {
                if (_application != null || _active.Count != 0)
                {
                    throw new InvalidOperationException(
                        "Managed replay connections are already admitted, or a previous run's have not ended.");
                }

                _runId = runId;
                _runStopping = runStopping;
                _application = application;
            }
        }

        internal void Close()
        {
            lock (_gate)
            {
                _application = null;
            }
        }

        // Admission, capacity, and registration are atomic with Stop's drain.
        internal ManagedReplayClientStream Connect(Guid runId, ManagedReplayHop hop, ClientProcessInfo client)
        {
            ArgumentNullException.ThrowIfNull(hop);
            ArgumentNullException.ThrowIfNull(client);
            ManagedReplayConnection connection;
            ConnectionDelegate application;
            lock (_gate)
            {
                application = _application;
                if (application == null || runId != _runId || _runStopping.IsCancellationRequested)
                {
                    throw new ManagedReplayRouteException(ReplayOperation.ManagedRouteClosedCode);
                }

                if (_active.Count >= Capacity)
                {
                    throw new ManagedReplayRouteException(ReplayOperation.ManagedRouteBusyCode);
                }

                connection = new ManagedReplayConnection(
                    this,
                    ++_lastId,
                    new ManagedReplayConnectionFeature(runId, hop, client, new ManagedReplayOutcome()),
                    ClientCloseGrace);
                _active.Add(connection);
            }

            connection.Start(application);
            return connection.Client;
        }

        internal void Remove(ManagedReplayConnection connection)
        {
            lock (_gate)
            {
                _active.Remove(connection);
            }
        }

        // False means pipelines still run and may still use proxy services.
        internal async Task<bool> AbortAndDrainAsync(CancellationToken deadline)
        {
            ManagedReplayConnection[] connections;
            lock (_gate)
            {
                _application = null;
                connections = _active.ToArray();
            }

            foreach (ManagedReplayConnection connection in connections)
            {
                connection.Abort(Stopping);
            }

            try
            {
                await Task.WhenAll(connections.Select(connection => connection.Completion))
                    .WaitAsync(deadline)
                    .ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                return false;
            }
        }
    }

    // Hop checks surround ordinary capture policy without bypassing its vetoes.
    internal static class ManagedReplayPolicy
    {
        internal const string RefusedReason = "Managed Replay Refused";

        // Pre-policy refusal records no capture row.
        internal static ManagedReplayRefusal? CheckReceived(ManagedReplayHop hop, ClientRequest request)
        {
            if (IsUnsupported(request.Method, request.Version, request.Headers))
            {
                return ManagedReplayRefusal.Unsupported;
            }

            if (!Uri.TryCreate(request.Path, UriKind.Absolute, out Uri url) ||
                !TryGetHost(request.Headers.GetHeaderValuesAsList("Host"), out string authority) ||
                authority == null)
            {
                return ManagedReplayRefusal.Changed;
            }

            return hop.Check(request.Method, url, authority);
        }

        // Revalidate the policy-mutated request before any answer or forward.
        internal static ManagedReplayRefusal? CheckTarget(ManagedReplayHop hop, ClientRequest request, Uri target)
        {
            if (IsUnsupported(request.Method, request.Version, request.Headers))
            {
                return ManagedReplayRefusal.Unsupported;
            }

            return TryGetHost(request.Headers.GetHeaderValuesAsList("Host"), out string authority)
                ? hop.Check(request.Method, target, authority ?? ReplayAuthority.Ascii(target))
                : ManagedReplayRefusal.Changed;
        }

        internal static ManagedReplayRefusal? CheckOutbound(ManagedReplayHop hop, HttpRequestMessage message)
        {
            // Check after any breakpoint, immediately before the request is sent.
            HttpHeadersNonValidated headers = message.Headers.NonValidated;
            if (headers.Contains("Upgrade") ||
                (headers.TryGetValues("Connection", out HeaderStringValues connection) && HasToken(connection, "upgrade")))
            {
                return ManagedReplayRefusal.Unsupported;
            }

            string authority = null;
            if (headers.TryGetValues("Host", out HeaderStringValues hosts) &&
                !TryGetHost(hosts, out authority))
            {
                return ManagedReplayRefusal.Changed;
            }

            return hop.Check(
                message.Method.Method,
                message.RequestUri,
                authority ?? ReplayAuthority.Ascii(message.RequestUri));
        }

        private static bool IsUnsupported(string method, string version, HeaderCollection headers) =>
            string.Equals(method, "CONNECT", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(version, "HTTP/1.1", StringComparison.Ordinal) ||
            headers.Contains("Upgrade") ||
            HasToken(headers.GetHeaderValuesAsList("Connection"), "upgrade");

        private static bool TryGetHost(IEnumerable<string> values, out string authority)
        {
            authority = null;
            if (values == null)
            {
                return true;
            }

            using IEnumerator<string> value = values.GetEnumerator();
            if (!value.MoveNext())
            {
                return true;
            }

            authority = value.Current;
            return !value.MoveNext();
        }

        private static bool HasToken(IEnumerable<string> values, string token) =>
            values != null &&
            values.Any(value => value != null &&
                value.Split([',', ';']).Any(part => string.Equals(part.Trim(), token, StringComparison.OrdinalIgnoreCase)));
    }
}
