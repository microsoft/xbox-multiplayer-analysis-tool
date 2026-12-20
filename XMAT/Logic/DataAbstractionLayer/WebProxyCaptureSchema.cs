// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using XMAT.Operations.Processes;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;

namespace XMAT.DataAbstractionLayer
{
    // What is known about whether a session's stored header lines are all that its messages had, as the
    // HeadersUninspectable column and the x-xmat-headers-uninspectable SAZ flag store it. A sanitized export inspects an
    // unknown history as it is and reports it, and leaves an uninspectable session's pair out.
    internal enum HeaderProvenance
    {
        // Nothing recorded it, as in a capture or archive written before XMAT did: earlier processing may have dropped
        // header lines without a trace.
        Unknown = -1,

        // XMAT recorded no loss when it stored the headers. This doesn't prove that nothing was lost before that.
        NoKnownLoss = 0,

        // An import left header lines out or couldn't trust how they were encoded.
        Uninspectable = 1,
    }

    internal enum ResponseInterventionKind
    {
        Unknown = -1,
        None = 0,
        AutoResponder = 1,
        ProxyGenerated = 2,
        AutoResponderMiss = 3,
        BreakpointAborted = 4,
        BreakpointExpired = 5,
        BreakpointLimit = 6,
        AutoResponderDrop = 7,
        AutoResponderReset = 8,

        // The desktop could no longer show the capture's pauses, so XMAT closed the request without a response.
        BreakpointRevoked = 9,

        // Managed replay policy refused forwarding and answered locally.
        ManagedReplayRefused = 10,

        // A local operator committed a breakpoint edit before releasing the message.
        BreakpointEdited = 11,
    }

    internal enum EgressProvenance
    {
        Unknown = -1,
        NotForwarded = 0,
        Direct = 1,
        Upstream = 2,
    }

    internal static class EgressProvenanceStorage
    {
        internal static string ToStoredValue(this EgressProvenance provenance) => provenance switch
        {
            EgressProvenance.NotForwarded => "not-forwarded",
            EgressProvenance.Direct => "direct",
            EgressProvenance.Upstream => "upstream",
            _ => string.Empty,
        };

        internal static EgressProvenance ParseStoredValue(string value) => value switch
        {
            "not-forwarded" => EgressProvenance.NotForwarded,
            "direct" => EgressProvenance.Direct,
            "upstream" => EgressProvenance.Upstream,
            _ => EgressProvenance.Unknown,
        };
    }

