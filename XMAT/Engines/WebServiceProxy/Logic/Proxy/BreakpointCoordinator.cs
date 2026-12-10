// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using XMAT.DataAbstractionLayer;
using XMAT.WebServiceCapture.Models;

namespace XMAT.WebServiceCapture.Proxy
{
    internal enum BreakpointWaitStatus { Resumed, Aborted, TimedOut, Cancelled, QueueFull, Stopped, AbortedByPolicy }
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

    // The operator uses the ID to address a decision. Read-only observers do not receive it.
    internal sealed record BreakpointPause(Guid Id, int RequestNumber, int BodyBytes);
    internal readonly record struct BreakpointPauseSummary(int RequestNumber, int BodyBytes, BreakpointStage Stage = BreakpointStage.Request);

    internal sealed class BreakpointCoordinator : IAsyncDisposable
    {
        internal const int MaximumQueueCapacity = 50;
        internal const long MaximumRetainedBytes = 32L * 1024 * 1024;
        internal static readonly TimeSpan MaximumPauseDuration = TimeSpan.FromSeconds(30);

        private sealed record Entry(BreakpointPause Pause, long Started, CancellationToken Cancellation)
        {
            internal TaskCompletionSource<BreakpointWaitStatus> Decision { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal bool Delivered { get; set; }
        }

        private readonly object _gate = new();
        private readonly Dictionary<Guid, Entry> _active = new();
        private readonly AutoResponderMatcher _matcher;
        private readonly int _capacity;
        private readonly long _byteLimit;
        private readonly TimeSpan _maximumPause;
        private readonly TimeProvider _clock;
        private TaskCompletionSource _changed;
        private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _reserved;
        private bool _accepting = true;
        private bool _claimed;
        private CancellationToken _captureEnding;

        internal BreakpointCoordinator(
            string exactUrl, int capacity = MaximumQueueCapacity, TimeSpan? maximumPause = null,
            long byteLimit = MaximumRetainedBytes, TimeProvider clock = null, BreakpointStage stage = BreakpointStage.Request)
        {
            _matcher = new AutoResponderMatcher(exactUrl, "*", AutoResponderMatchMode.Exact);
            var uri = new Uri(_matcher.Pattern);
            if (!IPAddress.TryParse(uri.IdnHost, out var address) || !IPAddress.IsLoopback(address) ||
                !string.IsNullOrEmpty(uri.Query))
                throw new ArgumentException("Use an exact loopback IP URL without a query.", nameof(exactUrl));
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
            Stage = stage;
        }

        internal BreakpointStage Stage { get; }

        internal bool Matches(string method, Uri uri, BreakpointStage stage = BreakpointStage.Request) =>
            Stage == stage && !string.Equals(method, "CONNECT", StringComparison.OrdinalIgnoreCase) &&
            _matcher.Matches(method, uri, effectiveHttpTarget: true);

        internal bool MatchesOriginResponse(HttpRequestMessage outbound)
        {
            Uri target = outbound.RequestUri;
            if (!Matches(outbound.Method.Method, target, BreakpointStage.OriginResponse))
                return false;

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
            }
        }

        internal int ActiveCount { get { lock (_gate) return _active.Count; } }

        internal IReadOnlyList<BreakpointPauseSummary> SnapshotPending()
        {
            lock (_gate)
            {
                if (!_accepting || _captureEnding.IsCancellationRequested || _active.Count == 0)
                    return Array.Empty<BreakpointPauseSummary>();

                var snapshot = new List<BreakpointPauseSummary>(_active.Count);
                foreach (Entry entry in _active.Values)
                {
                    if (IsPending(entry))
                        snapshot.Add(new(entry.Pause.RequestNumber, entry.Pause.BodyBytes, Stage));
                }
                return snapshot.AsReadOnly();
            }
        }

        // Charge the buffered message kept alive by the transport, even though no body or header is copied.
        internal Task<BreakpointWaitStatus> PauseAsync(ClientRequest request, Uri uri, CancellationToken cancellation,
            ServerResponse response = null)
        {
            long charge = MessageCharge(request) + 2L * (Length(request.Method) + Length(request.Path) +
                Length(request.Host) + Length(request.Scheme) + Length(uri.OriginalString) + Length(uri.AbsoluteUri));
            if (response != null)
                charge += MessageCharge(response) + HeaderCharge(response.Trailers) +
                    2L * (Length(response.Status) + Length(response.StatusDescription));
            return WaitAsync(request.RequestNumber, (response?.BodyBytes ?? request.BodyBytes)?.Length ?? 0, charge, cancellation);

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

        private async Task<BreakpointWaitStatus> WaitAsync(int number, int body, long charge, CancellationToken cancellation)
        {
            Entry entry;
            lock (_gate)
            {
                if (!_accepting || _captureEnding.IsCancellationRequested) return BreakpointWaitStatus.Stopped;
                if (cancellation.IsCancellationRequested) return BreakpointWaitStatus.Cancelled;
                if (_active.Count >= _capacity || charge > _byteLimit - _reserved) return BreakpointWaitStatus.QueueFull;
                entry = new(new(Guid.NewGuid(), number, body), _clock.GetTimestamp(), cancellation);
                _active.Add(entry.Pause.Id, entry);
                _reserved += charge;
                WakeReader();
            }
            try
            {
                try
                {
                    return await entry.Decision.Task.WaitAsync(_maximumPause, _clock, cancellation).ConfigureAwait(false);
                }
                catch (TimeoutException) { return BreakpointWaitStatus.TimedOut; }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return BreakpointWaitStatus.Cancelled; }
            }
            finally
            {
                lock (_gate)
                {
                    _active.Remove(entry.Pause.Id);
                    _reserved -= charge;
                    if (!_accepting && _active.Count == 0) _drained.TrySetResult();
                }
            }
        }

        internal bool TryDecide(Guid id, bool resume)
        {
            lock (_gate)
                return _accepting && _active.TryGetValue(id, out Entry entry) && IsPending(entry) &&
                    entry.Decision.TrySetResult(resume ? BreakpointWaitStatus.Resumed : BreakpointWaitStatus.Aborted);
        }

        private bool IsPending(Entry entry) => !_captureEnding.IsCancellationRequested &&
            !entry.Decision.Task.IsCompleted && !entry.Cancellation.IsCancellationRequested &&
            _clock.GetElapsedTime(entry.Started) < _maximumPause;

        internal async ValueTask<BreakpointPause> ReadNextAsync(CancellationToken cancellation)
        {
            while (true)
            {
                Task changed;
                lock (_gate)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (!_accepting) return null;
                    foreach (Entry entry in _active.Values)
                    {
                        if (entry.Delivered || !IsPending(entry)) continue;
                        entry.Delivered = true;
                        return entry.Pause;
                    }
                    changed = (_changed ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                }
                await changed.WaitAsync(cancellation).ConfigureAwait(false);
            }
        }

        private void WakeReader()
        {
            _changed?.TrySetResult();
            _changed = null;
        }

        internal Task StopAcceptingAndDrainAsync(CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                _accepting = false;
                foreach (Entry entry in _active.Values)
                    entry.Decision.TrySetResult(BreakpointWaitStatus.Cancelled);
                WakeReader();
                if (_active.Count == 0) _drained.TrySetResult();
                return _drained.Task.WaitAsync(cancellationToken);
            }
        }

        public ValueTask DisposeAsync() => new(StopAcceptingAndDrainAsync());
    }
}
