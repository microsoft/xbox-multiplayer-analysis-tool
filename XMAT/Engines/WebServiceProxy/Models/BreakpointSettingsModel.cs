// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.ComponentModel;
using XMAT.Operations.Captures;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.WebServiceCapture.Models
{
    // LocalTestCapture binds every start to loopback; pausing requires exactly one target or plan and explicit arming.
    internal sealed record BreakpointConfiguration(
        bool LocalTestCapture,
        bool PauseEnabled,
        BreakpointTarget Target,
        BreakpointPlan Plan = null)
    {
        internal static BreakpointConfiguration None { get; } = new(false, false, null);

        internal bool IsValid => !PauseEnabled || CanArm;

        internal bool CanArm => PauseEnabled && LocalTestCapture && (Target != null) != (Plan != null);

        internal bool IsV2 => Plan != null;
    }

    // Atomic breakpoint configuration and latest armed-run view.
    internal sealed record BreakpointSettingsSnapshot(
        BreakpointConfiguration Configuration, BreakpointOperator Operator, string ListeningEndpoint, bool IsRevoked,
        BreakpointOperatorView View)
    {
        internal bool IsArmed => Operator != null && !IsRevoked;
    }

    // Thread-safe state; PropertyChanged runs after mutation, outside the lock, on the caller's thread.
    internal sealed class BreakpointSettingsModel : INotifyPropertyChanged
    {
        private readonly object _gate = new();
        private BreakpointConfiguration _configuration = BreakpointConfiguration.None;
        private BreakpointOperator _operator;
        private string _listeningEndpoint;
        private BreakpointOperatorView _view;
        private bool _revoked;

        public event PropertyChangedEventHandler PropertyChanged;

        internal BreakpointConfiguration Configuration { get { lock (_gate) return _configuration; } }

        internal BreakpointOperator Operator { get { lock (_gate) return _operator; } }

        internal string ListeningEndpoint { get { lock (_gate) return _listeningEndpoint; } }

        internal BreakpointOperatorView View { get { lock (_gate) return _view; } }

        internal bool IsRevoked { get { lock (_gate) return _revoked; } }

        internal bool IsArmed { get { lock (_gate) return _operator != null && !_revoked; } }

        internal BreakpointSettingsSnapshot Snapshot()
        {
            lock (_gate) return new(_configuration, _operator, _listeningEndpoint, _revoked, _view);
        }

        internal bool SetConfiguration(BreakpointConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(configuration);
            if (!configuration.IsValid)
            {
                throw new ArgumentException(
                    "Pausing needs the local test listener and exactly one target or plan.",
                    nameof(configuration));
            }
            lock (_gate)
            {
                if (_operator != null)
                {
                    throw new InvalidOperationException("The breakpoint configuration cannot change during an armed run.");
                }
                if (configuration.Equals(_configuration))
                {
                    return false;
                }
                _configuration = configuration;
            }
            Raise(nameof(Configuration));
            return true;
        }

        internal void BeginRun(BreakpointOperator breakpointOperator, string listeningEndpoint)
        {
            ArgumentNullException.ThrowIfNull(breakpointOperator);
            ArgumentException.ThrowIfNullOrEmpty(listeningEndpoint);
            lock (_gate)
            {
                if (_operator != null)
                {
                    throw new InvalidOperationException("Another breakpoint run has not ended.");
                }
                _operator = breakpointOperator;
                _listeningEndpoint = listeningEndpoint;
                _view = null;
                _revoked = false;
            }
            Raise(nameof(Operator), nameof(ListeningEndpoint), nameof(View), nameof(IsRevoked), nameof(IsArmed));
        }

        // Ignore stale, replaced-run, and revoked-run views.
        internal bool ApplyView(BreakpointOperatorView view)
        {
            ArgumentNullException.ThrowIfNull(view);
            lock (_gate)
            {
                if (_operator?.Generation != view.Generation || _revoked || (_view != null && view.Version <= _view.Version))
                {
                    return false;
                }
                _view = view;
            }
            Raise(nameof(View));
            return true;
        }

        // Revocation applies only to the matching generation.
        internal void MarkRevoked(long generation)
        {
            lock (_gate)
            {
                if (_operator?.Generation != generation || _revoked)
                {
                    return;
                }
                _revoked = true;
                _view = null;
            }
            Raise(nameof(IsRevoked), nameof(IsArmed), nameof(View));
        }

        internal void EndRun(long generation)
        {
            lock (_gate)
            {
                if (_operator?.Generation != generation)
                {
                    return;
                }
                _operator = null;
                _listeningEndpoint = null;
                _view = null;
                _revoked = false;
            }
            Raise(nameof(Operator), nameof(ListeningEndpoint), nameof(View), nameof(IsRevoked), nameof(IsArmed));
        }

        private void Raise(params ReadOnlySpan<string> names)
        {
            PropertyChangedEventHandler handler = PropertyChanged;
            if (handler == null)
            {
                return;
            }
            foreach (string name in names)
            {
                handler(this, new PropertyChangedEventArgs(name));
            }
        }
    }
}