    internal readonly record struct ResponseIntervention(
        ResponseInterventionKind Kind,
        Guid? RuleId = null)
    {
        internal static ResponseIntervention Unknown => new(ResponseInterventionKind.Unknown);
        internal static ResponseIntervention None => new(ResponseInterventionKind.None);
        internal static ResponseIntervention ProxyGenerated => new(ResponseInterventionKind.ProxyGenerated);
        internal static ResponseIntervention AutoResponderMiss => new(ResponseInterventionKind.AutoResponderMiss);
        internal static ResponseIntervention BreakpointRevoked => new(ResponseInterventionKind.BreakpointRevoked);
        internal static ResponseIntervention ManagedReplayRefused => new(ResponseInterventionKind.ManagedReplayRefused);
        internal static ResponseIntervention BreakpointEdited => new(ResponseInterventionKind.BreakpointEdited);

        internal static ResponseIntervention ForAutoResponder(Guid ruleId) =>
            ruleId == Guid.Empty
                ? throw new ArgumentException("A responder rule ID is required.", nameof(ruleId))
                : new(ResponseInterventionKind.AutoResponder, ruleId);

        internal static ResponseIntervention ForAutoResponderDrop(Guid ruleId) =>
            ForAutoResponderAction(ruleId, ResponseInterventionKind.AutoResponderDrop);

        internal static ResponseIntervention ForAutoResponderReset(Guid ruleId) =>
            ForAutoResponderAction(ruleId, ResponseInterventionKind.AutoResponderReset);

        private static ResponseIntervention ForAutoResponderAction(Guid ruleId, ResponseInterventionKind kind) =>
            ruleId == Guid.Empty
                ? throw new ArgumentException("A responder rule ID is required.", nameof(ruleId))
                : new(kind, ruleId);

        internal string ToStoredValue() => Kind switch
        {
            ResponseInterventionKind.None => "none",
            ResponseInterventionKind.ProxyGenerated => "proxy-generated",
            ResponseInterventionKind.AutoResponderMiss => "auto-responder-miss",
            ResponseInterventionKind.BreakpointAborted => "breakpoint-aborted",
            ResponseInterventionKind.BreakpointExpired => "breakpoint-expired",
            ResponseInterventionKind.BreakpointLimit => "breakpoint-limit",
            ResponseInterventionKind.BreakpointRevoked => "breakpoint-revoked",
            ResponseInterventionKind.ManagedReplayRefused => "managed-replay-refused",
            ResponseInterventionKind.BreakpointEdited => "breakpoint-edited",
            ResponseInterventionKind.AutoResponder when RuleId is Guid ruleId && ruleId != Guid.Empty =>
                $"auto-responder:{ruleId:D}",
            ResponseInterventionKind.AutoResponderDrop when RuleId is Guid dropRuleId && dropRuleId != Guid.Empty =>
                $"auto-responder-drop:{dropRuleId:D}",
            ResponseInterventionKind.AutoResponderReset when RuleId is Guid resetRuleId && resetRuleId != Guid.Empty =>
                $"auto-responder-reset:{resetRuleId:D}",
            _ => string.Empty,
        };

        internal static ResponseIntervention ParseStoredValue(string value)
        {
            if (string.Equals(value, "none", StringComparison.Ordinal))
                return None;
            if (string.Equals(value, "proxy-generated", StringComparison.Ordinal))
                return ProxyGenerated;
            if (string.Equals(value, "auto-responder-miss", StringComparison.Ordinal))
                return AutoResponderMiss;
            if (value == "breakpoint-aborted") return new(ResponseInterventionKind.BreakpointAborted);
            if (value == "breakpoint-expired") return new(ResponseInterventionKind.BreakpointExpired);
            if (value == "breakpoint-limit") return new(ResponseInterventionKind.BreakpointLimit);
            if (value == "breakpoint-revoked") return BreakpointRevoked;
            if (value == "managed-replay-refused") return ManagedReplayRefused;
            if (value == "breakpoint-edited") return BreakpointEdited;
            const string AutoResponderPrefix = "auto-responder:";
            if (value != null &&
                value.StartsWith(AutoResponderPrefix, StringComparison.Ordinal) &&
                Guid.TryParseExact(value.AsSpan(AutoResponderPrefix.Length), "D", out Guid ruleId) &&
                ruleId != Guid.Empty)
                return ForAutoResponder(ruleId);
            const string AutoResponderDropPrefix = "auto-responder-drop:";
            if (value != null &&
                value.StartsWith(AutoResponderDropPrefix, StringComparison.Ordinal) &&
                Guid.TryParseExact(value.AsSpan(AutoResponderDropPrefix.Length), "D", out Guid dropRuleId) &&
                dropRuleId != Guid.Empty)
                return ForAutoResponderDrop(dropRuleId);
            const string AutoResponderResetPrefix = "auto-responder-reset:";
            if (value != null &&
                value.StartsWith(AutoResponderResetPrefix, StringComparison.Ordinal) &&
                Guid.TryParseExact(value.AsSpan(AutoResponderResetPrefix.Length), "D", out Guid resetRuleId) &&
                resetRuleId != Guid.Empty)
                return ForAutoResponderReset(resetRuleId);
            return Unknown;
        }
    }

