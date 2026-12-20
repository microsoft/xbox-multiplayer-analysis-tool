// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using XMAT.DataAbstractionLayer;
using XMAT.Operations.Captures;
using XMAT.Operations.Replay;

namespace XMAT.WebServiceCapture.Proxy
{
    // Revoked means observers disappeared while capture continued; Stopped/Cancelled identify the ending owner.
    internal enum BreakpointWaitStatus { Resumed, Aborted, TimedOut, Cancelled, QueueFull, Stopped, AbortedByPolicy, Revoked }
    internal enum BreakpointStage { Request, MockResponse, OriginResponse }

    internal static class BreakpointRejection
    {
        internal static (HttpStatusCode Status, string Reason, ResponseIntervention Intervention) From(BreakpointWaitStatus decision) =>
            decision switch
            {
                BreakpointWaitStatus.Aborted => (HttpStatusCode.Forbidden, "Breakpoint aborted", new(ResponseInterventionKind.BreakpointAborted)),
                BreakpointWaitStatus.TimedOut => (HttpStatusCode.GatewayTimeout, "Breakpoint expired", new(ResponseInterventionKind.BreakpointExpired)),
                BreakpointWaitStatus.QueueFull => (HttpStatusCode.ServiceUnavailable, "Breakpoint limit reached", new(ResponseInterventionKind.BreakpointLimit)),
                _ => throw new ArgumentOutOfRangeException(nameof(decision)),
            };
    }

    // Operator IDs are never exposed to read-only observers.
    // Ended completes after queue and byte reservations are released.
    internal sealed record BreakpointPause(
        Guid Id, int RequestNumber, int BodyBytes, BreakpointStage Stage, EgressProvenance Provenance,
        string Method, CaptureRowKey Row, long Started,
        Task<BreakpointWaitStatus> Ended)
    {
        internal long Revision { get; init; } = 1;
    }

    // Observer expiry uses the coordinator clock and rounds up to whole seconds.
    internal readonly record struct BreakpointPauseSummary(
        int RequestNumber, int BodyBytes, BreakpointStage Stage, EgressProvenance Provenance, int ExpiresInSeconds);

    // The pending pauses in the order they were admitted, read together with the version of the queue they belong to.
    internal sealed record BreakpointQueueSnapshot(long Version, IReadOnlyList<BreakpointPause> Pending);

    internal sealed class BreakpointFlight
    {
        private readonly object _gate = new();
        private bool _requestCompleted;
        private bool _responseCompleted;

        internal BreakpointFlight(BreakpointPlan plan, Uri target)
        {
            Plan = plan;
            Target = target;
        }

        internal BreakpointPlan Plan { get; }
        internal Uri Target { get; }
        internal bool RequestBeforeAutoResponder => Plan.RequestBeforeAutoResponder;

        internal bool HasForwardedResponse => Plan.Has(BreakpointCheckpointFlags.ForwardedResponse);

        internal bool TryPause(BreakpointStage stage, int? status)
        {
            lock (_gate)
            {
                if (stage == BreakpointStage.Request)
                {
                    if (_requestCompleted)
                    {
                        return false;
                    }
                    _requestCompleted = true;
                    return Plan.Has(BreakpointCheckpointFlags.Request);
                }
                if (_responseCompleted)
                {
                    return false;
                }
                _responseCompleted = true;
                BreakpointCheckpointFlags phase = stage switch
                {
                    BreakpointStage.MockResponse => BreakpointCheckpointFlags.MockResponse,
                    BreakpointStage.OriginResponse => BreakpointCheckpointFlags.ForwardedResponse,
                    _ => BreakpointCheckpointFlags.None,
                };
                return phase != BreakpointCheckpointFlags.None && Plan.Has(phase) && status.HasValue &&
                    Plan.MatchesStatus(status.Value);
            }
        }
    }

    internal sealed class BreakpointCoordinator : IAsyncDisposable
    {
        internal const int MaximumQueueCapacity = 50;
        internal const long MaximumRetainedBytes = 32L * 1024 * 1024;
        internal static readonly TimeSpan MaximumPauseDuration = TimeSpan.FromSeconds(30);

