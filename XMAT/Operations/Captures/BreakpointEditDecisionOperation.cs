// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using XMAT.Operations.Replay;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Operations.Captures
{
    internal sealed class BreakpointPauseSnapshotOperation :
        IOperation<BreakpointPauseSnapshotRequest, BreakpointPauseSnapshot>
    {
        public Task<OperationResult<BreakpointPauseSnapshot>> ExecuteAsync(
            BreakpointPauseSnapshotRequest request,
            OperationContext operationContext,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromResult(OperationResult<BreakpointPauseSnapshot>.Failure(
                    OperationOutcome.Cancelled,
                    [
                        new(
                            BreakpointEditDecisionOperation.CancelledCode,
                            OperationDiagnosticSeverity.Error,
                            "The snapshot was cancelled."),
                    ]));
            }
            BreakpointEditContext editContext = null;
            BreakpointEditDecisionStatus status = request.Target?.Operator == null
                ? BreakpointEditDecisionStatus.RunEnded
                : request.Target.Operator.GetEditContext(
                    request.Target,
                    request.Identity,
                    out editContext);
            return Task.FromResult(status == BreakpointEditDecisionStatus.Accepted
                ? OperationResult<BreakpointPauseSnapshot>.Success(editContext.Original)
                : OperationResult<BreakpointPauseSnapshot>.Failure(
                    BreakpointEditDecisionOperation.Outcome(status),
                    BreakpointEditDecisionOperation.Diagnostic(status)));
        }
    }

    internal sealed class BreakpointEditDecisionOperation :
        IOperation<BreakpointEditDecisionRequest, BreakpointEditDecisionResult>
    {
        internal const string StaleIdentityCode = "capture.breakpoint.edit.stale-identity";
        internal const string NotPendingCode = "capture.breakpoint.edit.not-pending";
        internal const string RunEndedCode = "capture.breakpoint.edit.run-ended";
        internal const string CancelledCode = "capture.breakpoint.edit.cancelled";
        internal const string InvalidPatchCode = "capture.breakpoint.edit.invalid";
        internal const string ConsentRequiredCode = "capture.breakpoint.edit.consent-required";
        internal const string BudgetExceededCode = "capture.breakpoint.edit.budget";
        internal const string TargetRefusedCode = "capture.breakpoint.edit.target-refused";
        internal const string HeaderRefusedCode = "capture.breakpoint.edit.header-refused";
        internal const string RepresentationRefusedCode = "capture.breakpoint.edit.representation-refused";
        internal const string ManagedReplayRefusedCode = "capture.breakpoint.edit.managed-replay-refused";
        internal const string ProhibitedCode = "capture.breakpoint.edit.prohibited";
        internal const string ScopedDestinationMessage =
            "This request is going to an IPv6 address with a zone identifier. " +
            "You can resume or abort it, but not edit it.";

        [TestSeam]
        internal Action<BreakpointEditCommitPhase> BeforeCommit { get; set; }

        public Task<OperationResult<BreakpointEditDecisionResult>> ExecuteAsync(
            BreakpointEditDecisionRequest request,
            OperationContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult(Edit(request, cancellationToken, BeforeCommit));

        internal static OperationResult<BreakpointEditDecisionResult> Edit(
            BreakpointEditDecisionRequest request,
            CancellationToken cancellationToken,
            Action<BreakpointEditCommitPhase> beforeCommit = null)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (cancellationToken.IsCancellationRequested)
            {
                return Refused(
                    OperationOutcome.Cancelled,
                    BreakpointEditDecisionStatus.NotMade);
            }
            if (request.Target?.Operator == null || request.Identity == null || request.Patch == null)
            {
                return Refused(
                    OperationOutcome.InvalidInput,
                    BreakpointEditDecisionStatus.InvalidPatch);
            }
            const BreakpointEditConsent AllowedConsent =
                BreakpointEditConsent.MethodChange |
                BreakpointEditConsent.OriginChange;
            if ((request.Consent & ~AllowedConsent) != 0 ||
                !Enum.IsDefined(request.Actor))
            {
                return Refused(
                    OperationOutcome.InvalidInput,
                    BreakpointEditDecisionStatus.InvalidPatch);
            }
            BreakpointEditDecisionStatus status = request.Target.Operator.GetEditContext(
                request.Target,
                request.Identity,
                out BreakpointEditContext context);
            if (status != BreakpointEditDecisionStatus.Accepted)
            {
                return Refused(Outcome(status), status);
            }
            status = TryBuildCandidate(request, context, out BreakpointEditCandidate candidate);
            if (status != BreakpointEditDecisionStatus.Accepted)
            {
                OperationDiagnostic diagnostic = null;
                if (status == BreakpointEditDecisionStatus.TargetRefused)
                {
                    if (context.RequestDestinationScopedIpv6)
                    {
                        diagnostic = new(
                            ReplayDestination.ScopedIpv6Code,
                            OperationDiagnosticSeverity.Error,
                            ScopedDestinationMessage);
                    }
                    else if (HasScopedTarget(request.Patch.Request))
                    {
                        diagnostic = new(
                            ReplayDestination.ScopedIpv6Code,
                            OperationDiagnosticSeverity.Error,
                            ReplayDestination.ScopedIpv6Message);
                    }
                }
                return Refused(
                    Outcome(status),
                    status,
                    context.Original,
                    diagnostic);
            }
            beforeCommit?.Invoke(BreakpointEditCommitPhase.ValidatedBeforeCoordinatorLock);
            if (cancellationToken.IsCancellationRequested)
            {
                return Refused(
                    OperationOutcome.Cancelled,
                    BreakpointEditDecisionStatus.NotMade,
                    context.Original);
            }
            BreakpointEditCommit commit = request.Target.Operator.CommitEdit(
                request.Target,
                request.Identity,
                candidate);
            if (commit.Status != BreakpointEditDecisionStatus.Accepted)
            {
                return Refused(
                    Outcome(commit.Status),
                    commit.Status,
                    context.Original);
            }
            try
            {
                commit.Notify?.Invoke();
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                Trace.TraceError(
                    $"Recording a committed breakpoint edit failed: {exception}");
            }
            return OperationResult<BreakpointEditDecisionResult>.Success(
                new(
                    commit.Status,
                    commit.Original,
                    commit.Effective,
                    commit.Evidence));
        }

        private static BreakpointEditDecisionStatus TryBuildCandidate(
            BreakpointEditDecisionRequest request,
            BreakpointEditContext context,
            out BreakpointEditCandidate candidate)
        {
            candidate = null;
            BreakpointPauseSnapshot original = context.Original;
            bool requestStage = original.Stage == BreakpointStage.Request;
            if (requestStage != (request.Patch.Request != null) ||
                requestStage == (request.Patch.Response != null))
            {
                return BreakpointEditDecisionStatus.InvalidPatch;
            }
            if (requestStage &&
                context.RequestDestinationScopedIpv6)
            {
                return BreakpointEditDecisionStatus.TargetRefused;
            }

            ClientRequest editedRequest = requestStage
                ? RequestFrom(original.Request)
                : null;
            ServerResponse editedResponse = requestStage
                ? null
                : ResponseFrom(original.Response);
            BreakpointEditDecisionStatus status = requestStage
                ? ApplyRequestPatch(
                    request.Patch.Request,
                    request.Consent,
                    context,
                    editedRequest)
                : ApplyResponsePatch(
                    request.Patch.Response,
                    context.ClientMethod,
                    original.Request.Version,
                    editedResponse);
            if (status != BreakpointEditDecisionStatus.Accepted)
            {
                return status;
            }

            Uri target = requestStage
                ? RequestUri(editedRequest)
                : new Uri(original.Request.Target, UriKind.Absolute);
            if (requestStage)
            {
                status = context.TransportValidator?.Invoke(editedRequest, target) ??
                    context.CaptureValidator?.Invoke(editedRequest) ??
                    BreakpointEditDecisionStatus.Accepted;
                if (status != BreakpointEditDecisionStatus.Accepted)
                {
                    return status;
                }
            }

            BreakpointMessageSnapshot effectiveRequest = requestStage
                ? Snapshot(editedRequest, target)
                : original.Request;
            BreakpointMessageSnapshot effectiveResponse = requestStage
                ? original.Response
                : Snapshot(editedResponse);
            var effective = new BreakpointPauseSnapshot(
                original.Identity,
                original.Stage,
                original.Provenance,
                effectiveRequest,
                effectiveResponse,
                original.RetainedBytes,
                original.AvailableReplacementBytes);
            var evidence = new BreakpointEditEvidence(
                original.Stage,
                request.Actor,
                original,
                effective);
            long editedBytes = BreakpointEditBudget.Charge(
                requestStage ? effectiveRequest : effectiveResponse);
            candidate = new(
                editedRequest,
                editedResponse,
                effective,
                evidence,
                editedBytes,
                editedBytes);
            return BreakpointEditDecisionStatus.Accepted;
        }

        private static BreakpointEditDecisionStatus ApplyRequestPatch(
            BreakpointRequestPatch patch,
            BreakpointEditConsent consent,
            BreakpointEditContext context,
            ClientRequest request)
        {
            if (patch == null)
            {
                return BreakpointEditDecisionStatus.InvalidPatch;
            }

            Uri originalTarget = new(context.Original.Request.Target, UriKind.Absolute);
            Uri target = originalTarget;
            bool methodChanged = patch.Method != null &&
                !patch.Method.Equals(request.Method, StringComparison.Ordinal);
            bool targetChanged = false;
            if (patch.Method != null)
            {
                if (!ValidToken(patch.Method) ||
                    patch.Method.Equals("CONNECT", StringComparison.OrdinalIgnoreCase))
                {
                    return BreakpointEditDecisionStatus.TargetRefused;
                }
                if (IsHead(patch.Method) != IsHead(context.ClientMethod))
                {
                    return BreakpointEditDecisionStatus.TargetRefused;
                }
                if (methodChanged &&
                    (consent & BreakpointEditConsent.MethodChange) == 0)
                {
                    return BreakpointEditDecisionStatus.ConsentRequired;
                }
            }
            if (patch.Target != null)
            {
                if (!TryTarget(patch.Target, out target))
                {
                    return BreakpointEditDecisionStatus.TargetRefused;
                }
                targetChanged = !originalTarget.Equals(target);
                if (ReplayDestination.IsScopedIpv6(target))
                {
                    return BreakpointEditDecisionStatus.TargetRefused;
                }
            }
            if (!context.RequestBeforeAutoResponder &&
                (methodChanged || targetChanged))
            {
                return BreakpointEditDecisionStatus.TargetRefused;
            }
            if (patch.Method != null)
            {
                request.Method = patch.Method;
            }
            if (patch.Target != null)
            {
                bool originChanged = !SameOrigin(originalTarget, target);
                if (originChanged && (consent & BreakpointEditConsent.OriginChange) == 0)
                {
                    return BreakpointEditDecisionStatus.ConsentRequired;
                }
                if (context.Plan.Scope == BreakpointTargetScope.LoopbackOnly &&
                    (!IPAddress.TryParse(target.IdnHost, out IPAddress address) ||
                        !IPAddress.IsLoopback(address)))
                {
                    return BreakpointEditDecisionStatus.TargetRefused;
                }
                string host = HostHeader(target);
                if (!ValidHeader("Host", host))
                {
                    return BreakpointEditDecisionStatus.HeaderRefused;
                }
                request.Scheme = target.Scheme;
                request.Host = target.IdnHost;
                request.Port = target.Port;
                request.Path = target.PathAndQuery;
                request.Headers["Host"] = host;
                request.ContentHeaders.Remove("Host");
                if (originChanged && SetsCredential(patch.Headers))
                {
                    return BreakpointEditDecisionStatus.HeaderRefused;
                }
            }

            BreakpointEditDecisionStatus status = ApplyHeaders(
                request,
                patch.Headers,
                RequestForbiddenHeaders);
            if (status != BreakpointEditDecisionStatus.Accepted)
            {
                return status;
            }
            if (!SameOrigin(originalTarget, target))
            {
                RemoveCredentials(request);
            }
            status = ApplyBody(request, patch.Body);
            if (status != BreakpointEditDecisionStatus.Accepted)
            {
                return status;
            }
            request.UnknownLengthBody = false;
            return BreakpointEditDecisionStatus.Accepted;
        }

        private static BreakpointEditDecisionStatus ApplyResponsePatch(
            BreakpointResponsePatch patch,
            string clientMethod,
            string clientVersion,
            ServerResponse response)
        {
            if (patch == null || response == null)
            {
                return BreakpointEditDecisionStatus.InvalidPatch;
            }
            if (patch.Reason != null && !ClientSupportsReasonPhrase(clientVersion))
            {
                return BreakpointEditDecisionStatus.Prohibited;
            }
            if (!int.TryParse(
                    response.Status,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out int originalStatus))
            {
                return BreakpointEditDecisionStatus.InvalidPatch;
            }
            if (patch.StatusCode.HasValue)
            {
                if (patch.StatusCode.Value is < 200 or > 599)
                {
                    return BreakpointEditDecisionStatus.InvalidPatch;
                }
                if (patch.StatusCode.Value != originalStatus &&
                    (HttpContentRules.StatusForbidsContent(originalStatus) ||
                        HttpContentRules.StatusForbidsContent(patch.StatusCode.Value)))
                {
                    return BreakpointEditDecisionStatus.InvalidPatch;
                }
                response.Status = patch.StatusCode.Value.ToString(CultureInfo.InvariantCulture);
            }
            int effectiveStatus = patch.StatusCode ?? originalStatus;
            if (patch.Reason != null)
            {
                if (!RequestReplayDraft.IsSendableHeaderValue(patch.Reason))
                {
                    return BreakpointEditDecisionStatus.InvalidPatch;
                }
                response.StatusDescription = patch.Reason;
            }
            BreakpointEditDecisionStatus status = ApplyHeaders(
                response,
                patch.Headers,
                ResponseForbiddenHeaders);
            if (status != BreakpointEditDecisionStatus.Accepted)
            {
                return status;
            }
            if (patch.Trailers != null &&
                (!SupportsEditedTrailers(clientVersion, response.Version) ||
                    !HttpContentRules.ResponseMayCarryContent(clientMethod, effectiveStatus)))
            {
                return BreakpointEditDecisionStatus.HeaderRefused;
            }
            status = ApplyTrailers(response, patch.Trailers);
            if (status != BreakpointEditDecisionStatus.Accepted)
            {
                return status;
            }
            if (patch.Body != null)
            {
                if (!HttpContentRules.ResponseMayCarryContent(clientMethod, effectiveStatus))
                {
                    return BreakpointEditDecisionStatus.InvalidPatch;
                }
            }
            return ApplyBody(response, patch.Body);
        }

        private static BreakpointEditDecisionStatus ApplyHeaders(
            BaseRequestResponse message,
            BreakpointHeaderPatch patch,
            IReadOnlySet<string> forbidden)
        {
            if (patch == null)
            {
                return BreakpointEditDecisionStatus.Accepted;
            }
            var affected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in patch.Remove ?? Array.Empty<string>())
            {
                if (!ValidHeader(name, string.Empty) ||
                    forbidden.Contains(name) ||
                    !affected.Add(name))
                {
                    return BreakpointEditDecisionStatus.HeaderRefused;
                }
            }
            foreach (BreakpointHeaderValue header in patch.Set ?? Array.Empty<BreakpointHeaderValue>())
            {
                if (header == null || forbidden.Contains(header.Name) ||
                    !affected.Add(header.Name) ||
                    header.Values.IsDefaultOrEmpty ||
                    header.Values.Any(value => !ValidHeader(header.Name, value)))
                {
                    return BreakpointEditDecisionStatus.HeaderRefused;
                }
            }

            Dictionary<string, HeaderValues> headers = HeaderMap(message.Headers, message.ContentHeaders);
            foreach (string name in patch.Remove ?? Array.Empty<string>())
            {
                headers.Remove(name);
            }
            foreach (BreakpointHeaderValue header in patch.Set ?? Array.Empty<BreakpointHeaderValue>())
            {
                headers[header.Name] = new(header.Name, header.Values.ToArray());
            }
            Populate(message, headers.Values);
            return BreakpointEditDecisionStatus.Accepted;
        }

        private static BreakpointEditDecisionStatus ApplyTrailers(
            ServerResponse response,
            BreakpointHeaderPatch patch)
        {
            if (patch == null)
            {
                return BreakpointEditDecisionStatus.Accepted;
            }
            Dictionary<string, HeaderValues> trailers = HeaderMap(response.Trailers);
            var affected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in patch.Remove ?? Array.Empty<string>())
            {
                if (!ValidHeader(name, string.Empty) ||
                    !ProxyHeaderUtilities.IsAllowedTrailerField(name) ||
                    !affected.Add(name))
                {
                    return BreakpointEditDecisionStatus.HeaderRefused;
                }
                trailers.Remove(name);
            }
            foreach (BreakpointHeaderValue header in patch.Set ?? Array.Empty<BreakpointHeaderValue>())
            {
                if (header == null ||
                    !ProxyHeaderUtilities.IsAllowedTrailerField(header.Name) ||
                    !affected.Add(header.Name) ||
                    header.Values.IsDefaultOrEmpty ||
                    header.Values.Any(value => !ValidHeader(header.Name, value)))
                {
                    return BreakpointEditDecisionStatus.HeaderRefused;
                }
                trailers[header.Name] = new(header.Name, header.Values.ToArray());
            }
            var replacement = new HeaderCollection();
            foreach (HeaderValues header in trailers.Values)
            {
                foreach (string value in header.Values)
                {
                    replacement.Add(header.Name, value);
                }
            }
            response.Trailers.ReplaceWith(replacement);
            return BreakpointEditDecisionStatus.Accepted;
        }

        private static BreakpointEditDecisionStatus ApplyBody(
            BaseRequestResponse message,
            BreakpointBodyPatch patch)
        {
            if (patch == null)
            {
                return BreakpointEditDecisionStatus.Accepted;
            }
            if (patch.Bytes == null ||
                (patch.OmitContentType &&
                    patch.MediaType != null) ||
                (!patch.OmitContentType &&
                    (string.IsNullOrWhiteSpace(patch.MediaType) ||
                        !ValidHeader("Content-Type", patch.MediaType))))
            {
                return BreakpointEditDecisionStatus.RepresentationRefused;
            }
            Dictionary<string, HeaderValues> headers = HeaderMap(message.Headers, message.ContentHeaders);
            headers.Remove("Content-Length");
            headers.Remove("Transfer-Encoding");
            if (patch.OmitContentType)
            {
                headers.Remove("Content-Type");
            }
            else
            {
                headers["Content-Type"] = new("Content-Type", [patch.MediaType]);
            }
            if (headers.ContainsKey("Content-Range"))
            {
                return BreakpointEditDecisionStatus.RepresentationRefused;
            }
            if (patch.Representation == BreakpointBodyRepresentation.Identity)
            {
                if (patch.ContentEncoding != null || headers.ContainsKey("Content-Encoding"))
                {
                    return BreakpointEditDecisionStatus.RepresentationRefused;
                }
            }
            else if (patch.Representation == BreakpointBodyRepresentation.Raw)
            {
                if (string.IsNullOrWhiteSpace(patch.ContentEncoding) ||
                    !headers.TryGetValue("Content-Encoding", out HeaderValues encoding) ||
                    encoding.Values.Count != 1 ||
                    !encoding.Values[0].Equals(patch.ContentEncoding, StringComparison.OrdinalIgnoreCase))
                {
                    return BreakpointEditDecisionStatus.RepresentationRefused;
                }
            }
            else
            {
                return BreakpointEditDecisionStatus.RepresentationRefused;
            }
            Populate(message, headers.Values);
            message.BodyBytes = (byte[])patch.Bytes.Clone();
            return BreakpointEditDecisionStatus.Accepted;
        }

        private static Dictionary<string, HeaderValues> HeaderMap(params HeaderCollection[] collections)
        {
            var headers = new Dictionary<string, HeaderValues>(StringComparer.OrdinalIgnoreCase);
            foreach (HeaderCollection collection in collections)
            {
                foreach (KeyValuePair<string, IEnumerable<string>> header in collection)
                {
                    headers[header.Key] = new(header.Key, header.Value.ToList());
                }
            }
            return headers;
        }

        private static void Populate(BaseRequestResponse message, IEnumerable<HeaderValues> headers)
        {
            var general = new HeaderCollection();
            var content = new HeaderCollection();
            foreach (HeaderValues header in headers)
            {
                HeaderCollection destination = ProxyHeaderUtilities.IsContentHeader(header.Name)
                    ? content
                    : general;
                foreach (string value in header.Values)
                {
                    destination.Add(header.Name, value);
                }
            }
            message.Headers = general;
            message.ContentHeaders = content;
        }

        private static ClientRequest RequestFrom(BreakpointMessageSnapshot snapshot)
        {
            Uri target = new(snapshot.Target, UriKind.Absolute);
            var request = new ClientRequest
            {
                Version = snapshot.Version,
                Method = snapshot.Method,
                Scheme = target.Scheme,
                Host = target.IdnHost,
                Port = target.Port,
                Path = target.PathAndQuery,
                BodyBytes = snapshot.Body.ToArray(),
            };
            Populate(request, snapshot.Headers.Select(HeaderValues.From));
            return request;
        }

        private static ServerResponse ResponseFrom(BreakpointMessageSnapshot snapshot)
        {
            if (snapshot == null)
            {
                return null;
            }
            var response = new ServerResponse
            {
                Version = snapshot.Version,
                Status = snapshot.StatusCode?.ToString(CultureInfo.InvariantCulture),
                StatusDescription = snapshot.Reason,
                BodyBytes = snapshot.Body.ToArray(),
            };
            Populate(response, snapshot.Headers.Select(HeaderValues.From));
            foreach (BreakpointHeaderValue header in snapshot.Trailers)
            {
                foreach (string value in header.Values)
                {
                    response.Trailers.Add(header.Name, value);
                }
            }
            return response;
        }

        private static BreakpointMessageSnapshot Snapshot(ClientRequest request, Uri target) =>
            new(
                request.Version,
                request.Method,
                target.AbsoluteUri,
                null,
                null,
                SnapshotHeaders(request.Headers, request.ContentHeaders),
                ImmutableArray<BreakpointHeaderValue>.Empty,
                ImmutableArray.CreateRange(request.BodyBytes));

        private static BreakpointMessageSnapshot Snapshot(ServerResponse response) =>
            response == null
                ? null
                : new(
                    response.Version,
                    null,
                    null,
                    int.Parse(response.Status, CultureInfo.InvariantCulture),
                    response.StatusDescription,
                    SnapshotHeaders(response.Headers, response.ContentHeaders),
                    SnapshotHeaders(response.Trailers),
                    ImmutableArray.CreateRange(response.BodyBytes));

        private static ImmutableArray<BreakpointHeaderValue> SnapshotHeaders(
            params HeaderCollection[] collections)
        {
            var values = ImmutableArray.CreateBuilder<BreakpointHeaderValue>();
            foreach (HeaderCollection collection in collections)
            {
                foreach (KeyValuePair<string, IEnumerable<string>> header in collection)
                {
                    values.Add(new(header.Key, ImmutableArray.CreateRange(header.Value)));
                }
            }
            return values.ToImmutable();
        }

        private static bool TryTarget(string value, out Uri target)
        {
            target = null;
            return !HasLineBreak(value) &&
                Uri.TryCreate(value, UriKind.Absolute, out target) &&
                (target.Scheme == Uri.UriSchemeHttp ||
                    target.Scheme == Uri.UriSchemeHttps) &&
                string.IsNullOrEmpty(target.UserInfo) &&
                string.IsNullOrEmpty(target.Fragment);
        }

        private static bool SameOrigin(Uri left, Uri right) =>
            left.Scheme.Equals(right.Scheme, StringComparison.OrdinalIgnoreCase) &&
            left.IdnHost.Equals(right.IdnHost, StringComparison.OrdinalIgnoreCase) &&
            left.Port == right.Port;

        private static string HostHeader(Uri target)
        {
            string host = target.HostNameType == UriHostNameType.IPv6
                ? target.Host
                : target.IdnHost;
            return target.IsDefaultPort
                ? host
                : $"{host}:{target.Port.ToString(CultureInfo.InvariantCulture)}";
        }

        private static bool HasScopedTarget(
            BreakpointRequestPatch patch)
        {
            if (patch?.Target == null ||
                !TryTarget(patch.Target, out Uri target))
            {
                return false;
            }
            return ReplayDestination.IsScopedIpv6(target);
        }

        private static Uri RequestUri(ClientRequest request)
        {
            string path = request.Path ?? "/";
            string query = string.Empty;
            int separator = path.IndexOf('?');
            if (separator >= 0)
            {
                query = path[(separator + 1)..];
                path = path[..separator];
            }
            return new UriBuilder(request.Scheme, request.Host, request.Port, path)
            {
                Query = query,
            }.Uri;
        }

        private static bool SetsCredential(BreakpointHeaderPatch patch) =>
            patch?.Set?.Any(header =>
                header != null && CredentialHeaders.Contains(header.Name)) == true;

        private static void RemoveCredentials(ClientRequest request)
        {
            foreach (string name in CredentialHeaders)
            {
                request.Headers.Remove(name);
                request.ContentHeaders.Remove(name);
            }
        }

        private static bool ValidHeader(string name, string value) =>
            RequestReplayDraft.IsValidHeader(name, value) &&
            RequestReplayDraft.IsSendableHeaderValue(value);

        private static bool ValidToken(string value) =>
            RequestReplayDraft.IsValidHeader(value, string.Empty);

        private static bool HasLineBreak(string value) =>
            value != null && value.AsSpan().ContainsAny('\r', '\n');

        private static bool ClientSupportsReasonPhrase(string version) =>
            version == null ||
            !version.StartsWith("HTTP/2", StringComparison.OrdinalIgnoreCase) &&
            !version.StartsWith("HTTP/3", StringComparison.OrdinalIgnoreCase);

        private static bool IsHead(string method) =>
            string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase);

        private static bool SupportsEditedTrailers(
            string clientVersion,
            string responseVersion) =>
            !string.Equals(clientVersion, "HTTP/1.0", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(responseVersion, "HTTP/1.0", StringComparison.OrdinalIgnoreCase);

        private static OperationResult<BreakpointEditDecisionResult> Refused(
            OperationOutcome outcome,
            BreakpointEditDecisionStatus status,
            BreakpointPauseSnapshot original = null,
            OperationDiagnostic diagnostic = null) =>
            new(
                outcome,
                new(status, original, null, null),
                [diagnostic ?? Diagnostic(status)]);

        internal static OperationOutcome Outcome(BreakpointEditDecisionStatus status) =>
            status switch
            {
                BreakpointEditDecisionStatus.Accepted => OperationOutcome.Succeeded,
                BreakpointEditDecisionStatus.StaleIdentity or
                BreakpointEditDecisionStatus.NotPending or
                BreakpointEditDecisionStatus.BudgetExceeded => OperationOutcome.Conflict,
                BreakpointEditDecisionStatus.RunEnded => OperationOutcome.PrerequisiteMissing,
                BreakpointEditDecisionStatus.NotMade => OperationOutcome.Cancelled,
                _ => OperationOutcome.InvalidInput,
            };

        internal static OperationDiagnostic Diagnostic(BreakpointEditDecisionStatus status)
        {
            (string code, string message) = status switch
            {
                BreakpointEditDecisionStatus.StaleIdentity =>
                    (StaleIdentityCode, "The pause identity is stale."),
                BreakpointEditDecisionStatus.NotPending =>
                    (NotPendingCode, "The request is no longer paused."),
                BreakpointEditDecisionStatus.RunEnded =>
                    (RunEndedCode, "The capture that paused the request is no longer running."),
                BreakpointEditDecisionStatus.NotMade =>
                    (CancelledCode, "The edit was cancelled before commit."),
                BreakpointEditDecisionStatus.ConsentRequired =>
                    (ConsentRequiredCode, "The method or origin change requires explicit operator consent."),
                BreakpointEditDecisionStatus.BudgetExceeded =>
                    (BudgetExceededCode, "The edit exceeds the breakpoint run's retained-data limit."),
                BreakpointEditDecisionStatus.TargetRefused =>
                    (TargetRefusedCode, "The edited request target or method is not allowed."),
                BreakpointEditDecisionStatus.HeaderRefused =>
                    (HeaderRefusedCode, "The edited headers are not allowed."),
                BreakpointEditDecisionStatus.RepresentationRefused =>
                    (RepresentationRefusedCode, "The replacement body representation is ambiguous or incompatible."),
                BreakpointEditDecisionStatus.ManagedReplayRefused =>
                    (ManagedReplayRefusedCode, "The edit would change the managed replay route."),
                BreakpointEditDecisionStatus.Prohibited =>
                    (ProhibitedCode, "The client-facing protocol prohibits a reason phrase."),
                _ => (InvalidPatchCode, "The breakpoint patch is invalid for this pause."),
            };
            return new(code, OperationDiagnosticSeverity.Error, message);
        }

        private sealed record HeaderValues(string Name, IReadOnlyList<string> Values)
        {
            internal static HeaderValues From(BreakpointHeaderValue header) =>
                new(header.Name, header.Values.ToArray());
        }

        private static readonly IReadOnlySet<string> CredentialHeaders =
            new HashSet<string>(
                ["Authorization", "Cookie", "Cookie2", "Proxy-Authorization"],
                StringComparer.OrdinalIgnoreCase);

        private static readonly IReadOnlySet<string> RequestForbiddenHeaders =
            new HashSet<string>(
                [
                    "Host",
                    "Content-Length",
                    "Transfer-Encoding",
                    "Connection",
                    "Upgrade",
                    "TE",
                    "Keep-Alive",
                    "Proxy-Connection",
                    "Trailer",
                    "Via",
                    "Proxy-Authorization",
                ],
                StringComparer.OrdinalIgnoreCase);

        private static readonly IReadOnlySet<string> ResponseForbiddenHeaders =
            new HashSet<string>(
                [
                    "Content-Length",
                    "Transfer-Encoding",
                    "Connection",
                    "Upgrade",
                    "TE",
                    "Keep-Alive",
                    "Proxy-Connection",
                    "Trailer",
                    "Via",
                    "Proxy-Authorization",
                ],
                StringComparer.OrdinalIgnoreCase);
    }
}
