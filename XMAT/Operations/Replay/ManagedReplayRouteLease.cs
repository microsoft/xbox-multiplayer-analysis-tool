// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Net;
using System.Threading;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Operations.Replay
{
    // A route that is valid only while one capture controller's proxy run remains active. A lease keeps the route alive
    // for the duration of a replay and is cancelled when that run stops or is rebound.
    internal sealed class ManagedReplayRouteState
    {
        private readonly object _gate = new();
        private readonly CancellationTokenSource _invalidated = new();
        private bool _accepting = true;
        private int _leases;
        private bool _disposed;
        private bool _cancelling;

        // Listener binding determines self-targets; null defaults to the proxy's own address.
        internal ManagedReplayRouteState(Guid captureId, Guid runId, ReplayProxy proxy, IPAddress listenAddress = null)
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
    // invalidating the owning state cancels every in-flight operation.
    internal sealed class ManagedReplayRouteLease : IDisposable
    {
        private readonly ManagedReplayRouteState _state;
        private readonly CancellationTokenSource _cancellation;
        private int _disposed;

        internal ManagedReplayRouteLease(ManagedReplayRouteState state, CancellationToken invalidated)
        {
            _state = state;
            _cancellation = CancellationTokenSource.CreateLinkedTokenSource(invalidated);
        }

        internal Guid CaptureId => _state.CaptureId;

        internal Guid RunId => _state.RunId;

        internal ReplayProxy Proxy => _state.Proxy;

        internal IPAddress ListenAddress => _state.ListenAddress;

        internal CancellationToken CancellationToken => _cancellation.Token;

        internal bool IsCurrent => Volatile.Read(ref _disposed) == 0 && _state.IsCurrent;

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
                finally
                {
                    _state.Release();
                }
            }
        }
    }
}
