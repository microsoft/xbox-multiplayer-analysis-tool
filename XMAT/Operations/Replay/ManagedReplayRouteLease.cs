// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using XMAT.Operations.Processes;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Operations.Replay
{
    // Opens a hop-bound connection with verified client attribution.
    internal delegate ValueTask<ManagedReplayStream> ManagedReplayOpener(
        ManagedReplayHop hop, ClientProcessInfo client, CancellationToken cancellationToken);

    // A route that is valid only while one capture controller's proxy run remains active. A lease keeps the route alive
    // for the duration of a replay and is cancelled when that run stops or is rebound. Its connections go into that run
    // only through its opener, never over TCP; Proxy only gives the absolute form that requests to a proxy are written in.
    internal sealed class ManagedReplayRouteState
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _invalidated = new();
        private readonly ManagedReplayOpener _opener;
        private bool _accepting = true;
        private int _leases;
        private bool _disposed;
        private bool _cancelling;

        // Listener binding determines self-targets; null defaults to the proxy's own address.
        internal ManagedReplayRouteState(
            Guid captureId, Guid runId, ReplayProxy proxy, ManagedReplayOpener opener, IPAddress listenAddress = null)
        {
            if (captureId == Guid.Empty)
            {
                throw new ArgumentException("A managed route needs a capture identity.", nameof(captureId));
            }

            if (runId == Guid.Empty)
            {
                throw new ArgumentException("A managed route needs a proxy run identity.", nameof(runId));
            }

            CaptureId = captureId;
            RunId = runId;
            Proxy = proxy ?? throw new ArgumentNullException(nameof(proxy));
            _opener = opener ?? throw new ArgumentNullException(nameof(opener));
            if (!IPAddress.TryParse(Proxy.Host, out IPAddress address) || !IPAddress.IsLoopback(address))
            {
                throw new ArgumentException("A managed replay route must use a loopback proxy.", nameof(proxy));
            }

            ListenAddress = listenAddress ?? address;
            if (!ProxySelfTarget.IsOwnListener(Proxy.Host, Proxy.Port, ListenAddress, Proxy.Port))
            {
                throw new ArgumentException(
                    "A managed replay route's listener must accept its proxy address.", nameof(listenAddress));
            }
        }

        internal Guid CaptureId { get; }

        internal Guid RunId { get; }

        internal ReplayProxy Proxy { get; }

        internal IPAddress ListenAddress { get; }

        internal ManagedReplayRouteLease Acquire()
        {
            lock (_gate)
            {
                if (!_accepting)
                {
                    throw new InvalidOperationException("The managed replay route is no longer active.");
                }

                _leases++;
                return new ManagedReplayRouteLease(this, _invalidated.Token);
            }
        }

        internal bool IsCurrent
        {
            get
            {
                lock (_gate)
                {
                    return _accepting;
                }
            }
        }

        internal ValueTask<ManagedReplayStream> OpenAsync(
            ManagedReplayHop hop, ClientProcessInfo client, CancellationToken cancellationToken)
        {
            if (!IsCurrent)
            {
                throw new ManagedReplayRouteException(ReplayOperation.ManagedRouteClosedCode);
            }

            return _opener(hop, client, cancellationToken);
        }

        // Invalidate before stop/rebind; dispose cancellation only after all holders release.
        internal void Invalidate()
        {
            lock (_gate)
            {
                if (!_accepting)
                {
                    return;
                }

                _accepting = false;
                _cancelling = true;
            }

            try
            {
                _invalidated.Cancel();
            }
            catch (AggregateException exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                // Callback failure cannot prevent route end; fatal failure escapes afterwards.
            }
            finally
            {
                EndCancelling();
            }
        }

        private void EndCancelling()
        {
            bool dispose;
            lock (_gate)
            {
                _cancelling = false;
                dispose = _leases == 0 && !_disposed;
                if (dispose)
                {
                    _disposed = true;
                }
            }

            if (dispose)
            {
                _invalidated.Dispose();
            }
        }

        internal void Release()
        {
            bool dispose;
            lock (_gate)
            {
                if (_leases <= 0)
                {
                    throw new InvalidOperationException("A managed replay route lease was released more than once.");
                }

                _leases--;
                dispose = !_accepting && !_cancelling && _leases == 0 && !_disposed;
                if (dispose)
                {
                    _disposed = true;
                }
            }

            if (dispose)
            {
                _invalidated.Dispose();
            }
        }
    }

    // A per-operation reference to an active capture's managed proxy. Disposing this lease ends its authority to replay;
    // invalidating the owning state cancels every in-flight operation. Either way, every connection that the lease opened
    // and that is still open is aborted, whoever holds it.
    internal sealed class ManagedReplayRouteLease : IDisposable
    {
        private readonly ManagedReplayRouteState _state;
        private readonly CancellationTokenSource _cancellation;
        private readonly CancellationToken _token;
        private readonly object _gate = new();
        private readonly List<ManagedReplayStream> _streams = new();
        private bool _streamsClosed;
        private int _disposed;

        internal ManagedReplayRouteLease(ManagedReplayRouteState state, CancellationToken invalidated)
        {
            _state = state;
            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(invalidated);
            _token = _cancellation.Token;
            _token.UnsafeRegister(static lease => ((ManagedReplayRouteLease)lease).CloseStreams(), this);
        }

        internal Guid CaptureId => _state.CaptureId;

        internal Guid RunId => _state.RunId;

        internal ReplayProxy Proxy => _state.Proxy;

        internal IPAddress ListenAddress => _state.ListenAddress;

        internal CancellationToken CancellationToken => _token;

        internal bool IsCurrent => Volatile.Read(ref _disposed) == 0 && _state.IsCurrent;

        // Lease loss produces ManagedRouteClosed; only caller cancellation produces OperationCanceledException.
        internal async ValueTask<ManagedReplayStream> OpenStreamAsync(
            ManagedReplayHop hop, ClientProcessInfo client, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(hop);
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCurrent || _token.IsCancellationRequested)
            {
                throw Closed();
            }

            ManagedReplayStream stream;
            using (var opening = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _token))
            {
                try
                {
                    stream = await _state.OpenAsync(hop, client, opening.Token).ConfigureAwait(false) ??
                        throw new InvalidOperationException("The managed replay route opened no connection.");
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw Closed();
                }
            }

            lock (_gate)
            {
                if (!_streamsClosed)
                {
                    _streams.RemoveAll(open => open.IsClosed);
                    _streams.Add(stream);
                    return stream;
                }
            }

            stream.Abort();
            stream.Dispose();
            throw Closed();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                try
                {
                    using (_cancellation)
                    {
                        _cancellation.Cancel();
                    }
                }
                catch (AggregateException exception) when (!ExceptionUtilities.IsFatal(exception))
                {
                    // Callback failure cannot prevent connection closure/release; fatal failure escapes afterwards.
                }
                finally
                {
                    CloseStreams();
                    _state.Release();
                }
            }
        }

        private static ManagedReplayRouteException Closed() => new(ReplayOperation.ManagedRouteClosedCode);

        // Close admission under lock, then abort open connections outside it.
        private void CloseStreams()
        {
            ManagedReplayStream[] streams;
            lock (_gate)
            {
                if (_streamsClosed)
                {
                    return;
                }

                _streamsClosed = true;
                streams = _streams.ToArray();
                _streams.Clear();
            }

            foreach (ManagedReplayStream stream in streams)
            {
                stream.Abort();
            }
        }
    }
}