        private sealed class Entry(
            BreakpointPause pause,
            long sequence,
            TaskCompletionSource<BreakpointWaitStatus> ended,
            ClientRequest request,
            ServerResponse response,
            Uri target,
            long retainedBytes,
            bool requestBeforeAutoResponder,
            CancellationToken cancellation)
        {
            internal BreakpointPause Pause { get; } = pause;
            internal long Sequence { get; } = sequence;
            internal CancellationToken Cancellation { get; } = cancellation;
            internal ClientRequest Request { get; } = request;
            internal ServerResponse Response { get; } = response;
            internal Uri Target { get; } = target;
            internal long RetainedBytes { get; } = retainedBytes;
            internal bool RequestBeforeAutoResponder { get; } = requestBeforeAutoResponder;
            internal TaskCompletionSource<BreakpointWaitStatus> Decision { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal TaskCompletionSource<BreakpointWaitStatus> Ended { get; } = ended;
            internal bool Delivered { get; set; }
        }

        private readonly object _gate = new();
        private readonly Dictionary<Guid, Entry> _active = new();
        private readonly BreakpointPlan _plan;
        private readonly int _capacity;
        private readonly long _byteLimit;
        private readonly TimeSpan _maximumPause;
        private readonly TimeProvider _clock;
        private TaskCompletionSource _changed;
        private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _reserved;
        private long _version;
        private long _admitted;
        private bool _accepting = true;
        private bool _revoked;
        private bool _claimed;
        private CancellationToken _captureEnding;
        private CancellationTokenRegistration _captureEndingRegistration;

        internal BreakpointCoordinator(
            string exactUrl, int capacity = MaximumQueueCapacity, TimeSpan? maximumPause = null,
            long byteLimit = MaximumRetainedBytes, TimeProvider clock = null, BreakpointStage stage = BreakpointStage.Request)
            : this(BreakpointTarget.Create(exactUrl, stage, nameof(exactUrl)), capacity, maximumPause, byteLimit, clock)
        {
        }

        internal BreakpointCoordinator(
            BreakpointTarget target, int capacity = MaximumQueueCapacity, TimeSpan? maximumPause = null,
            long byteLimit = MaximumRetainedBytes, TimeProvider clock = null)
            : this(BreakpointPlan.Legacy(target), capacity, maximumPause, byteLimit, clock)
        {
        }

        internal BreakpointCoordinator(
            BreakpointPlan plan, int capacity = MaximumQueueCapacity, TimeSpan? maximumPause = null,
            long byteLimit = MaximumRetainedBytes, TimeProvider clock = null)
        {
            _plan = plan ?? throw new ArgumentNullException(nameof(plan));
            if (capacity is < 1 or > MaximumQueueCapacity)
                throw new ArgumentOutOfRangeException(nameof(capacity));
            if (byteLimit is < 1 or > MaximumRetainedBytes)
                throw new ArgumentOutOfRangeException(nameof(byteLimit));
            _maximumPause = maximumPause ?? MaximumPauseDuration;
            if (_maximumPause <= TimeSpan.Zero || _maximumPause > MaximumPauseDuration)
                throw new ArgumentOutOfRangeException(nameof(maximumPause));
            _capacity = capacity;
            _byteLimit = byteLimit;
            _clock = clock ?? TimeProvider.System;
        }

        internal BreakpointPlan Plan => _plan;
        internal BreakpointTarget Target => _plan.LegacyTarget;
        internal BreakpointStage Stage => Target?.Stage ??
            (_plan.Has(BreakpointCheckpointFlags.Request) ? BreakpointStage.Request :
             _plan.Has(BreakpointCheckpointFlags.MockResponse) ? BreakpointStage.MockResponse :
             BreakpointStage.OriginResponse);
        internal int Capacity => _capacity;
        internal long ByteLimit => _byteLimit;
        internal TimeSpan MaximumPause => _maximumPause;

        internal bool IsRevoked { get { lock (_gate) return _revoked; } }

        internal BreakpointFlight BeginFlight(string method, Uri uri) =>
            _plan.MatchesRequest(method, uri) ? new(_plan, uri) : null;

        internal bool Matches(string method, Uri uri, BreakpointStage stage = BreakpointStage.Request) =>
            Stage == stage && !string.Equals(method, "CONNECT", StringComparison.OrdinalIgnoreCase) &&
            _plan.MatchesRequest(method, uri);

        internal bool MatchesOriginResponse(HttpRequestMessage outbound)
        {
            Uri target = outbound.RequestUri;
            if (!Matches(outbound.Method.Method, target, BreakpointStage.OriginResponse))
                return false;
            return MatchesOutboundAuthority(outbound, target);
        }

        internal bool MatchesOriginResponse(BreakpointFlight flight, HttpRequestMessage outbound) =>
            flight?.HasForwardedResponse == true && MatchesOutboundAuthority(outbound, flight.Target);

        private static bool MatchesOutboundAuthority(HttpRequestMessage outbound, Uri target)
        {
            // Host overrides can select another application on the same loopback listener.
            if (!outbound.Headers.NonValidated.TryGetValues("Host", out var values))
                return true;
            if (values.Count != 1)
                return false;
            string authority = values.ToString();
            return !authority.AsSpan().ContainsAny(" \t\r\n") &&
                HostAuthority.TryParse(authority, out string host, out int? port) &&
                string.Equals(host, target.IdnHost, StringComparison.OrdinalIgnoreCase) &&
                (port.HasValue ? port.Value == target.Port : target.IsDefaultPort);
        }

        internal void ClaimForRun(IPAddress listenAddress, CancellationToken captureEnding)
        {
            if (listenAddress == null || !IPAddress.IsLoopback(listenAddress))
                throw new ArgumentException("Breakpoints require a loopback listener.", nameof(listenAddress));
            lock (_gate)
            {
                if (!_accepting || _claimed)
                    throw new InvalidOperationException("The breakpoint operator already belongs to a capture.");
                _captureEnding = captureEnding;
                _claimed = true;

                // An already-ended token runs here while this thread holds the gate.
                _captureEndingRegistration = captureEnding.UnsafeRegister(
                    static state => ((BreakpointCoordinator)state).CaptureEnded(), this);
            }
        }

        internal int ActiveCount { get { lock (_gate) return _active.Count; } }

        // Version changes cover every operator-visible queue transition.
        internal long Version { get { lock (_gate) return _version; } }

        internal IReadOnlyList<BreakpointPauseSummary> SnapshotPending()
        {
            lock (_gate)
            {
                List<Entry> pending = PendingInAdmissionOrder();
                var snapshot = new BreakpointPauseSummary[pending.Count];
                for (int index = 0; index < snapshot.Length; index++)
                {
                    BreakpointPause pause = pending[index].Pause;
                    snapshot[index] = new(pause.RequestNumber, pause.BodyBytes, pause.Stage, pause.Provenance,
                        (int)Math.Ceiling(Remaining(pause).TotalSeconds));
                }
                return Array.AsReadOnly(snapshot);
            }
        }

        internal BreakpointQueueSnapshot SnapshotForOperator()
        {
            lock (_gate)
            {
                List<Entry> pending = PendingInAdmissionOrder();
                var pauses = new BreakpointPause[pending.Count];
                for (int index = 0; index < pauses.Length; index++)
                    pauses[index] = pending[index].Pause;
                return new(_version, Array.AsReadOnly(pauses));
            }
        }

        internal TimeSpan Remaining(BreakpointPause pause)
        {
            ArgumentNullException.ThrowIfNull(pause);
            TimeSpan remaining = _maximumPause - _clock.GetElapsedTime(pause.Started);
            return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
        }

        internal async ValueTask<long> WaitForChangeAsync(long seen, CancellationToken cancellation)
        {
            while (true)
            {
                Task changed;
                lock (_gate)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (_version != seen) return _version;
                    changed = (_changed ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                }
                await changed.WaitAsync(cancellation).ConfigureAwait(false);
            }
        }

        // Charge the buffered message kept alive by the transport, even though no body or header is copied.
        internal Task<BreakpointWaitStatus> PauseAsync(ClientRequest request, Uri uri, CancellationToken cancellation,
            ServerResponse response = null)
            => PauseAsync(Stage, request, uri, response, LegacyProvenance(Stage), cancellation);

        internal Task<BreakpointWaitStatus> PauseAsync(
            BreakpointFlight flight,
            BreakpointStage stage,
            ClientRequest request,
            Uri uri,
            CancellationToken cancellation,
            ServerResponse response = null,
            EgressProvenance provenance = EgressProvenance.NotForwarded)
        {
            int? status = response != null &&
                int.TryParse(response.Status, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed)
                    ? parsed
                    : null;
            return flight?.TryPause(stage, status) == true
                ? PauseAsync(stage, request, uri, response, provenance, cancellation)
                : Task.FromResult(BreakpointWaitStatus.Resumed);
        }

        private Task<BreakpointWaitStatus> PauseAsync(
            BreakpointStage stage,
            ClientRequest request,
            Uri uri,
            ServerResponse response,
            EgressProvenance provenance,
            CancellationToken cancellation)
        {
            long originalCharge = MessageCharge(request) + 2L * (Length(request.Method) + Length(request.Path) +
                Length(request.Host) + Length(request.Scheme) + Length(uri.OriginalString) + Length(uri.AbsoluteUri));
            if (response != null)
                originalCharge += MessageCharge(response) + HeaderCharge(response.Trailers) +
                    2L * (Length(response.Status) + Length(response.StatusDescription));
            long retainedBytes = originalCharge;
            return WaitAsync(
                request,
                response,
                uri,
                retainedBytes,
                stage,
                provenance,
                _plan.RequestBeforeAutoResponder,
                cancellation);

            static long Length(string text) => text?.Length ?? 0;
            static long MessageCharge(BaseRequestResponse message) =>
                2048L + (message.BodyBytes?.Length ?? 0) + 2L * (Length(message.Version) + message._firstLineAndHeaders.Capacity) +
                HeaderCharge(message.Headers) + HeaderCharge(message.ContentHeaders);
            static long HeaderCharge(IEnumerable<KeyValuePair<string, IEnumerable<string>>> headers)
            {
                long bytes = 0;
                foreach (var header in headers)
                {
                    bytes += 160L + 2L * header.Key.Length;
                    foreach (string value in header.Value)
                        bytes += 48L + 2L * (value?.Length ?? 0);
                }
                return bytes;
            }
        }

        private static int BodyLength(ClientRequest request, ServerResponse response) =>
            response != null ? response.BodyBytes?.Length ?? 0 : request.BodyBytes?.Length ?? 0;

        private static BreakpointMessageSnapshot SnapshotRequest(ClientRequest request, Uri target) =>
            new(
                request.Version,
                request.Method,
                ReplayDestination.AbsoluteUriKeepingZone(target),
                null,
                null,
                SnapshotHeaders(request.Headers, request.ContentHeaders),
                ImmutableArray<BreakpointHeaderValue>.Empty,
                ImmutableArray.CreateRange(request.BodyBytes ?? Array.Empty<byte>()));

        private static BreakpointMessageSnapshot SnapshotResponse(ServerResponse response) =>
            response == null
                ? null
                : new(
                    response.Version,
                    null,
                    null,
                    int.TryParse(
                        response.Status,
                        NumberStyles.None,
                        CultureInfo.InvariantCulture,
                        out int status)
                            ? status
                            : null,
                    response.StatusDescription,
                    SnapshotHeaders(response.Headers, response.ContentHeaders),
                    SnapshotHeaders(response.Trailers),
                    ImmutableArray.CreateRange(response.BodyBytes ?? Array.Empty<byte>()));

        private static ImmutableArray<BreakpointHeaderValue> SnapshotHeaders(
            params HeaderCollection[] collections)
        {
            var headers = ImmutableArray.CreateBuilder<BreakpointHeaderValue>();
            foreach (HeaderCollection collection in collections)
            {
                foreach (KeyValuePair<string, IEnumerable<string>> header in collection)
                {
                    headers.Add(new(
                        header.Key,
                        ImmutableArray.CreateRange(header.Value)));
                }
            }
            return headers.ToImmutable();
        }

        private static EgressProvenance LegacyProvenance(BreakpointStage stage) =>
            stage == BreakpointStage.OriginResponse ? EgressProvenance.Unknown : EgressProvenance.NotForwarded;

        internal BreakpointEditDecisionStatus GetEditContext(
            Guid pauseId,
            long revision,
            BreakpointPauseIdentity identity,
            out BreakpointEditContext context)
        {
            lock (_gate)
            {
                BreakpointEditDecisionStatus status = FindPending(pauseId, revision, out Entry entry);
                if (status != BreakpointEditDecisionStatus.Accepted)
                {
                    context = null;
                    return status;
                }
                context = new(
                    Original(entry, identity),
                    _plan,
                    entry.RequestBeforeAutoResponder,
                    entry.Request.BreakpointEditEvidence?.Original.Request.Method ??
                        entry.Request.Method,
                    IsScopedDestination(entry),
                    entry.Request.TransportEditValidator,
                    entry.Request.CaptureEditValidator);
                return BreakpointEditDecisionStatus.Accepted;
            }
        }

        internal BreakpointEditCommit CommitEdit(
            Guid pauseId,
            long revision,
            BreakpointPauseIdentity identity,
            BreakpointEditCandidate candidate)
        {
            lock (_gate)
            {
                BreakpointEditDecisionStatus status = FindPending(pauseId, revision, out Entry entry);
                if (status != BreakpointEditDecisionStatus.Accepted)
                {
                    return new(status, null, null, null, null);
                }
                if (!BreakpointEditBudget.Fits(
                        _reserved,
                        entry.RetainedBytes,
                        candidate.ReplacementBytes,
                        candidate.TemporaryBytes) ||
                    !BreakpointEditBudget.FitsWithin(
                        _byteLimit,
                        _reserved,
                        entry.RetainedBytes,
                        candidate.ReplacementBytes,
                        candidate.TemporaryBytes))
                {
                    return new(BreakpointEditDecisionStatus.BudgetExceeded, null, null, null, null);
                }

                BreakpointEditEvidence committedEvidence = MergeEditEvidence(
                    entry.Request.BreakpointEditEvidence,
                    candidate.Evidence);
                if (candidate.Request != null)
                {
                    Apply(candidate.Request, entry.Request);
                }
                entry.Request.BreakpointEditEvidence = committedEvidence;
                if (candidate.Response != null)
                {
                    Apply(candidate.Response, entry.Response);
                }
                if (!entry.Decision.TrySetResult(BreakpointWaitStatus.Resumed))
                {
                    return new(BreakpointEditDecisionStatus.NotPending, null, null, null, null);
                }
                Changed();
                return new(
                    BreakpointEditDecisionStatus.Accepted,
                    candidate.Evidence.Original,
                    candidate.Effective,
                    committedEvidence,
                    entry.Request.BreakpointEditCommitted == null
                        ? null
                        : () => entry.Request.BreakpointEditCommitted(committedEvidence));
            }
        }

        private static BreakpointEditEvidence MergeEditEvidence(
            BreakpointEditEvidence previous,
            BreakpointEditEvidence current) =>
            previous == null
                ? current
                : current with
                {
                    Original = current.Original with
                    {
                        Request = previous.Original.Request,
                    },
                };

        private BreakpointEditDecisionStatus FindPending(Guid pauseId, long revision, out Entry entry)
        {
            if (!_accepting || _captureEnding.IsCancellationRequested)
            {
                entry = null;
                return BreakpointEditDecisionStatus.RunEnded;
            }
            if (!_active.TryGetValue(pauseId, out entry))
            {
                return _active.Values.Any(IsPending)
                    ? BreakpointEditDecisionStatus.StaleIdentity
                    : BreakpointEditDecisionStatus.NotPending;
            }
            if (entry.Pause.Revision != revision)
            {
                return BreakpointEditDecisionStatus.StaleIdentity;
            }
            return IsPending(entry)
                ? BreakpointEditDecisionStatus.Accepted
                : BreakpointEditDecisionStatus.NotPending;
        }

        private BreakpointPauseSnapshot Original(
            Entry entry,
            BreakpointPauseIdentity identity)
        {
            BreakpointMessageSnapshot request =
                SnapshotRequest(entry.Request, entry.Target);
            BreakpointMessageSnapshot response =
                SnapshotResponse(entry.Response);
            return new(
                identity,
                entry.Pause.Stage,
                entry.Pause.Provenance,
                request,
                response,
                entry.RetainedBytes,
                AvailableReplacementBytes(entry, response ?? request))
            {
                RequestDestinationScopedIpv6 =
                    IsScopedDestination(entry),
            };
        }

        private long AvailableReplacementBytes(
            Entry entry,
            BreakpointMessageSnapshot message)
        {
            long limit = Math.Min(_byteLimit, MaximumRetainedBytes);
            long replacementOverhead = checked(
                BreakpointEditBudget.Charge(message with
                {
                    Body = ImmutableArray<byte>.Empty,
                }) +
                512);
            long retained = checked(
                _reserved +
                entry.RetainedBytes +
                2 * replacementOverhead);
            return retained >= limit
                ? 0
                : (limit - retained) / 2;
        }

        private static void Apply(ClientRequest source, ClientRequest target)
        {
            target.Version = source.Version;
            target.Method = source.Method;
            target.Scheme = source.Scheme;
            target.Host = source.Host;
            target.Port = source.Port;
            target.Path = source.Path;
            target.UnknownLengthBody = source.UnknownLengthBody;
            target.Headers = Clone(source.Headers);
            target.ContentHeaders = Clone(source.ContentHeaders);
            target.BodyBytes = (byte[])source.BodyBytes.Clone();
        }

        private static bool IsScopedDestination(Entry entry)
        {
            if (entry.Target.HostNameType ==
                    UriHostNameType.IPv6 &&
                entry.Target.IdnHost.Contains('%'))
            {
                return true;
            }
            string host = entry.Request.Host;
            if (string.IsNullOrEmpty(host))
            {
                return false;
            }
            return IPAddress.TryParse(
                    host.Trim('[', ']'),
                    out IPAddress address) &&
                address.AddressFamily == AddressFamily.InterNetworkV6 &&
                (address.ScopeId != 0 || host.Contains('%'));
        }

        private static void Apply(ServerResponse source, ServerResponse target)
        {
            target.Version = source.Version;
            target.Status = source.Status;
            target.StatusDescription = source.StatusDescription;
            target.Headers = Clone(source.Headers);
            target.ContentHeaders = Clone(source.ContentHeaders);
            target.Trailers.ReplaceWith(source.Trailers);
            target.BodyBytes = (byte[])source.BodyBytes.Clone();
            target.CaptureTruncatedAt = 0;
        }

        private static HeaderCollection Clone(HeaderCollection source)
        {
            var copy = new HeaderCollection();
            copy.ReplaceWith(source);
            return copy;
        }

        private async Task<BreakpointWaitStatus> WaitAsync(
            ClientRequest request,
            ServerResponse response,
            Uri target,
            long retainedBytes,
            BreakpointStage stage,
            EgressProvenance provenance,
            bool requestBeforeAutoResponder,
            CancellationToken cancellation)
        {
            Entry entry;
            lock (_gate)
            {
                if (!_accepting || _captureEnding.IsCancellationRequested)
                    return _revoked && !_captureEnding.IsCancellationRequested
                        ? BreakpointWaitStatus.Revoked
                        : BreakpointWaitStatus.Stopped;
                if (cancellation.IsCancellationRequested) return BreakpointWaitStatus.Cancelled;
                if (_active.Count >= _capacity || retainedBytes > _byteLimit - _reserved)
                    return BreakpointWaitStatus.QueueFull;
                var ended = new TaskCompletionSource<BreakpointWaitStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
                entry = new(new(
                    Guid.NewGuid(),
                    request.RequestNumber,
                    BodyLength(request, response),
                    stage,
                    provenance,
                    request.Method,
                    request.RowKey,
                    _clock.GetTimestamp(),
                    ended.Task),
                    ++_admitted,
                    ended,
                    request,
                    response,
                    target,
                    retainedBytes,
                    requestBeforeAutoResponder,
                    cancellation);
                _active.Add(entry.Pause.Id, entry);
                _reserved += retainedBytes;
                Changed();
            }
            var status = BreakpointWaitStatus.Cancelled;
            try
            {
                try
                {
                    status = await entry.Decision.Task.WaitAsync(_maximumPause, _clock, cancellation).ConfigureAwait(false);
                }
                catch (TimeoutException) { status = BreakpointWaitStatus.TimedOut; }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { status = BreakpointWaitStatus.Cancelled; }
                return status;
            }
            finally
            {
                lock (_gate)
                {
                    _active.Remove(entry.Pause.Id);
                    _reserved -= retainedBytes;

                    // Ended completes before the version moves, so removal and outcome are observed together.
                    entry.Ended.TrySetResult(status);
                    Changed();
                    if (!_accepting && _active.Count == 0) _drained.TrySetResult();
                }
            }
        }

        // Decision and run-end checks are atomic under the gate.
        internal BreakpointDecisionStatus Decide(Guid id, bool resume)
        {
            lock (_gate)
            {
                return DecideLocked(id, resume);
            }
        }

        internal bool TryDecide(
            IReadOnlyList<Guid> ids,
            bool resume,
            out IReadOnlyList<BreakpointBatchDecisionItem> items)
        {
            ArgumentNullException.ThrowIfNull(ids);
            lock (_gate)
            {
                var decisions = new BreakpointBatchDecisionItem[ids.Count];
                if (!_accepting || _captureEnding.IsCancellationRequested)
                {
                    for (int index = 0; index < decisions.Length; index++)
                    {
                        decisions[index] = new(ids[index], BreakpointDecisionStatus.RunEnded);
                    }
                    items = Array.AsReadOnly(decisions);
                    return false;
                }
                for (int index = 0; index < decisions.Length; index++)
                {
                    Guid id = ids[index];
                    decisions[index] = new(id, DecideLocked(id, resume));
                }
                items = Array.AsReadOnly(decisions);
                return true;
            }
        }

        private BreakpointDecisionStatus DecideLocked(Guid id, bool resume)
        {
            if (!_accepting || _captureEnding.IsCancellationRequested)
                return BreakpointDecisionStatus.RunEnded;
            if (!_active.TryGetValue(id, out Entry entry) || !IsPending(entry) ||
                !entry.Decision.TrySetResult(resume ? BreakpointWaitStatus.Resumed : BreakpointWaitStatus.Aborted))
                return BreakpointDecisionStatus.NotPending;
            Changed();
            return BreakpointDecisionStatus.Accepted;
        }

        private bool IsPending(Entry entry) => !_captureEnding.IsCancellationRequested &&
            !entry.Decision.Task.IsCompleted && !entry.Cancellation.IsCancellationRequested &&
            _clock.GetElapsedTime(entry.Pause.Started) < _maximumPause;

        private List<Entry> PendingInAdmissionOrder()
        {
            var pending = new List<Entry>(_active.Count);
            if (_accepting && !_captureEnding.IsCancellationRequested)
            {
                pending.AddRange(_active.Values.Where(IsPending));
                pending.Sort(static (left, right) => left.Sequence.CompareTo(right.Sequence));
            }
            return pending;
        }

        internal async ValueTask<BreakpointPause> ReadNextAsync(CancellationToken cancellation)
        {
            while (true)
            {
                Task changed;
                lock (_gate)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (!_accepting) return null;
                    Entry next = _active.Values
                        .Where(entry => !entry.Delivered && IsPending(entry))
                        .MinBy(entry => entry.Sequence);
                    if (next != null)
                    {
                        next.Delivered = true;
                        return next.Pause;
                    }
                    changed = (_changed ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                }
                await changed.WaitAsync(cancellation).ConfigureAwait(false);
            }
        }

        private void CaptureEnded()
        {
            lock (_gate) Changed();
        }

        // Wake readers asynchronously; never run them on the transport thread under the gate.
        private void Changed()
        {
            _version++;
            _changed?.TrySetResult();
            _changed = null;
        }

        internal Task StopAcceptingAndDrainAsync(CancellationToken cancellationToken = default) =>
            Close(revoke: false).WaitAsync(cancellationToken);

        // Revocation drains pending pauses and rejects later waits until capture ends;
        // an earlier stop remains authoritative.
        internal Task RevokeAndDrainAsync() => Close(revoke: true);

        private Task Close(bool revoke)
        {
            lock (_gate)
            {
                bool revoking = revoke && _accepting && !_captureEnding.IsCancellationRequested;
                _revoked |= revoking;
                _accepting = false;
                foreach (Entry entry in _active.Values)
                    entry.Decision.TrySetResult(revoking ? BreakpointWaitStatus.Revoked : BreakpointWaitStatus.Cancelled);
                Changed();
                _captureEndingRegistration.Unregister();
                if (_active.Count == 0) _drained.TrySetResult();
                return _drained.Task;
            }
        }

        public ValueTask DisposeAsync() => new(StopAcceptingAndDrainAsync());
    }
}
