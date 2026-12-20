// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using XMAT.DataAbstractionLayer;
using XMAT.Operations.Captures;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.AgentAccess
{
    internal sealed record BreakpointEvidenceProjection(
        IReadOnlyDictionary<string, string> Values,
        long Redacted,
        long Omitted);

    internal enum BreakpointEvidenceKind
    {
        Unknown,
        Stage,
        Actor,
        Provenance,
        Method,
        Status,
        Body,
        Omitted,
    }

    internal sealed class AgentDataPolicy(AgentRuntime runtime)
    {
        private readonly byte[] _pseudonymKey = RandomNumberGenerator.GetBytes(32);
        private static readonly SearchValues<char> AliasCharacters = SearchValues.Create("0123456789abcdef");
        private static readonly HashSet<string> BreakpointStageNames =
            Enum.GetNames<BreakpointStage>().ToHashSet(StringComparer.Ordinal);
        private static readonly HashSet<string> BreakpointActorNames =
            Enum.GetNames<BreakpointEditActor>().ToHashSet(StringComparer.Ordinal);
        private readonly object _aliasGate = new();
        private readonly Dictionary<string, string> _aliases = new(StringComparer.Ordinal);
        private long _aliasRevision;

        internal bool Redacts => runtime.Policy?.Settings.DataSharing == AgentDataSharing.Redacted;

        internal AgentCaptureProjection CreateSnapshotProjection(long maximumBytes) =>
            Redacts ? new(this, maximumBytes) : null;

        internal string Pseudonym(string kind, string value)
        {
            if (string.IsNullOrEmpty(value))
                return value;
            var revision = runtime.DataRevision;
            var input = Encoding.UTF8.GetBytes(revision.ToString(CultureInfo.InvariantCulture) + ":" + kind + ":" + value);
            var alias = kind + "-" + Convert.ToHexString(HMACSHA256.HashData(_pseudonymKey, input))[..12].ToLowerInvariant();
            if (value.Length <= 256)
            {
                lock (_aliasGate)
                {
                    if (_aliasRevision != revision)
                    {
                        _aliases.Clear();
                        _aliasRevision = revision;
                    }
                    if (_aliases.TryAdd(alias, value) && _aliases.Count > 4096)
                        _aliases.Remove(_aliases.Keys.First());
                }
            }
            return alias;
        }

        internal string Resolve(string kind, string value)
        {
            if (!Redacts || value == null || value.Length != kind.Length + 13 ||
                !value.StartsWith(kind + "-", StringComparison.Ordinal) ||
                value.AsSpan(kind.Length + 1).ContainsAnyExcept(AliasCharacters))
                return value;
            lock (_aliasGate)
                return _aliasRevision == runtime.DataRevision && _aliases.TryGetValue(value, out var original)
                    ? original : throw new AgentAccessException(AgentAccessError.SourceChanged);
        }

        internal CaptureDataFilter Resolve(CaptureDataFilter filter) => !Redacts ? filter : new(
            Resolve("device", filter.DeviceName), Resolve("address", filter.Host), filter.Method, filter.StatusCode,
            filter.AfterUtc, filter.BeforeUtc, filter.MinimumDurationMilliseconds, filter.Protocol,
            Resolve("address", filter.SourceAddress), Resolve("address", filter.DestinationAddress),
            filter.CaptureId, filter.CaptureEpoch, filter.ConnectionId, filter.FromHost, filter.MessageType);

        internal string Text(string value, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(value))
                return value;
            if ((value.Contains(':') || value.AsSpan().Count('.') == 3) && IPAddress.TryParse(value, out _))
                return Pseudonym("address", value);
            return new SazSanitizer(cancellationToken).SanitizeTextValue(value);
        }

        internal static bool IsBreakpointEvidenceField(string name) =>
            BreakpointEvidenceFields.Contains(name);

        internal static IReadOnlyCollection<string> BreakpointEvidenceNames =>
            BreakpointEvidenceFields.ToArray();

        internal static BreakpointEvidenceKind ClassifyBreakpointEvidence(
            string name)
        {
            if (name == null)
            {
                return BreakpointEvidenceKind.Unknown;
            }
            if (name.Equals(
                    WebProxyCaptureSchema.BreakpointEditStage,
                    StringComparison.OrdinalIgnoreCase))
            {
                return BreakpointEvidenceKind.Stage;
            }
            if (name.Equals(
                    WebProxyCaptureSchema.BreakpointEditActor,
                    StringComparison.OrdinalIgnoreCase))
            {
                return BreakpointEvidenceKind.Actor;
            }
            if (name.Equals(
                    WebProxyCaptureSchema.BreakpointEditProvenance,
                    StringComparison.OrdinalIgnoreCase))
            {
                return BreakpointEvidenceKind.Provenance;
            }
            if (name.Equals(
                    WebProxyCaptureSchema.BreakpointOriginalRequestMethod,
                    StringComparison.OrdinalIgnoreCase) ||
                name.Equals(
                    WebProxyCaptureSchema.BreakpointEffectiveRequestMethod,
                    StringComparison.OrdinalIgnoreCase))
            {
                return BreakpointEvidenceKind.Method;
            }
            if (name.Equals(
                    WebProxyCaptureSchema.BreakpointOriginalResponseStatus,
                    StringComparison.OrdinalIgnoreCase) ||
                name.Equals(
                    WebProxyCaptureSchema.BreakpointEffectiveResponseStatus,
                    StringComparison.OrdinalIgnoreCase))
            {
                return BreakpointEvidenceKind.Status;
            }
            if (BreakpointBodyFields.Contains(name))
            {
                return BreakpointEvidenceKind.Body;
            }
            if (BreakpointTrailerFields.Contains(name) ||
                BreakpointReasonFields.Contains(name) ||
                BreakpointTargetFields.Contains(name) ||
                BreakpointRequestHeaderFields.Contains(name) ||
                BreakpointResponseHeaderFields.Contains(name))
            {
                return BreakpointEvidenceKind.Omitted;
            }
            return BreakpointEvidenceKind.Unknown;
        }

        internal bool TryProjectBreakpointEvidence(
            string name,
            string value,
            CancellationToken cancellationToken,
            out string projected,
            out bool omitted)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsBreakpointEvidenceField(name))
            {
                projected = value;
                omitted = false;
                return false;
            }
            ProjectBreakpointEvidenceValue(
                ClassifyBreakpointEvidence(name),
                value,
                out projected,
                out omitted);
            return true;
        }

        internal static void ProjectBreakpointEvidenceValue(
            BreakpointEvidenceKind kind,
            string value,
            out string projected,
            out bool omitted)
        {
            projected = value;
            omitted = false;
            if (string.IsNullOrEmpty(value))
            {
                return;
            }
            if (kind == BreakpointEvidenceKind.Body)
            {
                projected = string.Empty;
                omitted = true;
                return;
            }
            if (kind == BreakpointEvidenceKind.Stage)
            {
                projected = BreakpointEvidenceProjector.IsStage(value)
                    ? value
                    : null;
                omitted = projected == null;
                return;
            }
            if (kind == BreakpointEvidenceKind.Actor)
            {
                projected = BreakpointEvidenceProjector.IsActor(value)
                    ? value
                    : null;
                omitted = projected == null;
                return;
            }
            if (kind == BreakpointEvidenceKind.Provenance)
            {
                projected = BreakpointEvidenceProjector.IsProvenance(value)
                    ? value
                    : null;
                omitted = projected == null;
                return;
            }
            if (kind == BreakpointEvidenceKind.Method)
            {
                projected = BreakpointEvidenceProjector.IsMethod(value)
                    ? value
                    : null;
                omitted = projected == null;
                return;
            }
            if (kind == BreakpointEvidenceKind.Status)
            {
                projected = BreakpointEvidenceProjector.IsStatus(value)
                    ? value
                    : null;
                omitted = projected == null;
                return;
            }
            projected = null;
            omitted = true;
        }

        internal BreakpointEvidenceProjection ProjectBreakpointEvidence(
            IReadOnlyDictionary<string, object> values,
            CancellationToken cancellationToken) =>
            BreakpointEvidenceProjector.Project(
                values,
                cancellationToken);

        private static class BreakpointEvidenceProjector
        {
            internal static BreakpointEvidenceProjection Project(
                IReadOnlyDictionary<string, object> values,
                CancellationToken cancellationToken)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var projected = new Dictionary<string, string>(
                    StringComparer.OrdinalIgnoreCase);
                long redacted = 0;
                long omitted = 0;
                bool hasAnyEvidence = values.Values.Any(
                    IsPresent);
                if (!hasAnyEvidence)
                {
                    foreach (KeyValuePair<string, object> entry in values)
                    {
                        projected[entry.Key] = entry.Value as string;
                    }
                    return new(projected, 0, 0);
                }
                ProjectSnapshot(original: true);
                ProjectSnapshot(original: false);
                ProjectClosed(WebProxyCaptureSchema.BreakpointEditStage, IsStage);
                ProjectClosed(WebProxyCaptureSchema.BreakpointEditActor, IsActor);
                ProjectClosed(
                    WebProxyCaptureSchema.BreakpointEditProvenance,
                    IsProvenance);
                foreach (KeyValuePair<string, object> entry in values)
                {
                    if (projected.ContainsKey(entry.Key))
                    {
                        continue;
                    }
                    projected[entry.Key] = IsPresent(entry.Value)
                        ? null
                        : entry.Value as string;
                    if (IsPresent(entry.Value))
                    {
                        omitted++;
                    }
                }
                return new(projected, redacted, omitted);

                void ProjectSnapshot(bool original)
                {
                    string requestMethod = Name(
                        original,
                        WebProxyCaptureSchema.BreakpointOriginalRequestMethod,
                        WebProxyCaptureSchema.BreakpointEffectiveRequestMethod);
                    string requestTarget = Name(
                        original,
                        WebProxyCaptureSchema.BreakpointOriginalRequestTarget,
                        WebProxyCaptureSchema.BreakpointEffectiveRequestTarget);
                    string requestHeaders = Name(
                        original,
                        WebProxyCaptureSchema.BreakpointOriginalRequestHeaders,
                        WebProxyCaptureSchema.BreakpointEffectiveRequestHeaders);
                    string requestBody = Name(
                        original,
                        WebProxyCaptureSchema.BreakpointOriginalRequestBody,
                        WebProxyCaptureSchema.BreakpointEffectiveRequestBody);
                    string responseStatus = Name(
                        original,
                        WebProxyCaptureSchema.BreakpointOriginalResponseStatus,
                        WebProxyCaptureSchema.BreakpointEffectiveResponseStatus);
                    string responseReason = Name(
                        original,
                        WebProxyCaptureSchema.BreakpointOriginalResponseReason,
                        WebProxyCaptureSchema.BreakpointEffectiveResponseReason);
                    string responseHeaders = Name(
                        original,
                        WebProxyCaptureSchema.BreakpointOriginalResponseHeaders,
                        WebProxyCaptureSchema.BreakpointEffectiveResponseHeaders);
                    string responseTrailers = Name(
                        original,
                        WebProxyCaptureSchema.BreakpointOriginalResponseTrailers,
                        WebProxyCaptureSchema.BreakpointEffectiveResponseTrailers);
                    string responseBody = Name(
                        original,
                        WebProxyCaptureSchema.BreakpointOriginalResponseBody,
                        WebProxyCaptureSchema.BreakpointEffectiveResponseBody);
                    string[] snapshotFields =
                    [
                        requestMethod,
                        requestTarget,
                        requestHeaders,
                        requestBody,
                        responseStatus,
                        responseReason,
                        responseHeaders,
                        responseTrailers,
                        responseBody,
                    ];
                    if (!HasAny(snapshotFields))
                    {
                        PreserveSnapshot();
                        return;
                    }
                    if (!HasAll(snapshotFields) ||
                        snapshotFields.Any(name =>
                            values[name] is not string))
                    {
                        OmitSnapshot();
                        return;
                    }
                    string method = TextOf(requestMethod);
                    string status = TextOf(responseStatus);
                    bool methodValid = IsMethod(method);
                    bool statusValid = string.IsNullOrEmpty(status) || IsStatus(status);
                    if (!methodValid || !statusValid)
                    {
                        OmitSnapshot();
                        return;
                    }
                    string[] responseFields =
                    [
                        responseReason,
                        responseHeaders,
                        responseTrailers,
                        responseBody,
                    ];
                    if (string.IsNullOrEmpty(status) &&
                        HasAny(responseFields))
                    {
                        OmitSnapshot();
                        return;
                    }
                    try
                    {
                        string requestHead =
                            $"{method} {TextOf(requestTarget)} HTTP/1.1\r\n" +
                            TextOf(requestHeaders) +
                            "\r\n";
                        string responseHead = string.IsNullOrEmpty(status)
                            ? null
                            : $"HTTP/1.1 {status} {TextOf(responseReason)}\r\n" +
                                TextOf(responseHeaders) +
                                "\r\n";
                        byte[] requestBytes = DecodeEvidenceBody(
                            TextOf(requestBody),
                            out bool requestBodyRejected);
                        byte[] responseBytes = DecodeEvidenceBody(
                            TextOf(responseBody),
                            out bool responseBodyRejected);
                        var sanitizer = new SazSanitizer(cancellationToken);
                        var session = sanitizer.SanitizeSession(
                            requestHead,
                            requestBytes,
                            responseHead,
                            responseBytes,
                            method,
                            TextOf(responseTrailers));
                        string sanitizedStatus = null;
                        string sanitizedResponseHeaders = null;
                        if (!SplitRequest(
                                session.Request.Headers,
                                out string sanitizedTarget,
                                out string sanitizedRequestHeaders) ||
                            responseHead != null &&
                            !SplitResponse(
                                session.Response?.Headers,
                                out sanitizedStatus,
                                out _,
                                out sanitizedResponseHeaders))
                        {
                            OmitSnapshot();
                            return;
                        }
                        Put(requestMethod, method);
                        Put(requestTarget, sanitizedTarget);
                        Put(requestHeaders, sanitizedRequestHeaders);
                        Put(
                            requestBody,
                            string.Empty,
                            omit: IsPresent(values[requestBody]) &&
                                !requestBodyRejected &&
                                !session.Request.BodyOmitted);
                        if (responseHead == null)
                        {
                            foreach (string name in
                                responseFields.Prepend(responseStatus))
                            {
                                Put(name, TextOf(name));
                            }
                        }
                        else
                        {
                            Put(responseStatus, sanitizedStatus);
                            Put(
                                responseReason,
                                string.IsNullOrEmpty(TextOf(responseReason))
                                    ? TextOf(responseReason)
                                    : null,
                                omit: IsPresent(values[responseReason]));
                            Put(responseHeaders, sanitizedResponseHeaders);
                            Put(
                                responseTrailers,
                                string.IsNullOrEmpty(TextOf(responseTrailers))
                                    ? TextOf(responseTrailers)
                                    : null);
                            Put(
                                responseBody,
                                string.Empty,
                                omit: IsPresent(values[responseBody]) &&
                                    !responseBodyRejected &&
                                    session.Response?.BodyOmitted != true);
                        }
                        redacted += sanitizer.Summary.RedactedValues;
                        omitted += sanitizer.Summary.OmittedBodies +
                            sanitizer.Summary.OmittedHeaders;
                        if (requestBodyRejected)
                        {
                            omitted++;
                        }
                        if (responseBodyRejected)
                        {
                            omitted++;
                        }
                    }
                    catch (Exception exception) when (
                        exception is FormatException or InvalidDataException)
                    {
                        OmitSnapshot();
                    }

                    void OmitSnapshot()
                    {
                        foreach (string name in snapshotFields)
                        {
                            if (values.TryGetValue(name, out object value) &&
                                IsPresent(value))
                            {
                                Put(name, null, omit: true);
                            }
                            else
                            {
                                projected[name] = value as string;
                            }
                        }
                    }

                    void PreserveSnapshot()
                    {
                        foreach (string name in snapshotFields)
                        {
                            projected[name] =
                                values.TryGetValue(name, out object value)
                                    ? value as string
                                    : null;
                        }
                    }
                }

                string Name(bool original, string originalName, string effectiveName) =>
                    original ? originalName : effectiveName;

                string TextOf(string name) =>
                    values.TryGetValue(name, out object value) && value is string text
                        ? text
                        : null;

                bool HasAny(params string[] names) =>
                    names.Any(name =>
                        values.TryGetValue(name, out object value) &&
                        IsPresent(value));

                bool HasAll(params string[] names) =>
                    names.All(values.ContainsKey);

                void Put(string name, string value, bool omit = false)
                {
                    projected[name] = value;
                    if (omit)
                    {
                        omitted++;
                    }
                }

                void ProjectClosed(string name, Func<string, bool> valid)
                {
                    if (!values.TryGetValue(name, out object value))
                    {
                        return;
                    }
                    if (!IsPresent(value))
                    {
                        projected[name] = value as string;
                        return;
                    }
                    if (value is not string text || !valid(text))
                    {
                        projected[name] = null;
                        omitted++;
                        return;
                    }
                    projected[name] = text;
                }
            }

            private static bool IsPresent(object value) =>
                value != null &&
                (value is not string text || text.Length != 0);

            internal static bool IsStage(string value) =>
                BreakpointStageNames.Contains(value);

            internal static bool IsActor(string value) =>
                BreakpointActorNames.Contains(value);

            internal static bool IsProvenance(string value) =>
                value is "not-forwarded" or "direct" or "upstream";

            internal static bool IsMethod(string value) =>
                value is { Length: > 0 and <= 32 } &&
                RequestReplayDraft.IsValidHeader(value, string.Empty);

            internal static bool IsStatus(string value) =>
                value is { Length: 3 } &&
                value.All(char.IsAsciiDigit);

            private static byte[] DecodeEvidenceBody(
                string value,
                out bool rejected)
            {
                rejected = false;
                if (string.IsNullOrEmpty(value))
                {
                    return Array.Empty<byte>();
                }
                if (value.Length >
                    (SazSanitizer.MaximumBodyBytes + 2L) / 3 * 4)
                {
                    rejected = true;
                    return Array.Empty<byte>();
                }
                try
                {
                    byte[] body = Convert.FromBase64String(value);
                    if (body.Length > SazSanitizer.MaximumBodyBytes)
                    {
                        rejected = true;
                        return Array.Empty<byte>();
                    }
                    return body;
                }
                catch (FormatException)
                {
                    rejected = true;
                    return Array.Empty<byte>();
                }
            }

            private static bool SplitRequest(
                string headers,
                out string target,
                out string fields)
            {
                target = null;
                fields = null;
                if (headers == null)
                {
                    return false;
                }
                int end = headers.IndexOf("\r\n", StringComparison.Ordinal);
                if (end < 0)
                {
                    return false;
                }
                string line = headers[..end];
                int first = line.IndexOf(' ');
                int last = line.LastIndexOf(' ');
                if (first < 0 || last <= first)
                {
                    return false;
                }
                target = line[(first + 1)..last];
                string value = headers[(end + 2)..].TrimEnd('\r', '\n');
                fields = value.Length == 0 ? string.Empty : value + "\r\n";
                return true;
            }

            private static bool SplitResponse(
                string headers,
                out string status,
                out string reason,
                out string fields)
            {
                status = null;
                reason = null;
                fields = null;
                if (headers == null)
                {
                    return false;
                }
                int end = headers.IndexOf("\r\n", StringComparison.Ordinal);
                if (end < 0)
                {
                    return false;
                }
                string[] first = headers[..end].Split(' ', 3);
                if (first.Length < 2)
                {
                    return false;
                }
                status = first[1];
                reason = first.Length == 3 ? first[2] : string.Empty;
                string value = headers[(end + 2)..].TrimEnd('\r', '\n');
                fields = value.Length == 0 ? string.Empty : value + "\r\n";
                return true;
            }
        }

        private static readonly HashSet<string> BreakpointEvidenceFields =
            new(
                [
                    WebProxyCaptureSchema.BreakpointEditStage,
                    WebProxyCaptureSchema.BreakpointEditActor,
                    WebProxyCaptureSchema.BreakpointEditProvenance,
                    WebProxyCaptureSchema.BreakpointOriginalRequestMethod,
                    WebProxyCaptureSchema.BreakpointEffectiveRequestMethod,
                    WebProxyCaptureSchema.BreakpointOriginalRequestTarget,
                    WebProxyCaptureSchema.BreakpointEffectiveRequestTarget,
                    WebProxyCaptureSchema.BreakpointOriginalRequestHeaders,
                    WebProxyCaptureSchema.BreakpointEffectiveRequestHeaders,
                    WebProxyCaptureSchema.BreakpointOriginalRequestBody,
                    WebProxyCaptureSchema.BreakpointEffectiveRequestBody,
                    WebProxyCaptureSchema.BreakpointOriginalResponseStatus,
                    WebProxyCaptureSchema.BreakpointEffectiveResponseStatus,
                    WebProxyCaptureSchema.BreakpointOriginalResponseReason,
                    WebProxyCaptureSchema.BreakpointEffectiveResponseReason,
                    WebProxyCaptureSchema.BreakpointOriginalResponseHeaders,
                    WebProxyCaptureSchema.BreakpointEffectiveResponseHeaders,
                    WebProxyCaptureSchema.BreakpointOriginalResponseTrailers,
                    WebProxyCaptureSchema.BreakpointEffectiveResponseTrailers,
                    WebProxyCaptureSchema.BreakpointOriginalResponseBody,
                    WebProxyCaptureSchema.BreakpointEffectiveResponseBody,
                ],
                StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> BreakpointBodyFields =
            new(
                [
                    WebProxyCaptureSchema.BreakpointOriginalRequestBody,
                    WebProxyCaptureSchema.BreakpointEffectiveRequestBody,
                    WebProxyCaptureSchema.BreakpointOriginalResponseBody,
                    WebProxyCaptureSchema.BreakpointEffectiveResponseBody,
                ],
                StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> BreakpointTrailerFields =
            new(
                [
                    WebProxyCaptureSchema.BreakpointOriginalResponseTrailers,
                    WebProxyCaptureSchema.BreakpointEffectiveResponseTrailers,
                ],
                StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> BreakpointReasonFields =
            new(
                [
                    WebProxyCaptureSchema.BreakpointOriginalResponseReason,
                    WebProxyCaptureSchema.BreakpointEffectiveResponseReason,
                ],
                StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> BreakpointTargetFields =
            new(
                [
                    WebProxyCaptureSchema.BreakpointOriginalRequestTarget,
                    WebProxyCaptureSchema.BreakpointEffectiveRequestTarget,
                ],
                StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> BreakpointRequestHeaderFields =
            new(
                [
                    WebProxyCaptureSchema.BreakpointOriginalRequestHeaders,
                    WebProxyCaptureSchema.BreakpointEffectiveRequestHeaders,
                ],
                StringComparer.OrdinalIgnoreCase);

        private static readonly HashSet<string> BreakpointResponseHeaderFields =
            new(
                [
                    WebProxyCaptureSchema.BreakpointOriginalResponseHeaders,
                    WebProxyCaptureSchema.BreakpointEffectiveResponseHeaders,
                ],
                StringComparer.OrdinalIgnoreCase);
    }

    internal sealed class AgentCaptureProjection(AgentDataPolicy policy, long maximumBytes) : IQuerySnapshotProjection
    {
        internal long RedactedValues { get; private set; }
        internal long OmittedValues { get; private set; }
        public long MaximumBytes { get; } = maximumBytes;

        public object[] Project(QueryTable table, object[] values, CancellationToken cancellationToken)
        {
            var output = (object[])values.Clone();
            var http = table.Name == WebServiceCaptureMethod.TableName;
            if (http)
                ProjectHttp(table, values, output, cancellationToken);
            for (var index = 0; index < output.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var column = table.Columns[index];
                if (column.PrimaryKey || values[index] == null ||
                    http && column.Name is WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders or
                        WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders or
                        WebServiceCaptureMethod.FieldKey_RequestBody or
                        WebServiceCaptureMethod.FieldKey_ResponseBody ||
                    http && AgentDataPolicy.IsBreakpointEvidenceField(column.Name))
                    continue;
                var name = column.Name;
                var value = values[index];
                if (http &&
                    (name == WebProxyCaptureSchema.ResponseTrailers ||
                        name == WebProxyCaptureSchema.HarMetadata))
                {
                    output[index] = value == null ? null : string.Empty;
                    if (value is string omitted && omitted.Length > 0)
                        OmittedValues++;
                    continue;
                }
                // Preserve only valid send/hop provenance; redact every other stored value.
                if (http && name == WebProxyCaptureSchema.ManagedReplay)
                {
                    output[index] = value is string replay &&
                        (replay.Length == 0 || ManagedReplayProvenance.TryParse(replay, out _))
                            ? replay : SazSanitizer.Redacted;
                    if (!Equals(value, output[index]))
                        RedactedValues++;
                    continue;
                }
                if (value is byte[] bytes && bytes.Length > 0)
                {
                    output[index] = Array.Empty<byte>();
                    OmittedValues++;
                }
                else if (value is string text)
                {
                    var sensitive = SazSanitizer.IsSensitiveField(name);
                    output[index] = name.Equals("DeviceName", StringComparison.OrdinalIgnoreCase)
                        ? policy.Pseudonym("device", text)
                        : name.EndsWith("IP", StringComparison.OrdinalIgnoreCase) || name.EndsWith("Address", StringComparison.OrdinalIgnoreCase)
                            ? policy.Pseudonym("address", text)
                            : IsPayload(name) ? string.Empty
                            : sensitive ? SazSanitizer.Redacted : policy.Text(text, cancellationToken);
                    if (!Equals(value, output[index]))
                    {
                        if (IsPayload(name))
                            OmittedValues++;
                        else
                            RedactedValues++;
                    }
                }
                else if (SazSanitizer.IsSensitiveField(name))
                {
                    output[index] = value is double ? 0.0 : 0L;
                    RedactedValues++;
                }
            }
            return output;
        }

        private void ProjectHttp(QueryTable table, object[] original, object[] output, CancellationToken cancellationToken)
        {
            var requestHeaders = Index(table, WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders);
            var responseHeaders = Index(table, WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders);
            var requestBody = Index(table, WebServiceCaptureMethod.FieldKey_RequestBody);
            var responseBody = Index(table, WebServiceCaptureMethod.FieldKey_ResponseBody);
            var method = Index(table, WebServiceCaptureMethod.FieldKey_RequestMethod);
            var trailers = Index(table, WebProxyCaptureSchema.ResponseTrailers);
            var provenance = Index(table, WebProxyCaptureSchema.HeadersUninspectable);
            if (requestHeaders < 0 || responseHeaders < 0 || requestBody < 0 || responseBody < 0)
                throw new QueryException(QueryError.ProjectionUnavailable, "A complete HTTP projection is unavailable.");
            var sanitizer = new SazSanitizer(cancellationToken);
            var sanitized = sanitizer.SanitizeSession(original[requestHeaders] as string, Decode(original[requestBody]),
                original[responseHeaders] as string, Decode(original[responseBody]), method < 0 ? null : original[method] as string,
                trailers < 0 ? null : original[trailers] as string,
                WebProxyCaptureSchema.HeaderProvenanceOf(provenance < 0 ? null :
                    new Dictionary<string, object> { [WebProxyCaptureSchema.HeadersUninspectable] = original[provenance] }));
            output[requestHeaders] = original[requestHeaders] == null ? null : sanitized.Request.Headers ?? string.Empty;
            output[responseHeaders] = original[responseHeaders] == null ? null : sanitized.Response?.Headers ?? string.Empty;
            output[requestBody] = original[requestBody] == null ? null : Convert.ToBase64String(sanitized.Request.Body ?? []);
            output[responseBody] = original[responseBody] == null ? null : Convert.ToBase64String(sanitized.Response?.Body ?? []);
            RedactedValues += sanitizer.Summary.RedactedValues;
            OmittedValues += sanitizer.Summary.OmittedBodies + sanitizer.Summary.OmittedHeaders;
            ProjectBreakpointEvidence(
                table,
                original,
                output,
                cancellationToken);
        }

        private void ProjectBreakpointEvidence(
            QueryTable table,
            object[] original,
            object[] output,
            CancellationToken cancellationToken)
        {
            var evidence = new Dictionary<string, object>(
                StringComparer.OrdinalIgnoreCase);
            for (int index = 0; index < table.Columns.Count; index++)
            {
                string name = table.Columns[index].Name;
                if (AgentDataPolicy.IsBreakpointEvidenceField(name))
                {
                    evidence[name] = original[index];
                }
            }
            if (evidence.Count == 0)
            {
                return;
            }
            BreakpointEvidenceProjection projection =
                policy.ProjectBreakpointEvidence(
                    evidence,
                    cancellationToken);
            for (int index = 0; index < table.Columns.Count; index++)
            {
                string name = table.Columns[index].Name;
                if (projection.Values.TryGetValue(name, out string value))
                {
                    output[index] = value;
                }
            }
            RedactedValues += projection.Redacted;
            OmittedValues += projection.Omitted;
        }

        private byte[] Decode(object value)
        {
            if (value is not string text || string.IsNullOrEmpty(text))
                return Array.Empty<byte>();
            if (text.Length > (SazSanitizer.MaximumBodyBytes + 2L) / 3 * 4)
            {
                OmittedValues++;
                return Array.Empty<byte>();
            }
            try
            { return Convert.FromBase64String(text); }
            catch (FormatException)
            {
                OmittedValues++;
                return Array.Empty<byte>();
            }
        }

        private static bool IsPayload(string name) =>
            name.Contains("payload", StringComparison.OrdinalIgnoreCase) || name.Contains("body", StringComparison.OrdinalIgnoreCase);

        private static int Index(QueryTable table, string name)
        {
            for (var index = 0; index < table.Columns.Count; index++)
                if (table.Columns[index].Name == name)
                    return index;
            return -1;
        }
    }
}