    // Non-authoritative send/hop correlation; it carries no route token or permission.
    internal readonly record struct ManagedReplayProvenance
    {
        private const string SendPrefix = "send:";
        private const string HopPrefix = ";hop:";

        internal ManagedReplayProvenance(Guid sendId, int hop)
        {
            if (sendId == Guid.Empty)
            {
                throw new ArgumentException("A managed replay send has an identity.", nameof(sendId));
            }

            ArgumentOutOfRangeException.ThrowIfNegative(hop);
            SendId = sendId;
            Hop = hop;
        }

        internal Guid SendId { get; }

        internal int Hop { get; }

        internal const int MaximumStoredLength = 5 + 32 + 5 + 10;

        internal string ToStoredValue() =>
            string.Create(CultureInfo.InvariantCulture, $"{SendPrefix}{SendId:N}{HopPrefix}{Hop}");

        // Only ToStoredValue's exact canonical form is accepted.
        internal static bool TryParse(string value, out ManagedReplayProvenance provenance)
        {
            provenance = default;
            if (value == null || value.Length > MaximumStoredLength ||
                !value.StartsWith(SendPrefix, StringComparison.Ordinal))
            {
                return false;
            }

            int hopAt = value.IndexOf(HopPrefix, SendPrefix.Length, StringComparison.Ordinal);
            if (hopAt < 0 ||
                !Guid.TryParseExact(value.AsSpan(SendPrefix.Length, hopAt - SendPrefix.Length), "N", out Guid sendId) ||
                sendId == Guid.Empty ||
                !int.TryParse(
                    value.AsSpan(hopAt + HopPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int hop))
            {
                return false;
            }

            var candidate = new ManagedReplayProvenance(sendId, hop);
            if (!string.Equals(candidate.ToStoredValue(), value, StringComparison.Ordinal))
            {
                return false;
            }

            provenance = candidate;
            return true;
        }
    }

    internal static class WebProxyCaptureSchema
    {
        internal const string ClientProcessName = "ClientProcessName";
        internal const string ClientProcessId = "ClientProcessId";
        internal const string ClientProcessStartTime = "ClientProcessStartTime";
        internal const string ClientProcessStatus = "ClientProcessStatus";
        internal const string ResponseTrailers = "ResponseTrailers";
        internal const string ResponseBodyTruncatedAt = "ResponseBodyTruncatedAt";
        internal const string ResponseInterventionField = "ResponseIntervention";
        internal const string HeadersUninspectable = "HeadersUninspectable";
        internal const string ManagedReplay = "ManagedReplay";
        internal const string Egress = "Egress";
        internal const string HarMetadata = "HarMetadata";
        internal const string BreakpointEditStage = "BreakpointEditStage";
        internal const string BreakpointEditActor = "BreakpointEditActor";
        internal const string BreakpointEditProvenance = "BreakpointEditProvenance";
        internal const string BreakpointOriginalRequestMethod = "BreakpointOriginalRequestMethod";
        internal const string BreakpointEffectiveRequestMethod = "BreakpointEffectiveRequestMethod";
        internal const string BreakpointOriginalRequestTarget = "BreakpointOriginalRequestTarget";
        internal const string BreakpointEffectiveRequestTarget = "BreakpointEffectiveRequestTarget";
        internal const string BreakpointOriginalRequestHeaders = "BreakpointOriginalRequestHeaders";
        internal const string BreakpointEffectiveRequestHeaders = "BreakpointEffectiveRequestHeaders";
        internal const string BreakpointOriginalRequestBody = "BreakpointOriginalRequestBody";
        internal const string BreakpointEffectiveRequestBody = "BreakpointEffectiveRequestBody";
        internal const string BreakpointOriginalResponseStatus = "BreakpointOriginalResponseStatus";
        internal const string BreakpointEffectiveResponseStatus = "BreakpointEffectiveResponseStatus";
        internal const string BreakpointOriginalResponseReason = "BreakpointOriginalResponseReason";
        internal const string BreakpointEffectiveResponseReason = "BreakpointEffectiveResponseReason";
        internal const string BreakpointOriginalResponseHeaders = "BreakpointOriginalResponseHeaders";
        internal const string BreakpointEffectiveResponseHeaders = "BreakpointEffectiveResponseHeaders";
        internal const string BreakpointOriginalResponseTrailers = "BreakpointOriginalResponseTrailers";
        internal const string BreakpointEffectiveResponseTrailers = "BreakpointEffectiveResponseTrailers";
        internal const string BreakpointOriginalResponseBody = "BreakpointOriginalResponseBody";
        internal const string BreakpointEffectiveResponseBody = "BreakpointEffectiveResponseBody";

        internal static IReadOnlyList<IField> Fields { get; } =
            Array.AsReadOnly<IField>(
                new IField[]
                {
                    new Field<string>(WebServiceCaptureMethod.FieldKey_DeviceName),
                    new Field<long>(WebServiceCaptureMethod.FieldKey_RequestNumber),
                    new Field<long>(WebServiceCaptureMethod.FieldKey_ConnectionId),
                    new Field<string>(WebServiceCaptureMethod.FieldKey_RequestTimestamp),
                    new Field<string>(WebServiceCaptureMethod.FieldKey_ResponseTimestamp),
                    new Field<string>(WebServiceCaptureMethod.FieldKey_RequestScheme),
                    new Field<string>(WebServiceCaptureMethod.FieldKey_RequestHost),
                    new Field<string>(WebServiceCaptureMethod.FieldKey_RequestPort),
                    new Field<string>(WebServiceCaptureMethod.FieldKey_RequestMethod),
                    new Field<string>(WebServiceCaptureMethod.FieldKey_RequestPath),
                    new Field<string>(WebServiceCaptureMethod.FieldKey_RequestStatus),
                    new Field<string>(WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders),
                    new Field<string>(WebServiceCaptureMethod.FieldKey_RequestBody),
                    new Field<string>(WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders),
                    new Field<string>(WebServiceCaptureMethod.FieldKey_ResponseBody),
                    new Field<string>(WebServiceCaptureMethod.FieldKey_ClientIP),
                    new Field<string>(ClientProcessName),
                    new Field<long>(ClientProcessId),
                    new Field<string>(ClientProcessStartTime),
                    new Field<string>(ClientProcessStatus),
                    new Field<string>(ResponseTrailers),
                    new Field<long>(ResponseBodyTruncatedAt),
                    new Field<string>(ResponseInterventionField),
                    new Field<long>(HeadersUninspectable),
                    new Field<string>(ManagedReplay),
                    new Field<string>(Egress),
                    new Field<string>(HarMetadata),
                    new Field<string>(BreakpointEditStage),
                    new Field<string>(BreakpointEditActor),
                    new Field<string>(BreakpointEditProvenance),
                    new Field<string>(BreakpointOriginalRequestMethod),
                    new Field<string>(BreakpointEffectiveRequestMethod),
                    new Field<string>(BreakpointOriginalRequestTarget),
                    new Field<string>(BreakpointEffectiveRequestTarget),
                    new Field<string>(BreakpointOriginalRequestHeaders),
                    new Field<string>(BreakpointEffectiveRequestHeaders),
                    new Field<string>(BreakpointOriginalRequestBody),
                    new Field<string>(BreakpointEffectiveRequestBody),
                    new Field<string>(BreakpointOriginalResponseStatus),
                    new Field<string>(BreakpointEffectiveResponseStatus),
                    new Field<string>(BreakpointOriginalResponseReason),
                    new Field<string>(BreakpointEffectiveResponseReason),
                    new Field<string>(BreakpointOriginalResponseHeaders),
                    new Field<string>(BreakpointEffectiveResponseHeaders),
                    new Field<string>(BreakpointOriginalResponseTrailers),
                    new Field<string>(BreakpointEffectiveResponseTrailers),
                    new Field<string>(BreakpointOriginalResponseBody),
                    new Field<string>(BreakpointEffectiveResponseBody),
                });

        internal static IField[] CreateFields() => Fields.ToArray();

        // Captures saved before these optional columns existed have no trailers and complete response bodies.
        internal static string ReadResponseTrailers(IDataRecord record) =>
            record is IOptionalTypedDataRecord optional && optional.TryReadString(ResponseTrailers, out string trailers)
                ? trailers
                : string.Empty;

        internal static long ReadResponseBodyTruncatedAt(IDataRecord record) =>
            record is IOptionalTypedDataRecord optional &&
                optional.TryReadInt64(ResponseBodyTruncatedAt, out long truncatedAt) &&
                truncatedAt > 0
                ? truncatedAt
                : 0;

        internal static ResponseIntervention ReadResponseIntervention(IDataRecord record) =>
            record is IOptionalTypedDataRecord optional &&
                optional.TryReadString(ResponseInterventionField, out string intervention)
                ? ResponseIntervention.ParseStoredValue(intervention)
                : ResponseIntervention.Unknown;

        // Missing, legacy, or noncanonical values have no hop.
        internal static ManagedReplayProvenance? ReadManagedReplay(IDataRecord record) =>
            record is IOptionalTypedDataRecord optional &&
                optional.TryReadString(ManagedReplay, out string value) &&
                ManagedReplayProvenance.TryParse(value, out ManagedReplayProvenance provenance)
                ? provenance
                : null;

        internal static ManagedReplayProvenance? ManagedReplayOf(IReadOnlyDictionary<string, object> values) =>
            values != null &&
                values.TryGetValue(ManagedReplay, out object value) &&
                ManagedReplayProvenance.TryParse(value as string, out ManagedReplayProvenance provenance)
                ? provenance
                : null;

        internal static EgressProvenance ReadEgress(IDataRecord record) =>
            record is IOptionalTypedDataRecord optional && optional.TryReadString(Egress, out string value)
                ? EgressProvenanceStorage.ParseStoredValue(value)
                : EgressProvenance.Unknown;

        internal static EgressProvenance EgressOf(IReadOnlyDictionary<string, object> values) =>
            values != null && values.TryGetValue(Egress, out object value)
                ? EgressProvenanceStorage.ParseStoredValue(value as string)
                : EgressProvenance.Unknown;

        internal static string ReadHarMetadata(IDataRecord record) =>
            record is IOptionalTypedDataRecord optional &&
                optional.TryReadString(HarMetadata, out string value)
                ? value ?? string.Empty
                : string.Empty;

        internal static string HarMetadataOf(IReadOnlyDictionary<string, object> values) =>
            values != null && values.TryGetValue(HarMetadata, out object value)
                ? value as string ?? string.Empty
                : string.Empty;

        // The stored HeadersUninspectable value: -1, 0 or 1 (HeaderProvenance). A capture saved before the column existed,
        // or a row without the field, has an unknown history. NULL or any other stored value can't be trusted, so it
        // reads as uninspectable rather than unknown.
        internal static HeaderProvenance ReadHeaderProvenance(IDataRecord record) =>
            record is IRawDataRecord raw && raw.TryReadRaw(HeadersUninspectable, out object value)
                ? ParseHeaderProvenance(value)
                : HeaderProvenance.Unknown;

        // The same for a row's stored values by column name, as an export reads them.
        internal static HeaderProvenance HeaderProvenanceOf(IReadOnlyDictionary<string, object> values) =>
            values != null && values.TryGetValue(HeadersUninspectable, out object value)
                ? ParseHeaderProvenance(value)
                : HeaderProvenance.Unknown;

        // The more cautious of two states, so a copy or an import never loses what either knew: uninspectable over unknown
        // over no known loss.
        internal static HeaderProvenance Combine(HeaderProvenance first, HeaderProvenance second) =>
            first == HeaderProvenance.Uninspectable || second == HeaderProvenance.Uninspectable
                ? HeaderProvenance.Uninspectable
                : first == HeaderProvenance.Unknown || second == HeaderProvenance.Unknown
                    ? HeaderProvenance.Unknown
                    : HeaderProvenance.NoKnownLoss;

        private static HeaderProvenance ParseHeaderProvenance(object value) => value switch
        {
            -1L => HeaderProvenance.Unknown,
            0L => HeaderProvenance.NoKnownLoss,
            _ => HeaderProvenance.Uninspectable,
        };

        internal static object[] Project(IReadOnlyDictionary<string, object> values, ClientProcessInfo process)
        {
            ArgumentNullException.ThrowIfNull(values);
            Dictionary<string, object> projected = values.ToDictionary(
                item => item.Key,
                item => item.Value,
                StringComparer.Ordinal);
            foreach (IFieldValue field in ClientProcessRecordCodec.ToFields(process))
            {
                projected[field.Name] = field.Value;
            }
            // A row without the header history keeps it unknown, never "no known loss".
            return Fields.Select(field => field.Name == HeadersUninspectable
                ? (long)HeaderProvenanceOf(projected)
                : Normalize(field, projected.TryGetValue(field.Name, out object value) ? value : null)).ToArray();
        }

        private static object Normalize(IField field, object value)
        {
            if (value != null)
            {
                return value;
            }
            return field.ValueType == typeof(string) ? string.Empty : 0L;
        }
    }
}
