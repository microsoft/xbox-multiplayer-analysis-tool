// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using XMAT.Operations.Matching;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Operations.Captures
{
    internal enum BreakpointTargetScope { LoopbackOnly, AnyHttpOrigin }

    [Flags]
    internal enum BreakpointCheckpointFlags
    {
        None = 0,
        Request = 1,
        MockResponse = 2,
        ForwardedResponse = 4,
    }

    internal sealed record BreakpointCheckpointSpec(
        HttpRequestMatcherSpec Matcher,
        BreakpointCheckpointFlags Stages,
        IReadOnlySet<int> StatusCodes = null);

    internal sealed record BreakpointPlanSpec(
        int Version,
        BreakpointTargetScope Scope,
        BreakpointCheckpointSpec Checkpoint);

    internal sealed class BreakpointPlan
    {
        private readonly FrozenSet<int> _statusCodes;

        internal BreakpointPlan(
            BreakpointTargetScope scope,
            HttpRequestMatcher matcher,
            BreakpointCheckpointFlags stages,
            IEnumerable<int> statusCodes,
            bool requestBeforeAutoResponder,
            BreakpointTarget legacyTarget = null)
        {
            Scope = scope;
            Matcher = matcher;
            Stages = stages;
            _statusCodes = statusCodes?.ToFrozenSet();
            RequestBeforeAutoResponder = requestBeforeAutoResponder;
            LegacyTarget = legacyTarget;
        }

        internal BreakpointTargetScope Scope { get; }
        internal HttpRequestMatcher Matcher { get; }
        internal BreakpointCheckpointFlags Stages { get; }
        internal IReadOnlySet<int> StatusCodes => _statusCodes;
        internal bool RequestBeforeAutoResponder { get; }
        internal BreakpointTarget LegacyTarget { get; }

        internal bool MatchesRequest(string method, Uri uri) =>
            IsAuthorized(uri) &&
            !string.Equals(method, "CONNECT", StringComparison.OrdinalIgnoreCase) &&
            Matcher.Matches(method, uri, effectiveHttpTarget: true);

        internal bool MatchesStatus(int status) => _statusCodes == null || _statusCodes.Contains(status);

        internal bool Has(BreakpointCheckpointFlags stage) => (Stages & stage) != 0;

        internal static BreakpointPlan Legacy(BreakpointTarget target)
        {
            ArgumentNullException.ThrowIfNull(target);
            BreakpointCheckpointFlags stage = target.Stage switch
            {
                BreakpointStage.Request => BreakpointCheckpointFlags.Request,
                BreakpointStage.MockResponse => BreakpointCheckpointFlags.MockResponse,
                BreakpointStage.OriginResponse => BreakpointCheckpointFlags.ForwardedResponse,
                _ => throw new ArgumentOutOfRangeException(nameof(target)),
            };
            HttpRequestMatcher matcher = HttpRequestMatcher.Compile(new(
                target.Url,
                "*",
                HttpRequestMatchMode.Exact,
                HttpRequestMatchComparison.Native));
            return new(
                BreakpointTargetScope.LoopbackOnly,
                matcher,
                stage,
                null,
                requestBeforeAutoResponder: false,
                target);
        }

        private bool IsAuthorized(Uri uri)
        {
            if (!uri.IsAbsoluteUri ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                return false;
            }
            if (Scope == BreakpointTargetScope.AnyHttpOrigin)
            {
                return true;
            }
            return IPAddress.TryParse(uri.IdnHost, out IPAddress address) &&
                IPAddress.IsLoopback(address);
        }
    }

    internal sealed class CompileBreakpointPlanOperation :
        IOperation<BreakpointPlanSpec, BreakpointPlan>
    {
        internal const string InvalidCode = "capture.breakpoint.plan.invalid";
        internal const string CancelledCode = "capture.breakpoint.plan.cancelled";

        public Task<OperationResult<BreakpointPlan>> ExecuteAsync(
            BreakpointPlanSpec request,
            OperationContext context,
            CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromResult(Failure(
                    OperationOutcome.Cancelled,
                    CancelledCode,
                    "Match rule compilation was cancelled."));
            }
            try
            {
                return Task.FromResult(OperationResult<BreakpointPlan>.Success(Compile(request)));
            }
            catch (ArgumentException)
            {
                return Task.FromResult(Failure(
                    OperationOutcome.InvalidInput,
                    InvalidCode,
                    "The Match rule is invalid."));
            }
        }

        internal static BreakpointPlan Compile(BreakpointPlanSpec spec)
        {
            ArgumentNullException.ThrowIfNull(spec);
            if (spec.Version != 1 ||
                !Enum.IsDefined(spec.Scope) ||
                spec.Checkpoint?.Matcher == null)
            {
                throw new ArgumentException("The Match rule is invalid.", nameof(spec));
            }
            const BreakpointCheckpointFlags all =
                BreakpointCheckpointFlags.Request |
                BreakpointCheckpointFlags.MockResponse |
                BreakpointCheckpointFlags.ForwardedResponse;
            BreakpointCheckpointFlags stages = spec.Checkpoint.Stages;
            if (stages == BreakpointCheckpointFlags.None || (stages & ~all) != 0)
            {
                throw new ArgumentException("The breakpoint stages are invalid.", nameof(spec));
            }
            IReadOnlySet<int> statuses = spec.Checkpoint.StatusCodes;
            BreakpointCheckpointFlags responses =
                BreakpointCheckpointFlags.MockResponse |
                BreakpointCheckpointFlags.ForwardedResponse;
            if (statuses != null &&
                (statuses.Count == 0 ||
                 statuses.Any(status => status is < 200 or > 599) ||
                 (stages & responses) == 0))
            {
                throw new ArgumentException("The breakpoint status filter is invalid.", nameof(spec));
            }
            HttpRequestMatcher matcher = HttpRequestMatcher.Compile(spec.Checkpoint.Matcher);
            if (spec.Scope == BreakpointTargetScope.LoopbackOnly &&
                matcher.Mode == HttpRequestMatchMode.Exact &&
                (!Uri.TryCreate(matcher.Pattern, UriKind.Absolute, out Uri exact) ||
                 !IPAddress.TryParse(exact.IdnHost, out IPAddress address) ||
                 !IPAddress.IsLoopback(address)))
            {
                throw new ArgumentException(
                    "A loopback-only exact matcher requires a literal loopback IP URL.",
                    nameof(spec));
            }
            return new(
                spec.Scope,
                matcher,
                stages,
                statuses,
                requestBeforeAutoResponder: true);
        }

        private static OperationResult<BreakpointPlan> Failure(
            OperationOutcome outcome,
            string code,
            string message) =>
            OperationResult<BreakpointPlan>.Failure(
                outcome,
                new OperationDiagnostic(code, OperationDiagnosticSeverity.Error, message));
    }
}
