// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using XMAT.DataAbstractionLayer;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Operations.Captures
{
    internal enum BreakpointBodyRepresentation { Identity, Raw }

    [Flags]
    internal enum BreakpointEditConsent
    {
        None = 0,
        MethodChange = 1,
        OriginChange = 2,
    }

    internal enum BreakpointEditActor { Desktop, Cli }
    internal enum BreakpointEditCommitPhase { ValidatedBeforeCoordinatorLock }

    internal enum BreakpointEditDecisionStatus
    {
        NotMade,
        Accepted,
        StaleIdentity,
        NotPending,
        RunEnded,
        InvalidPatch,
        ConsentRequired,
        BudgetExceeded,
        TargetRefused,
        HeaderRefused,
        RepresentationRefused,
        ManagedReplayRefused,
        Prohibited,
    }

    internal sealed record BreakpointCaptureIdentity
    {
        internal BreakpointCaptureIdentity(Guid captureId, long captureEpoch)
        {
            if (captureId == Guid.Empty)
            {
                throw new ArgumentException("The capture ID is required.", nameof(captureId));
            }
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(captureEpoch);
            CaptureId = captureId;
            CaptureEpoch = captureEpoch;
        }

        internal Guid CaptureId { get; }
        internal long CaptureEpoch { get; }
    }

    internal sealed record BreakpointPauseIdentity(
        Guid CaptureId,
        long CaptureEpoch,
        Guid RunId,
        long OperatorGeneration,
        Guid PauseId,
        long Revision);

    internal sealed record BreakpointHeaderValue(
        string Name,
        ImmutableArray<string> Values);

    internal sealed record BreakpointHeaderPatch(
        IReadOnlyList<string> Remove,
        IReadOnlyList<BreakpointHeaderValue> Set);

    internal sealed record BreakpointBodyPatch(
        byte[] Bytes,
        BreakpointBodyRepresentation Representation,
        string MediaType,
        string ContentEncoding = null,
        bool OmitContentType = false);

    internal sealed record BreakpointRequestPatch(
        string Method = null,
        string Target = null,
        BreakpointHeaderPatch Headers = null,
        BreakpointBodyPatch Body = null);

    internal sealed record BreakpointResponsePatch(
        int? StatusCode = null,
        string Reason = null,
        BreakpointHeaderPatch Headers = null,
        BreakpointHeaderPatch Trailers = null,
        BreakpointBodyPatch Body = null);

    internal sealed record BreakpointPatch(
        BreakpointRequestPatch Request = null,
        BreakpointResponsePatch Response = null);

    internal sealed record BreakpointMessageSnapshot(
        string Version,
        string Method,
        string Target,
        int? StatusCode,
        string Reason,
        ImmutableArray<BreakpointHeaderValue> Headers,
        ImmutableArray<BreakpointHeaderValue> Trailers,
        ImmutableArray<byte> Body);

    internal sealed record BreakpointPauseSnapshot(
        BreakpointPauseIdentity Identity,
        BreakpointStage Stage,
        EgressProvenance Provenance,
        BreakpointMessageSnapshot Request,
        BreakpointMessageSnapshot Response,
        long RetainedBytes,
        long AvailableReplacementBytes)
    {
        internal bool RequestDestinationScopedIpv6 { get; init; }
    }

    internal sealed record BreakpointEditEvidence(
        BreakpointStage Stage,
        BreakpointEditActor Actor,
        BreakpointPauseSnapshot Original,
        BreakpointPauseSnapshot Effective)
    {
        internal string Provenance => Original.Provenance.ToStoredValue();
    }

    internal sealed record BreakpointEditTarget(
        BreakpointOperator Operator,
        BreakpointCaptureIdentity Capture)
    {
        internal Guid CaptureId => Capture.CaptureId;
        internal long CaptureEpoch => Capture.CaptureEpoch;
    }

    internal sealed record BreakpointPauseSnapshotRequest(
        BreakpointEditTarget Target,
        BreakpointPauseIdentity Identity);

    internal sealed record BreakpointEditDecisionRequest(
        BreakpointEditTarget Target,
        BreakpointPauseIdentity Identity,
        BreakpointPatch Patch,
        BreakpointEditConsent Consent,
        BreakpointEditActor Actor);

    internal sealed record BreakpointEditDecisionResult(
        BreakpointEditDecisionStatus Status,
        BreakpointPauseSnapshot Original,
        BreakpointPauseSnapshot Effective,
        BreakpointEditEvidence Evidence);

    internal sealed record BreakpointEditContext(
        BreakpointPauseSnapshot Original,
        BreakpointPlan Plan,
        bool RequestBeforeAutoResponder,
        string ClientMethod,
        bool RequestDestinationScopedIpv6,
        Func<ClientRequest, Uri, BreakpointEditDecisionStatus?> TransportValidator,
        Func<ClientRequest, BreakpointEditDecisionStatus?> CaptureValidator);

    internal sealed record BreakpointEditCandidate(
        ClientRequest Request,
        ServerResponse Response,
        BreakpointPauseSnapshot Effective,
        BreakpointEditEvidence Evidence,
        long ReplacementBytes,
        long TemporaryBytes);

    internal sealed record BreakpointEditCommit(
        BreakpointEditDecisionStatus Status,
        BreakpointPauseSnapshot Original,
        BreakpointPauseSnapshot Effective,
        BreakpointEditEvidence Evidence,
        Action Notify);

    internal static class BreakpointEditEvidenceFields
    {
        internal const string Stage = WebProxyCaptureSchema.BreakpointEditStage;
        internal const string Actor = WebProxyCaptureSchema.BreakpointEditActor;
        internal const string Provenance = WebProxyCaptureSchema.BreakpointEditProvenance;
        internal const string OriginalRequestMethod = WebProxyCaptureSchema.BreakpointOriginalRequestMethod;
        internal const string EffectiveRequestMethod = WebProxyCaptureSchema.BreakpointEffectiveRequestMethod;
        internal const string OriginalRequestTarget = WebProxyCaptureSchema.BreakpointOriginalRequestTarget;
        internal const string EffectiveRequestTarget = WebProxyCaptureSchema.BreakpointEffectiveRequestTarget;
        internal const string OriginalRequestHeaders = WebProxyCaptureSchema.BreakpointOriginalRequestHeaders;
        internal const string EffectiveRequestHeaders = WebProxyCaptureSchema.BreakpointEffectiveRequestHeaders;
        internal const string OriginalRequestBody = WebProxyCaptureSchema.BreakpointOriginalRequestBody;
        internal const string EffectiveRequestBody = WebProxyCaptureSchema.BreakpointEffectiveRequestBody;
        internal const string OriginalResponseStatus = WebProxyCaptureSchema.BreakpointOriginalResponseStatus;
        internal const string EffectiveResponseStatus = WebProxyCaptureSchema.BreakpointEffectiveResponseStatus;
        internal const string OriginalResponseReason = WebProxyCaptureSchema.BreakpointOriginalResponseReason;
        internal const string EffectiveResponseReason = WebProxyCaptureSchema.BreakpointEffectiveResponseReason;
        internal const string OriginalResponseHeaders = WebProxyCaptureSchema.BreakpointOriginalResponseHeaders;
        internal const string EffectiveResponseHeaders = WebProxyCaptureSchema.BreakpointEffectiveResponseHeaders;
        internal const string OriginalResponseTrailers = WebProxyCaptureSchema.BreakpointOriginalResponseTrailers;
        internal const string EffectiveResponseTrailers = WebProxyCaptureSchema.BreakpointEffectiveResponseTrailers;
        internal const string OriginalResponseBody = WebProxyCaptureSchema.BreakpointOriginalResponseBody;
        internal const string EffectiveResponseBody = WebProxyCaptureSchema.BreakpointEffectiveResponseBody;
    }

    internal static class BreakpointEditCaptureProjection
    {
        internal static IReadOnlyDictionary<string, string> RequestFields(
            BreakpointEditEvidence evidence)
        {
            BreakpointMessageSnapshot request = evidence.Effective.Request;
            Uri target = new(request.Target, UriKind.Absolute);
            return new Dictionary<string, string>
            {
                [WebServiceCaptureMethod.FieldKey_RequestScheme] = target.Scheme,
                [WebServiceCaptureMethod.FieldKey_RequestHost] = target.IdnHost,
                [WebServiceCaptureMethod.FieldKey_RequestPort] =
                    target.Port.ToString(CultureInfo.InvariantCulture),
                [WebServiceCaptureMethod.FieldKey_RequestMethod] = request.Method,
                [WebServiceCaptureMethod.FieldKey_RequestPath] = target.PathAndQuery,
                [WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders] =
                    $"{request.Method} {target.PathAndQuery} {request.Version}\r\n" +
                    HeaderText(request.Headers) +
                    "\r\n",
                [WebServiceCaptureMethod.FieldKey_RequestBody] =
                    Convert.ToBase64String(request.Body.AsSpan()),
            };
        }

        internal static IReadOnlyDictionary<string, string> EvidenceFields(
            BreakpointEditEvidence evidence)
        {
            BreakpointMessageSnapshot request = evidence.Effective.Request;
            BreakpointMessageSnapshot originalResponse = evidence.Original.Response;
            BreakpointMessageSnapshot effectiveResponse = evidence.Effective.Response;
            return new Dictionary<string, string>
            {
                [BreakpointEditEvidenceFields.Stage] = evidence.Stage.ToString(),
                [BreakpointEditEvidenceFields.Actor] = evidence.Actor.ToString(),
                [BreakpointEditEvidenceFields.Provenance] = evidence.Provenance,
                [BreakpointEditEvidenceFields.OriginalRequestMethod] =
                    evidence.Original.Request.Method,
                [BreakpointEditEvidenceFields.EffectiveRequestMethod] = request.Method,
                [BreakpointEditEvidenceFields.OriginalRequestTarget] =
                    evidence.Original.Request.Target,
                [BreakpointEditEvidenceFields.EffectiveRequestTarget] = request.Target,
                [BreakpointEditEvidenceFields.OriginalRequestHeaders] =
                    HeaderText(evidence.Original.Request.Headers),
                [BreakpointEditEvidenceFields.EffectiveRequestHeaders] =
                    HeaderText(request.Headers),
                [BreakpointEditEvidenceFields.OriginalRequestBody] =
                    Convert.ToBase64String(evidence.Original.Request.Body.AsSpan()),
                [BreakpointEditEvidenceFields.EffectiveRequestBody] =
                    Convert.ToBase64String(request.Body.AsSpan()),
                [BreakpointEditEvidenceFields.OriginalResponseStatus] =
                    Status(originalResponse),
                [BreakpointEditEvidenceFields.EffectiveResponseStatus] =
                    Status(effectiveResponse),
                [BreakpointEditEvidenceFields.OriginalResponseReason] =
                    originalResponse?.Reason ?? string.Empty,
                [BreakpointEditEvidenceFields.EffectiveResponseReason] =
                    effectiveResponse?.Reason ?? string.Empty,
                [BreakpointEditEvidenceFields.OriginalResponseHeaders] =
                    HeaderText(originalResponse?.Headers ??
                        ImmutableArray<BreakpointHeaderValue>.Empty),
                [BreakpointEditEvidenceFields.EffectiveResponseHeaders] =
                    HeaderText(effectiveResponse?.Headers ??
                        ImmutableArray<BreakpointHeaderValue>.Empty),
                [BreakpointEditEvidenceFields.OriginalResponseTrailers] =
                    HeaderText(originalResponse?.Trailers ??
                        ImmutableArray<BreakpointHeaderValue>.Empty),
                [BreakpointEditEvidenceFields.EffectiveResponseTrailers] =
                    HeaderText(effectiveResponse?.Trailers ??
                        ImmutableArray<BreakpointHeaderValue>.Empty),
                [BreakpointEditEvidenceFields.OriginalResponseBody] =
                    Body(originalResponse),
                [BreakpointEditEvidenceFields.EffectiveResponseBody] =
                    Body(effectiveResponse),
            };
        }

        internal static ResponseIntervention InterventionFor(
            BreakpointEditEvidence evidence,
            ResponseIntervention intervention)
        {
            if (evidence == null ||
                intervention.Kind == ResponseInterventionKind.Unknown)
            {
                return intervention;
            }
            if (evidence.Stage == BreakpointStage.Request)
            {
                return intervention.Kind == ResponseInterventionKind.None
                    ? ResponseIntervention.BreakpointEdited
                    : intervention;
            }
            return intervention.Kind is
                ResponseInterventionKind.None or
                ResponseInterventionKind.AutoResponder or
                ResponseInterventionKind.AutoResponderMiss
                    ? ResponseIntervention.BreakpointEdited
                    : intervention;
        }

        private static string Status(BreakpointMessageSnapshot message) =>
            message?.StatusCode?.ToString(CultureInfo.InvariantCulture) ??
            string.Empty;

        private static string Body(BreakpointMessageSnapshot message) =>
            message == null
                ? string.Empty
                : Convert.ToBase64String(message.Body.AsSpan());

        private static string HeaderText(IEnumerable<BreakpointHeaderValue> headers)
        {
            var text = new StringBuilder();
            foreach (BreakpointHeaderValue header in headers)
            {
                foreach (string value in header.Values)
                {
                    text.Append(header.Name)
                        .Append(": ")
                        .Append(value)
                        .Append("\r\n");
                }
            }
            return text.ToString();
        }
    }

    internal static class BreakpointEditBudget
    {
        internal static long Charge(BreakpointMessageSnapshot message)
        {
            if (message == null)
            {
                return 0;
            }
            try
            {
                long charge = checked(
                    2048L +
                    message.Body.Length +
                    2L * (
                        Length(message.Version) +
                        Length(message.Method) +
                        Length(message.Target) +
                        Length(message.Reason)));
                charge = checked(charge + HeaderCharge(message.Headers));
                return checked(charge + HeaderCharge(message.Trailers));
            }
            catch (OverflowException)
            {
                return long.MaxValue;
            }

            static long Length(string value) => value?.Length ?? 0;

            static long HeaderCharge(IEnumerable<BreakpointHeaderValue> headers)
            {
                long charge = 0;
                foreach (BreakpointHeaderValue header in headers)
                {
                    charge = checked(charge + 160L + 2L * Length(header.Name));
                    foreach (string value in header.Values)
                    {
                        charge = checked(charge + 48L + 2L * Length(value));
                    }
                }
                return charge;
            }
        }

        internal static bool Fits(
            long original,
            long snapshot,
            long replacement,
            long temporary) =>
            FitsWithin(
                BreakpointCoordinator.MaximumRetainedBytes,
                original,
                snapshot,
                replacement,
                temporary);

        internal static bool FitsWithin(
            long limit,
            long original,
            long snapshot,
            long replacement,
            long temporary)
        {
            if (limit < 0 || original < 0 || snapshot < 0 || replacement < 0 || temporary < 0)
            {
                return false;
            }
            try
            {
                return checked(original + snapshot + replacement + temporary) <= limit;
            }
            catch (OverflowException)
            {
                return false;
            }
        }
    }
}
