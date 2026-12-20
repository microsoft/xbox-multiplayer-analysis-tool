// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;
using XMAT.Operations.Captures;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.WebServiceCapture
{
    public partial class WebServiceDeviceCaptureController
    {
        // The property change of a committed breakpoint configuration. It changes the capture's revision; pauses do not.
        internal const string BreakpointConfigurationChanged = "BreakpointConfiguration";

        private BreakpointRun _breakpointRun;
        private bool _startingProxy;

        internal BreakpointSettingsModel Breakpoints { get; } = new();

        // Only a writable generic proxy capture pauses.
        internal bool SupportsBreakpoints =>
            _deviceType == DeviceType.GenericProxyDevice && !_readOnly;

        internal bool IsReadOnlyCapture => _readOnly;

        internal bool CanArmBreakpoints => IsBreakpointConfigurationEligible(Breakpoints.Configuration);

        internal void ApplyBreakpointConfiguration(BreakpointConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(configuration);
            if (!SupportsBreakpoints)
            {
                throw new CapturePrerequisiteException(CaptureOperationFailure.BreakpointsUnavailable);
            }
            if (!configuration.IsValid)
            {
                throw new ArgumentException(
                    "Pausing needs the local test listener and exactly one target or plan.",
                    nameof(configuration));
            }
            if (configuration.PauseEnabled && !IsBreakpointConfigurationEligible(configuration))
            {
                throw new CapturePrerequisiteException(CaptureOperationFailure.BreakpointsUnavailable);
            }
            if (IsRunning || IsTransitioning || _startingProxy || _breakpointRun != null)
            {
                throw new InvalidOperationException(Localization.GetLocalizedString("PROXY_OPERATION_BUSY"));
            }

            BreakpointConfiguration before = Breakpoints.Configuration;
            try
            {
                Breakpoints.SetConfiguration(configuration);
            }
            finally
            {
                // A stored new value means commit succeeded even if an observer threw.
                if (!ReferenceEquals(Breakpoints.Configuration, before))
                {
                    RaisePropertyChange(BreakpointConfigurationChanged);
                }
            }
        }

        internal bool IsBreakpointConfigurationEligible(BreakpointConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(configuration);
            return SupportsBreakpoints && configuration.CanArm &&
                !GatewayRequiresAuthorizedBreakpointPlan(configuration);
        }

        internal bool GatewayRequiresAuthorizedBreakpointPlan(BreakpointConfiguration configuration)
        {
            ArgumentNullException.ThrowIfNull(configuration);
            return configuration.PauseEnabled && UsesUpstreamGateway &&
                configuration.Plan?.Scope != BreakpointTargetScope.AnyHttpOrigin;
        }

        // Shows the started run's pauses. If nobody can see them, the run is revoked.
        private void ArmBreakpointRun(BreakpointRun run, ushort port)
        {
            if (run.Ending.IsCancellationRequested)
            {
                return;
            }
            try
            {
                Breakpoints.BeginRun(run.Operator, $"127.0.0.1:{port}");
                run.Operator.StartUpdates(
                    _uiUpdateQueue.TryEnqueue,
                    view => Breakpoints.ApplyView(view),
                    reason => LoseBreakpointRun(run, reason));
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                LoseBreakpointRun(run, ex);
            }
        }

        // Nobody can see the run's pauses, so it fails closed while the capture goes on: its pauses end and later waits at
        // its stage are refused, so those requests are closed without a response and their rows say that breakpoints
        // were revoked. At the origin-response stage the request was already sent, which revocation cannot undo.
        // A stop that already ended the run leaves it as the stop left it. Runs on any thread and never throws.
        private void LoseBreakpointRun(BreakpointRun run, Exception reason)
        {
            try
            {
                _ = run.Queue.RevokeAndDrainAsync();
                if (!run.Queue.IsRevoked)
                {
                    PublicUtilities.AppLog(
                        LogLevel.ERROR,
                        $"Breakpoint pauses could not be shown as the capture stopped: {reason}");
                    return;
                }
                PublicUtilities.AppLog(
                    LogLevel.ERROR,
                    $"Breakpoints were revoked because their pauses could not be shown: {reason}");
                Breakpoints.MarkRevoked(run.Operator.Generation);
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                PublicUtilities.AppLog(LogLevel.ERROR, $"Revoking breakpoints failed: {ex}");
            }
        }

        // Revoke only the still-current generation when desktop updates fail.
        internal void LoseBreakpointView(long generation, Exception reason)
        {
            BreakpointRun run = Volatile.Read(ref _breakpointRun);
            if (run != null && run.Operator.Generation == generation)
            {
                LoseBreakpointRun(run, reason);
            }
        }

        internal BreakpointEditTarget PublishBreakpointCaptureIdentity(
            BreakpointCaptureIdentity identity)
        {
            BreakpointRun run = _breakpointRun ??
                throw new InvalidOperationException("No breakpoint run is armed.");
            return run.Operator.PublishCaptureIdentity(identity);
        }

        // Before proxy stop, one shared revocation closes admission and drains pauses.
        private Task RevokeBreakpointRunAsync() => _breakpointRun?.Revoke() ?? Task.CompletedTask;

        // Attempts every step, so that none can keep the proxy from stopping or the run from being forgotten.
        private async Task RevokeAsync(BreakpointRun run)
        {
            try
            {
                await run.Ending.CancelAsync();
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                PublicUtilities.AppLog(LogLevel.ERROR, $"Ending the breakpoint run failed: {ex}");
            }
            try
            {
                run.Drained = run.Queue.StopAcceptingAndDrainAsync();
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                PublicUtilities.AppLog(LogLevel.ERROR, $"Closing the breakpoint queue failed: {ex}");
            }
            try
            {
                await run.Operator.DisposeAsync();
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                PublicUtilities.AppLog(LogLevel.ERROR, $"Stopping the breakpoint operator failed: {ex}");
            }
            try
            {
                Breakpoints.EndRun(run.Operator.Generation);
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                PublicUtilities.AppLog(LogLevel.ERROR, $"Showing the end of the breakpoint run failed: {ex}");
            }
        }

        // After the proxy has stopped: waits for the run's last pause to end and forgets the run. Never throws.
        private async Task FinishBreakpointRunAsync()
        {
            BreakpointRun run = _breakpointRun;
            if (run == null)
            {
                return;
            }
            await RevokeBreakpointRunAsync();
            if (_breakpointRun != run)
            {
                return;
            }
            _breakpointRun = null;
            try
            {
                await run.Drained;
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                PublicUtilities.AppLog(LogLevel.ERROR, $"Draining the breakpoint run failed: {ex}");
            }
            run.Dispose();
        }

        // One armed run owns its queue, operator, and revocation token.
        private sealed class BreakpointRun : IDisposable
        {
            private readonly Func<BreakpointRun, Task> _revoke;
            private Task _revocation;

            internal BreakpointRun(BreakpointConfiguration configuration, Func<BreakpointRun, Task> revoke)
            {
                _revoke = revoke ?? throw new ArgumentNullException(nameof(revoke));
                ArgumentNullException.ThrowIfNull(configuration);
                Queue = configuration.Plan != null
                    ? new BreakpointCoordinator(configuration.Plan)
                    : new BreakpointCoordinator(configuration.Target);
                Operator = new BreakpointOperator(Queue, Guid.NewGuid());
            }

            internal BreakpointCoordinator Queue { get; }
            internal BreakpointOperator Operator { get; }
            internal CancellationTokenSource Ending { get; } = new();
            internal Task Drained { get; set; } = Task.CompletedTask;

            // The first caller starts revocation; all callers, including callbacks, share it.
            internal Task Revoke()
            {
                Task revocation = Volatile.Read(ref _revocation);
                if (revocation != null)
                {
                    return revocation;
                }
                var start = new TaskCompletionSource<Task>();
                Task shared = start.Task.Unwrap();
                revocation = Interlocked.CompareExchange(ref _revocation, shared, null);
                if (revocation != null)
                {
                    return revocation;
                }
                start.SetResult(RunRevokeAsync());
                return shared;
            }

            private async Task RunRevokeAsync() => await _revoke(this).ConfigureAwait(false);

            public void Dispose() => Ending.Dispose();
        }
    }
}
