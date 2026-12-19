// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Xml;
using XMAT.DataAbstractionLayer;
using XMAT.Operations.Captures;
using XMAT.WebServiceCapture;

namespace XMAT.Operations.Export
{
    internal sealed class HarExportWriter : ICaptureExportWriter
    {
        private static readonly UTF8Encoding StrictUtf8 = new(false, true);
        private static readonly string[] OptionalTimingNames = ["blocked", "dns", "connect"];
        private static readonly string[] HarTimingNames =
            ["blocked", "dns", "connect", "send", "wait", "receive", "ssl"];
        private readonly FileStream _stream;
        private readonly Utf8JsonWriter _writer;
        private readonly bool _sanitized;
        private readonly HarTimingPolicy _timingPolicy;
        private SazSanitizer _sanitizer;
        private long _rows;
        private int _timingCompatibilitySessions;
        private int _privateRequestBodies;
        private bool _completed;

        internal HarExportWriter(
            string path,
            bool sanitized,
            HarTimingPolicy timingPolicy)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            _sanitized = sanitized;
            _timingPolicy = timingPolicy;
            try
            {
                _stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                _writer = new Utf8JsonWriter(_stream);
                _writer.WriteStartObject();
                _writer.WriteStartObject("log");
                _writer.WriteString("version", "1.2");
                _writer.WriteStartObject("creator");
                _writer.WriteString("name", "Xbox Multiplayer Analysis Tool");
                _writer.WriteString(
                    "version",
                    typeof(HarExportWriter).Assembly.GetName().Version?.ToString() ?? "unknown");
                _writer.WriteEndObject();
                _writer.WriteStartArray("entries");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                _stream?.Dispose();
                throw new CaptureExportException(
                    CaptureExportErrorCodes.WriteFailed,
                    OperationOutcome.Failed,
                    exception);
            }
        }

        public void Write(RawExportRow row, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(row);
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                string metadata = Text(row.Values, WebProxyCaptureSchema.HarMetadata);
                HarCaptureReader.MetadataFacts facts =
                    row.HarMetadata?.GetFacts() ?? HarCaptureReader.ReadMetadataFacts(metadata);
                cancellationToken.ThrowIfCancellationRequested();
                SourceEntry source = SourceEntry.Read(metadata, facts);
                if (!_sanitized && source?.CanWriteDirectly(_timingPolicy) == true)
                {
                    if (source.WriteDirect(_writer, row.Values))
                    {
                        if (source.IsZeroPlaceholder)
                        {
                            _timingCompatibilitySessions++;
                        }
                        if (source.HasPrivateRequestBody)
                        {
                            _privateRequestBodies++;
                        }
                        _rows++;
                        FlushPending(cancellationToken);
                        return;
                    }
                }

                WriteDerived(row, source, cancellationToken);
                _rows++;
                FlushPending(cancellationToken);
            }
            catch (CaptureExportException)
            {
                throw;
            }
            catch (HarCaptureException exception)
            {
                throw new CaptureExportException(
                    exception.Failure == HarCaptureFailure.Limit
                        ? CaptureExportErrorCodes.InputLimit
                        : CaptureExportErrorCodes.InvalidBody,
                    OperationOutcome.InvalidInput,
                    exception);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new CaptureExportException(
                    CaptureExportErrorCodes.WriteFailed,
                    OperationOutcome.Failed,
                    exception);
            }
            catch (Exception exception) when (exception is JsonException or FormatException or InvalidDataException or
                InvalidOperationException or OverflowException or ArgumentException)
            {
                throw new CaptureExportException(
                    CaptureExportErrorCodes.InvalidBody,
                    OperationOutcome.InvalidInput,
                    exception);
            }
        }

        public ExportWriteSummary Complete(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                _writer.WriteEndArray();
                _writer.WriteEndObject();
                _writer.WriteEndObject();
                _writer.Flush();
                _writer.Dispose();
                _stream.Dispose();
                _completed = true;
                return new ExportWriteSummary(
                    _rows,
                    _sanitized ? _sanitizer?.Summary ?? new SanitizedExportSummary() : null,
                    _timingCompatibilitySessions,
                    _privateRequestBodies);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new CaptureExportException(
                    CaptureExportErrorCodes.WriteFailed,
                    OperationOutcome.Failed,
                    exception);
            }
        }

        public void Dispose()
        {
            if (!_completed)
            {
                _writer?.Dispose();
                _stream?.Dispose();
            }
        }

        private void FlushPending(CancellationToken cancellationToken)
        {
            if (_writer.BytesPending < 64 * 1024)
            {
                return;
            }
            cancellationToken.ThrowIfCancellationRequested();
            _writer.Flush();
        }

        private void WriteDerived(
            RawExportRow row,
            SourceEntry source,
            CancellationToken cancellationToken)
        {
            IReadOnlyDictionary<string, object> values = row.Values;
            string requestHead = Text(values, WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders);
            string responseHead = Text(values, WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders);
            byte[] requestBody = Body(values, WebServiceCaptureMethod.FieldKey_RequestBody);
            byte[] responseBody = Body(values, WebServiceCaptureMethod.FieldKey_ResponseBody);
            string method = Text(values, WebServiceCaptureMethod.FieldKey_RequestMethod);
            HeaderProvenance provenance = WebProxyCaptureSchema.HeaderProvenanceOf(values);
            var requestBodyOmitted = false;
            var responseBodyOmitted = false;
            if (_sanitized)
            {
                _sanitizer ??= new SazSanitizer(cancellationToken);
                SanitizedHttpMessage request;
                SanitizedHttpMessage? response;
                try
                {
                    (request, response) = _sanitizer.SanitizeSession(
                        requestHead,
                        requestBody,
                        responseHead,
                        responseBody,
                        method,
                        Text(values, WebProxyCaptureSchema.ResponseTrailers),
                        provenance);
                }
                catch (InvalidDataException exception)
                {
                    throw new CaptureExportException(
                        CaptureExportErrorCodes.InvalidHttp,
                        OperationOutcome.InvalidInput,
                        exception);
                }
                requestHead = request.Headers;
                requestBody = request.Body;
                requestBodyOmitted = request.BodyOmitted;
                responseHead = response?.Headers ?? string.Empty;
                responseBody = response?.Body ?? Array.Empty<byte>();
                responseBodyOmitted = response?.BodyOmitted == true;
                _sanitizer.Summary.Sessions++;
                if (provenance == HeaderProvenance.Unknown)
                {
                    _sanitizer.Summary.UnknownHeaderProvenanceSessions++;
                }
            }

            HttpHead requestMessage = HttpHead.Parse(requestHead, request: true);
            HttpHead responseMessage = string.IsNullOrEmpty(responseHead)
                ? null
                : HttpHead.Parse(responseHead, request: false);
            bool mayHaveChunkFraming = source?.Claims == null && provenance != HeaderProvenance.NoKnownLoss;
            requestBody = DecodeTransferFraming(
                requestMessage,
                requestBody,
                mayHaveChunkFraming,
                cancellationToken);
            if (responseMessage != null)
            {
                responseBody = DecodeTransferFraming(
                    responseMessage,
                    responseBody,
                    mayHaveChunkFraming,
                    cancellationToken);
            }
            DemandMessage(requestMessage.Raw, requestBody);
            TimingOutput timing = TimingOutput.From(values, source, _timingPolicy);
            if (timing.ZeroPlaceholder)
            {
                _timingCompatibilitySessions++;
            }
            string url = RequestUrl(values, requestMessage, _sanitized);
            RequestOutput requestOutput = RequestOutput.From(
                requestMessage,
                requestBody,
                url,
                requestBodyOmitted,
                source);
            if (requestOutput.PrivateBody)
            {
                _privateRequestBodies++;
            }
            ResponseOutput responseOutput = ResponseOutput.From(
                values,
                responseMessage,
                responseBody,
                _sanitized,
                source,
                responseBodyOmitted,
                cancellationToken);
            WriteEntry(values, source, timing, requestOutput, responseOutput, provenance);
        }

        private void WriteEntry(
            IReadOnlyDictionary<string, object> values,
            SourceEntry source,
            TimingOutput timing,
            RequestOutput request,
            ResponseOutput response,
            HeaderProvenance provenance)
        {
            _writer.WriteStartObject();
            _writer.WriteString(
                "startedDateTime",
                source?.StartedDateTime ?? Timestamp(values, WebServiceCaptureMethod.FieldKey_RequestTimestamp));
            _writer.WriteNumber("time", timing.Time);
            WriteRequest(request);
            WriteResponse(response);
            _writer.WriteStartObject("cache");
            _writer.WriteEndObject();
            _writer.WritePropertyName("timings");
            timing.Timings.WriteTo(_writer);
            WriteXmat(timing, request, response, provenance);
            _writer.WriteEndObject();
        }

        private void WriteRequest(RequestOutput request)
        {
            _writer.WriteStartObject("request");
            _writer.WriteString("method", request.Method);
            _writer.WriteString("url", request.Url);
            _writer.WriteString("httpVersion", request.Version);
            _writer.WriteStartArray("cookies");
            _writer.WriteEndArray();
            WriteHeaders(request.Headers);
            _writer.WriteStartArray("queryString");
            foreach ((string name, string value) in Query(request.Url))
            {
                _writer.WriteStartObject();
                _writer.WriteString("name", name);
                _writer.WriteString("value", value);
                _writer.WriteEndObject();
            }
            _writer.WriteEndArray();
            if (request.TextBody != null)
            {
                _writer.WriteStartObject("postData");
                _writer.WriteString("mimeType", request.MimeType);
                _writer.WritePropertyName("text");
                HarCaptureReader.WriteStringValue(_writer, request.TextBody);
                _writer.WriteEndObject();
            }
            _writer.WriteNumber("headersSize", -1);
            _writer.WriteNumber("bodySize", request.BodyUnavailable ? -1 : request.BodyLength);
            _writer.WriteEndObject();
        }

        private void WriteResponse(ResponseOutput response)
        {
            _writer.WriteStartObject("response");
            _writer.WriteNumber("status", response.Status);
            _writer.WriteString("statusText", response.StatusText);
            _writer.WriteString("httpVersion", response.Version);
            _writer.WriteStartArray("cookies");
            _writer.WriteEndArray();
            WriteHeaders(response.Headers);
            _writer.WriteStartObject("content");
            _writer.WriteNumber("size", response.ContentSize);
            if (response.Compression.HasValue)
            {
                _writer.WriteNumber("compression", response.Compression.Value);
            }
            if (response.MimeType != null)
            {
                _writer.WriteString("mimeType", response.MimeType);
            }
            if (response.Available)
            {
                _writer.WritePropertyName("text");
                WriteBase64Value(_writer, response.Body);
                _writer.WriteString("encoding", "base64");
            }
            _writer.WriteEndObject();
            _writer.WriteString("redirectURL", string.Empty);
            _writer.WriteNumber("headersSize", -1);
            _writer.WriteNumber("bodySize", response.Available ? response.StoredBodyBytes : -1);
            _writer.WriteEndObject();
        }

        private void WriteXmat(
            TimingOutput timing,
            RequestOutput request,
            ResponseOutput response,
            HeaderProvenance provenance)
        {
            _writer.WriteStartObject("_xmat");
            _writer.WriteString("schema", HarCaptureReader.Schema);
            _writer.WriteString("headerHistory", HeaderHistoryValue(provenance));
            if (request.PrivateBody)
            {
                _writer.WriteStartObject("requestBody");
                _writer.WriteString("encoding", "base64");
                _writer.WritePropertyName("data");
                WriteBase64Value(_writer, request.Body);
                _writer.WriteNumber("byteLength", request.Body.LongLength);
                _writer.WriteEndObject();
            }
            _writer.WriteStartObject("availability");
            _writer.WriteString("requestHead", "xmat-stored");
            _writer.WriteString("responseHead", response.HeadAvailable ? "xmat-stored" : "unavailable");
            _writer.WriteString(
                "requestVersion",
                request.Version.Length == 0 ? HarCaptureReader.UnknownSynthesizedHttp11 : "reported");
            _writer.WriteString(
                "responseVersion",
                !response.HeadAvailable
                    ? "unavailable"
                    : response.Version.Length == 0 ? HarCaptureReader.UnknownSynthesizedHttp11 : "reported");
            _writer.WriteString("responseMimeType", response.MimeTypeUnknown ? "unknown" : "reported");
            _writer.WriteString(
                "responseBodySize",
                response.ContentSize < 0
                    ? "unknown"
                    : response.ContentSizeClaimed ? "har-claimed" : "stored");
            _writer.WriteString("timing", timing.ZeroPlaceholder ? "xmat-elapsed" : "har-total");
            _writer.WriteString("harTimings", timing.ZeroPlaceholder ? "zero-placeholder" : "reported");
            _writer.WriteString("wireFraming", "unavailable");
            _writer.WriteString("transferSizes", "unavailable");
            WriteBodyAvailability(
                "requestBody",
                request.Body,
                request.BodyUnavailable ? null : request.PrivateBody ? "xmat-base64" : "utf8-transcoded",
                request.UnavailableReason);
            WriteBodyAvailability(
                "responseBody",
                response.Body,
                response.Available ? "base64-content" : null,
                response.Available ? null : response.UnavailableReason);
            _writer.WriteEndObject();
            if (timing.ElapsedMilliseconds.HasValue)
            {
                _writer.WriteStartObject("claims");
                _writer.WriteNumber("elapsedMilliseconds", timing.ElapsedMilliseconds.Value);
                _writer.WriteString("elapsedKind", "xmat-capture-elapsed");
                _writer.WriteEndObject();
            }
            _writer.WriteEndObject();
        }

        private static string HeaderHistoryValue(HeaderProvenance provenance) =>
            provenance == HeaderProvenance.Uninspectable ? "uninspectable" : "unknown";

        private void WriteBodyAvailability(
            string name,
            byte[] body,
            string representation,
            string reason = null)
        {
            _writer.WriteStartObject(name);
            if (representation != null)
            {
                _writer.WriteString("state", "available");
                _writer.WriteNumber("byteLength", body.LongLength);
                _writer.WriteString("representation", representation);
            }
            else
            {
                _writer.WriteString("state", "unavailable");
                _writer.WriteString("reason", reason);
            }
            _writer.WriteEndObject();
        }

        private void WriteHeaders(IReadOnlyList<KeyValuePair<string, string>> headers)
        {
            _writer.WriteStartArray("headers");
            foreach (KeyValuePair<string, string> header in headers)
            {
                _writer.WriteStartObject();
                _writer.WriteString("name", header.Key);
                _writer.WriteString("value", header.Value);
                _writer.WriteEndObject();
            }
            _writer.WriteEndArray();
        }

        private static void WriteBase64Value(Utf8JsonWriter writer, byte[] bytes)
        {
            const int SegmentBytes = 12 * 1024;
            if (bytes.Length == 0)
            {
                writer.WriteStringValueSegment(ReadOnlySpan<char>.Empty, isFinalSegment: true);
                return;
            }
            for (var offset = 0; offset < bytes.Length; offset += SegmentBytes)
            {
                int count = Math.Min(SegmentBytes, bytes.Length - offset);
                bool final = offset + count == bytes.Length;
                writer.WriteBase64StringSegment(bytes.AsSpan(offset, count), isFinalSegment: final);
                if (!final)
                {
                    writer.Flush();
                }
            }
        }

        private static string RequestUrl(
            IReadOnlyDictionary<string, object> values,
            HttpHead request,
            bool sanitized)
        {
            if (Uri.TryCreate(request.Target, UriKind.Absolute, out Uri absolute) &&
                HarCaptureReader.IsHttpScheme(absolute.Scheme))
            {
                return absolute.AbsoluteUri;
            }

            string scheme = Text(values, WebServiceCaptureMethod.FieldKey_RequestScheme);
            string authority = sanitized
                ? request.Headers.LastOrDefault(header =>
                    header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)).Value
                : Authority(values);
            if (!HarCaptureReader.IsHttpScheme(scheme) ||
                string.IsNullOrEmpty(authority) ||
                request.Target.Length == 0 ||
                request.Target[0] != '/')
            {
                throw new CaptureExportException(
                    CaptureExportErrorCodes.InvalidHttp,
                    OperationOutcome.InvalidInput);
            }
            string candidate = $"{scheme}://{authority}{request.Target}";
            if (!Uri.TryCreate(candidate, UriKind.Absolute, out Uri result))
            {
                throw new CaptureExportException(
                    CaptureExportErrorCodes.InvalidHttp,
                    OperationOutcome.InvalidInput);
            }
            return result.AbsoluteUri;
        }

        private static string Authority(IReadOnlyDictionary<string, object> values)
        {
            string host = Text(values, WebServiceCaptureMethod.FieldKey_RequestHost);
            string port = Text(values, WebServiceCaptureMethod.FieldKey_RequestPort);
            if (string.IsNullOrEmpty(host))
            {
                return string.Empty;
            }
            string normalized = host.Contains(':') && !host.StartsWith('[')
                ? "[" + host + "]"
                : host;
            if (string.IsNullOrEmpty(port) ||
                port == "80" && Text(values, WebServiceCaptureMethod.FieldKey_RequestScheme) == Uri.UriSchemeHttp ||
                port == "443" && Text(values, WebServiceCaptureMethod.FieldKey_RequestScheme) == Uri.UriSchemeHttps)
            {
                return normalized;
            }
            return normalized + ":" + port;
        }

        private static IEnumerable<(string Name, string Value)> Query(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri) || string.IsNullOrEmpty(uri.Query))
            {
                yield break;
            }
            foreach (string part in uri.Query.AsSpan(1).ToString().Split('&'))
            {
                int equals = part.IndexOf('=');
                string name = equals < 0 ? part : part[..equals];
                string value = equals < 0 ? string.Empty : part[(equals + 1)..];
                yield return (
                    Name: Uri.UnescapeDataString(name.Replace("+", "%2B", StringComparison.Ordinal)),
                    Value: Uri.UnescapeDataString(value.Replace("+", "%2B", StringComparison.Ordinal)));
            }
        }

        private static string Timestamp(IReadOnlyDictionary<string, object> values, string name)
        {
            string value = Text(values, name);
            if (!DateTimeOffset.TryParse(
                    value,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out DateTimeOffset timestamp))
            {
                throw new CaptureExportException(
                    CaptureExportErrorCodes.InvalidHttp,
                    OperationOutcome.InvalidInput);
            }
            return timestamp.ToString("o", CultureInfo.InvariantCulture);
        }

        private static string Text(IReadOnlyDictionary<string, object> values, string name) =>
            values.TryGetValue(name, out object value)
                ? value switch
                {
                    null => string.Empty,
                    string text => text,
                    byte[] bytes => StrictUtf8.GetString(bytes),
                    _ => Convert.ToString(value, CultureInfo.InvariantCulture),
                }
                : string.Empty;

        private static long Number(IReadOnlyDictionary<string, object> values, string name) =>
            long.TryParse(Text(values, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out long value)
                ? value
                : 0;

        private static byte[] Body(IReadOnlyDictionary<string, object> values, string name)
        {
            if (values.TryGetValue(name, out object value) && value is byte[] bytes)
            {
                return bytes;
            }
            try
            {
                return Convert.FromBase64String(Text(values, name));
            }
            catch (FormatException exception)
            {
                throw new CaptureExportException(
                    CaptureExportErrorCodes.InvalidBody,
                    OperationOutcome.InvalidInput,
                    exception);
            }
        }

        private sealed record BodyClaim(
            string State,
            string Representation,
            string Shape,
            long ByteLength,
            string Reason)
        {
            internal bool IsAvailable => State == "available";

            internal static BodyClaim Read(
                JsonObject availability,
                string name,
                string fallbackShape)
            {
                if (availability[name] is not JsonObject body)
                {
                    return new BodyClaim("unknown", null, fallbackShape, -1, null);
                }
                string state = SourceEntry.Text(body, "state");
                string representation = SourceEntry.Text(body, "representation");
                string shape = SourceEntry.Text(body, "shape") ?? fallbackShape;
                string reason = SourceEntry.Text(body, "reason");
                if (state is not ("available" or "unavailable") ||
                    state == "unavailable" && !AllowedReason(reason))
                {
                    throw SourceEntry.InvalidBody();
                }
                long byteLength = -1;
                if (SourceEntry.TryDecimal(body, "byteLength", out decimal length) &&
                    length >= 0 &&
                    length <= long.MaxValue &&
                    decimal.Truncate(length) == length)
                {
                    byteLength = decimal.ToInt64(length);
                }
                return new BodyClaim(state, representation, shape, byteLength, reason);
            }

            private static bool AllowedReason(string reason) =>
                reason is "missing" or "params-only" or "status-zero" or
                    "not-kept" or "uninspectable";
        }

        private sealed record SourceEntry(
            JsonObject Claims,
            bool HasValidTimings,
            bool IsZeroPlaceholder,
            string StartedDateTime,
            bool HasPrivateRequestBody,
            bool RequestVersionUnknown,
            bool ResponseVersionUnknown,
            bool ResponseMimeTypeUnknown,
            string ResponseMimeTypeClaim,
            long? ResponseBodySizeClaim,
            bool ResponseBodySizeInvalid,
            BodyClaim RequestBodyClaim,
            BodyClaim ResponseBodyClaim)
        {
            internal static SourceEntry Read(
                string metadata,
                HarCaptureReader.MetadataFacts facts)
            {
                if (string.IsNullOrEmpty(metadata))
                {
                    return null;
                }
                JsonObject document = HarCaptureReader.MaterializeMetadata(metadata, facts);
                if (document["schema"]?.GetValue<string>() != HarCaptureReader.Schema ||
                    document["availability"] is not JsonObject availability)
                {
                    throw new CaptureExportException(
                        CaptureExportErrorCodes.InvalidBody,
                        OperationOutcome.InvalidInput);
                }
                JsonObject claims = document["claims"] as JsonObject;
                JsonObject xmat = ValidatedXmatClaims(claims);
                bool requestVersionUnknown =
                    Text(availability, "requestVersion") == HarCaptureReader.UnknownSynthesizedHttp11 ||
                    HasEmptyVersion(claims, "request");
                bool responseVersionUnknown =
                    Text(availability, "responseVersion") == HarCaptureReader.UnknownSynthesizedHttp11 ||
                    HasEmptyVersion(claims, "response");
                bool responseMimeTypeUnknown = Text(availability, "responseMimeType") == "unknown";
                string responseMimeTypeClaim = ResponseMimeType(claims);
                long? responseBodySizeClaim = ResponseBodySize(
                    availability,
                    claims,
                    out bool responseBodySizeInvalid);
                BodyClaim requestBodyClaim = BodyClaim.Read(
                    availability,
                    "requestBody",
                    RequestShape(claims, xmat));
                BodyClaim responseBodyClaim = BodyClaim.Read(
                    availability,
                    "responseBody",
                    ResponseShape(claims));
                if (claims == null)
                {
                    if (!requestVersionUnknown && !responseVersionUnknown)
                    {
                        throw new CaptureExportException(
                            CaptureExportErrorCodes.InvalidBody,
                            OperationOutcome.InvalidInput);
                    }
                    return new SourceEntry(
                        null,
                        false,
                        false,
                        null,
                        false,
                        requestVersionUnknown,
                        responseVersionUnknown,
                        responseMimeTypeUnknown,
                        responseMimeTypeClaim,
                        responseBodySizeClaim,
                        responseBodySizeInvalid,
                        requestBodyClaim,
                        responseBodyClaim);
                }
                ValidateBodyClaims(claims, xmat, requestBodyClaim, responseBodyClaim);
                string timing = availability["timing"]?.GetValue<string>();
                string profile = availability["harTimings"]?.GetValue<string>();
                bool valid = timing == "har-total" && profile == "reported" && ValidTimings(claims);
                bool placeholder = profile == "zero-placeholder" && PlaceholderTimings(claims);
                string started = claims["startedDateTime"]?.GetValue<string>();
                if (string.IsNullOrEmpty(started) ||
                    claims["request"] is not JsonObject ||
                    claims["response"] is not JsonObject ||
                    claims["cache"] is not JsonObject ||
                    claims["timings"] is not JsonObject)
                {
                    throw new CaptureExportException(
                        CaptureExportErrorCodes.InvalidBody,
                        OperationOutcome.InvalidInput);
                }
                try
                {
                    started = XmlConvert.ToDateTimeOffset(started).ToString("O", CultureInfo.InvariantCulture);
                    claims["startedDateTime"] = started;
                }
                catch (FormatException exception)
                {
                    throw new CaptureExportException(
                        CaptureExportErrorCodes.InvalidBody,
                        OperationOutcome.InvalidInput,
                        exception);
                }
                bool privateRequestBody = xmat?["requestBody"] is JsonObject;
                return new SourceEntry(
                    claims,
                    valid,
                    placeholder,
                    started,
                    privateRequestBody,
                    requestVersionUnknown,
                    responseVersionUnknown,
                    responseMimeTypeUnknown,
                    responseMimeTypeClaim,
                    responseBodySizeClaim,
                    responseBodySizeInvalid,
                    requestBodyClaim,
                    responseBodyClaim);
            }

            internal bool CanWriteDirectly(HarTimingPolicy policy) =>
                Claims != null &&
                !ResponseBodySizeInvalid &&
                (HasValidTimings || IsZeroPlaceholder && policy == HarTimingPolicy.ZeroPlaceholder);

            internal bool WriteDirect(
                Utf8JsonWriter writer,
                IReadOnlyDictionary<string, object> values)
            {
                byte[] requestBody = Body(values, WebServiceCaptureMethod.FieldKey_RequestBody);
                byte[] responseBody = Body(values, WebServiceCaptureMethod.FieldKey_ResponseBody);
                string requestHead = HarExportWriter.Text(
                    values,
                    WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders);
                string responseHead = HarExportWriter.Text(
                    values,
                    WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders);
                if (RequestBodyClaim.IsAvailable &&
                    HasHeader(
                        HttpHead.Parse(requestHead, request: true).Headers,
                        RequestReplayDraft.RequestBodyNotKeptHeader))
                {
                    return false;
                }
                if (ResponseBodyClaim.IsAvailable &&
                    !string.IsNullOrEmpty(responseHead) &&
                    HasHeader(
                        HttpHead.Parse(responseHead, request: false).Headers,
                        RequestReplayDraft.ResponseBodyNotKeptHeader))
                {
                    return false;
                }
                if (!ApplyRequestBody(requestBody) || !ApplyResponseBody(responseBody))
                {
                    return false;
                }
                WriteClaims(
                    writer,
                    requestBody,
                    responseBody,
                    WebProxyCaptureSchema.HeaderProvenanceOf(values));
                return true;
            }

            internal static string Text(JsonObject parent, string name) =>
                parent[name] is JsonValue scalar && scalar.TryGetValue(out string value) ? value : null;

            private static bool HasEmptyVersion(JsonObject claims, string message) =>
                claims != null &&
                claims[message] is JsonObject head &&
                Text(head, "httpVersion") == string.Empty;

            private static JsonObject ValidatedXmatClaims(JsonObject claims)
            {
                if (claims == null || !claims.TryGetPropertyValue("_xmat", out JsonNode value))
                {
                    return null;
                }
                if (value is not JsonObject xmat ||
                    Text(xmat, "schema") != HarCaptureReader.Schema)
                {
                    throw InvalidBody();
                }
                return xmat;
            }

            private static string RequestShape(JsonObject claims, JsonObject xmat)
            {
                if (claims != null &&
                    claims["request"] is JsonObject request &&
                    request["postData"] is JsonObject postData)
                {
                    if (postData.ContainsKey("text"))
                    {
                        return "post-data-text";
                    }
                    if (postData.ContainsKey("params"))
                    {
                        return "post-data-params";
                    }
                }
                return xmat?["requestBody"] is JsonObject ? "xmat-private" : "no-post-data";
            }

            private static string ResponseShape(JsonObject claims) =>
                claims != null &&
                claims["response"] is JsonObject response &&
                response["content"] is JsonObject content &&
                content.ContainsKey("text")
                    ? "content-text"
                    : "content-missing";

            private static string ResponseMimeType(JsonObject claims) =>
                claims != null &&
                claims["response"] is JsonObject response &&
                response["content"] is JsonObject content
                    ? Text(content, "mimeType")
                    : null;

            private static long? ResponseBodySize(
                JsonObject availability,
                JsonObject claims,
                out bool invalid)
            {
                SizeClaim claim = ReadSizeClaim(claims);
                bool hasInterpretation = availability.ContainsKey("responseBodySize");
                string interpretation = Text(availability, "responseBodySize");
                if (interpretation == "invalid")
                {
                    if (claim.Kind != SizeClaimKind.Invalid)
                    {
                        throw InvalidBody();
                    }
                    invalid = true;
                    return null;
                }
                if (interpretation == "unknown")
                {
                    if (claim.Kind != SizeClaimKind.Unknown)
                    {
                        throw InvalidBody();
                    }
                    invalid = false;
                    return null;
                }
                if (interpretation == "har-claimed")
                {
                    if (TryDecimal(availability, "responseBodySizeValue", out decimal interpreted) &&
                        interpreted >= 0 &&
                        interpreted <= long.MaxValue &&
                        decimal.Truncate(interpreted) == interpreted &&
                        claim.Kind == SizeClaimKind.Known &&
                        claim.Value == decimal.ToInt64(interpreted))
                    {
                        invalid = false;
                        return decimal.ToInt64(interpreted);
                    }
                    throw InvalidBody();
                }
                if (hasInterpretation)
                {
                    throw InvalidBody();
                }
                if (claim.Kind == SizeClaimKind.Known)
                {
                    invalid = false;
                    return claim.Value;
                }
                if (claim.Kind == SizeClaimKind.Unknown)
                {
                    invalid = false;
                    return null;
                }
                invalid = true;
                return null;
            }

            private static SizeClaim ReadSizeClaim(JsonObject claims)
            {
                if (claims == null ||
                    claims["response"] is not JsonObject response ||
                    response["content"] is not JsonObject content ||
                    !TryNumber(content, "size", out decimal? decimalSize, out _))
                {
                    return new SizeClaim(SizeClaimKind.Invalid, null);
                }
                if (decimalSize == -1)
                {
                    return new SizeClaim(SizeClaimKind.Unknown, null);
                }
                if (decimalSize.HasValue &&
                    decimalSize.Value >= 0 &&
                    decimalSize.Value <= long.MaxValue &&
                    decimal.Truncate(decimalSize.Value) == decimalSize.Value)
                {
                    return new SizeClaim(
                        SizeClaimKind.Known,
                        decimal.ToInt64(decimalSize.Value));
                }
                return new SizeClaim(SizeClaimKind.Invalid, null);
            }

            private readonly record struct SizeClaim(
                SizeClaimKind Kind,
                long? Value);

            private enum SizeClaimKind
            {
                Invalid,
                Unknown,
                Known,
            }

            private static void ValidateBodyClaims(
                JsonObject claims,
                JsonObject xmat,
                BodyClaim requestBody,
                BodyClaim responseBody)
            {
                if (claims["response"] is not JsonObject response ||
                    response["content"] is not JsonObject content)
                {
                    throw InvalidBody();
                }
                string encoding = Text(content, "encoding");
                if (responseBody.IsAvailable &&
                    (responseBody.Shape != "content-text" ||
                        responseBody.Representation is not ("base64-content" or "utf8-transcoded") ||
                        responseBody.Representation == "base64-content" && encoding != "base64" ||
                        responseBody.Representation == "utf8-transcoded" &&
                        !string.IsNullOrEmpty(encoding)))
                {
                    throw InvalidBody();
                }
                if (requestBody.IsAvailable)
                {
                    bool hasPostData = claims["request"] is JsonObject request &&
                        request["postData"] is JsonObject;
                    bool hasPrivateBody = xmat?["requestBody"] is JsonObject;
                    bool valid = requestBody.Shape switch
                    {
                        "post-data-text" =>
                            requestBody.Representation == "utf8-transcoded" && hasPostData,
                        "xmat-private" =>
                            requestBody.Representation == "xmat-base64" && hasPrivateBody,
                        "no-post-data" =>
                            requestBody.Representation == "utf8-transcoded" &&
                            requestBody.ByteLength == 0,
                        _ => false,
                    };
                    if (!valid)
                    {
                        throw InvalidBody();
                    }
                }
            }

            private bool ApplyRequestBody(byte[] body)
            {
                if (Claims["request"] is not JsonObject request)
                {
                    throw InvalidBody();
                }
                JsonObject postData = request["postData"] as JsonObject;
                JsonObject privateBody = ValidatedXmatClaims(Claims)?["requestBody"] as JsonObject;
                postData?.Remove("text");
                privateBody?.Remove("data");
                if (!RequestBodyClaim.IsAvailable)
                {
                    return RequestBodyClaim.State != "unknown";
                }
                DemandBodyLength(RequestBodyClaim, body);
                switch (RequestBodyClaim.Shape)
                {
                    case "post-data-text" when postData != null:
                        return true;
                    case "no-post-data":
                        return true;
                    case "xmat-private" when privateBody != null:
                        return true;
                    default:
                        return false;
                }
            }

            private bool ApplyResponseBody(byte[] body)
            {
                if (Claims["response"] is not JsonObject response ||
                    response["content"] is not JsonObject content)
                {
                    throw InvalidBody();
                }
                content.Remove("text");
                if (!ResponseBodyClaim.IsAvailable)
                {
                    return ResponseBodyClaim.State != "unknown";
                }
                DemandBodyLength(ResponseBodyClaim, body);
                if (ResponseBodyClaim.Shape != "content-text")
                {
                    return false;
                }
                if (ResponseBodyClaim.Representation == "base64-content")
                {
                    return true;
                }
                if (ResponseBodyClaim.Representation == "utf8-transcoded")
                {
                    return true;
                }
                return false;
            }

            private void WriteClaims(
                Utf8JsonWriter writer,
                byte[] requestBody,
                byte[] responseBody,
                HeaderProvenance provenance)
            {
                writer.WriteStartObject();
                var wroteXmat = false;
                JsonObject xmat = ValidatedXmatClaims(Claims);
                foreach (KeyValuePair<string, JsonNode> property in Claims)
                {
                    writer.WritePropertyName(property.Key);
                    if (property.Key == "request" && property.Value is JsonObject request)
                    {
                        WriteRequestClaims(writer, request, requestBody);
                    }
                    else if (property.Key == "response" && property.Value is JsonObject response)
                    {
                        WriteResponseClaims(writer, response, responseBody);
                    }
                    else if (property.Key == "_xmat")
                    {
                        WriteXmatClaims(writer, xmat, requestBody, provenance);
                        wroteXmat = true;
                    }
                    else
                    {
                        HarCaptureReader.WriteJsonNode(writer, property.Value);
                    }
                }
                if (!wroteXmat)
                {
                    writer.WritePropertyName("_xmat");
                    WriteXmatClaims(writer, null, requestBody, provenance);
                }
                writer.WriteEndObject();
            }

            private void WriteRequestClaims(
                Utf8JsonWriter writer,
                JsonObject request,
                byte[] body)
            {
                writer.WriteStartObject();
                foreach (KeyValuePair<string, JsonNode> property in request)
                {
                    writer.WritePropertyName(property.Key);
                    if (property.Key == "postData" && property.Value is JsonObject postData)
                    {
                        WritePostDataClaims(writer, postData, body);
                    }
                    else
                    {
                        HarCaptureReader.WriteJsonNode(writer, property.Value);
                    }
                }
                writer.WriteEndObject();
            }

            private void WritePostDataClaims(
                Utf8JsonWriter writer,
                JsonObject postData,
                byte[] body)
            {
                writer.WriteStartObject();
                foreach (KeyValuePair<string, JsonNode> property in postData)
                {
                    if (property.Key == "text")
                    {
                        continue;
                    }
                    writer.WritePropertyName(property.Key);
                    HarCaptureReader.WriteJsonNode(writer, property.Value);
                }
                if (RequestBodyClaim.IsAvailable &&
                    RequestBodyClaim.Shape == "post-data-text")
                {
                    writer.WritePropertyName("text");
                    HarCaptureReader.WriteStringValue(writer, DecodeUtf8(body));
                }
                writer.WriteEndObject();
            }

            private void WriteResponseClaims(
                Utf8JsonWriter writer,
                JsonObject response,
                byte[] body)
            {
                writer.WriteStartObject();
                foreach (KeyValuePair<string, JsonNode> property in response)
                {
                    writer.WritePropertyName(property.Key);
                    if (property.Key == "content" && property.Value is JsonObject content)
                    {
                        WriteContentClaims(writer, content, body);
                    }
                    else
                    {
                        HarCaptureReader.WriteJsonNode(writer, property.Value);
                    }
                }
                writer.WriteEndObject();
            }

            private void WriteContentClaims(
                Utf8JsonWriter writer,
                JsonObject content,
                byte[] body)
            {
                writer.WriteStartObject();
                foreach (KeyValuePair<string, JsonNode> property in content)
                {
                    if (property.Key == "text")
                    {
                        continue;
                    }
                    writer.WritePropertyName(property.Key);
                    HarCaptureReader.WriteJsonNode(writer, property.Value);
                }
                if (ResponseBodyClaim.IsAvailable &&
                    ResponseBodyClaim.Shape == "content-text")
                {
                    writer.WritePropertyName("text");
                    if (ResponseBodyClaim.Representation == "base64-content")
                    {
                        WriteBase64Value(writer, body);
                    }
                    else
                    {
                        HarCaptureReader.WriteStringValue(writer, DecodeUtf8(body));
                    }
                }
                writer.WriteEndObject();
            }

            private void WriteXmatClaims(
                Utf8JsonWriter writer,
                JsonObject xmat,
                byte[] requestBody,
                HeaderProvenance provenance)
            {
                writer.WriteStartObject();
                writer.WriteString("schema", HarCaptureReader.Schema);
                if (xmat != null)
                {
                    foreach (KeyValuePair<string, JsonNode> property in xmat)
                    {
                        if (property.Key is "schema" or "headerHistory")
                        {
                            continue;
                        }
                        writer.WritePropertyName(property.Key);
                        if (property.Key == "requestBody" &&
                            property.Value is JsonObject privateBody)
                        {
                            WritePrivateBodyClaims(writer, privateBody, requestBody);
                        }
                        else
                        {
                            HarCaptureReader.WriteJsonNode(writer, property.Value);
                        }
                    }
                }
                writer.WriteString("headerHistory", HeaderHistoryValue(provenance));
                writer.WriteEndObject();
            }

            private void WritePrivateBodyClaims(
                Utf8JsonWriter writer,
                JsonObject privateBody,
                byte[] body)
            {
                writer.WriteStartObject();
                foreach (KeyValuePair<string, JsonNode> property in privateBody)
                {
                    if (property.Key == "data")
                    {
                        continue;
                    }
                    writer.WritePropertyName(property.Key);
                    HarCaptureReader.WriteJsonNode(writer, property.Value);
                }
                if (RequestBodyClaim.IsAvailable &&
                    RequestBodyClaim.Shape == "xmat-private")
                {
                    writer.WritePropertyName("data");
                    WriteBase64Value(writer, body);
                }
                writer.WriteEndObject();
            }

            private static void DemandBodyLength(BodyClaim claim, byte[] body)
            {
                if (claim.ByteLength != body.LongLength)
                {
                    throw InvalidBody();
                }
            }

            private static string DecodeUtf8(byte[] body)
            {
                try
                {
                    return StrictUtf8.GetString(body);
                }
                catch (DecoderFallbackException exception)
                {
                    throw new CaptureExportException(
                        CaptureExportErrorCodes.InvalidBody,
                        OperationOutcome.InvalidInput,
                        exception);
                }
            }

            internal static CaptureExportException InvalidBody() =>
                new(CaptureExportErrorCodes.InvalidBody, OperationOutcome.InvalidInput);

            private static bool ValidTimings(JsonObject claims)
            {
                if (claims["timings"] is not JsonObject timings ||
                    !TryDecimal(claims, "time", out decimal total) ||
                    !TryDecimal(timings, "send", out decimal send) ||
                    !TryDecimal(timings, "wait", out decimal wait) ||
                    !TryDecimal(timings, "receive", out decimal receive) ||
                    total < 0 || send < 0 || wait < 0 || receive < 0)
                {
                    return false;
                }
                decimal sum = send + wait + receive;
                foreach (string name in OptionalTimingNames)
                {
                    if (!timings.ContainsKey(name))
                    {
                        continue;
                    }
                    if (!TryDecimal(timings, name, out decimal value) || value != -1 && value < 0)
                    {
                        return false;
                    }
                    if (value >= 0)
                    {
                        sum += value;
                    }
                }
                if (timings.ContainsKey("ssl") &&
                    (!TryDecimal(timings, "ssl", out decimal ssl) || ssl != -1 && ssl < 0))
                {
                    return false;
                }
                return decimal.Abs(total - sum) <= HarCaptureReader.TimingToleranceMilliseconds;
            }

            private static bool PlaceholderTimings(JsonObject claims)
            {
                if (claims["timings"] is not JsonObject timings ||
                    !TryDecimal(claims, "time", out decimal total) ||
                    !TryDecimal(timings, "send", out decimal send) ||
                    !TryDecimal(timings, "wait", out decimal wait) ||
                    !TryDecimal(timings, "receive", out decimal receive))
                {
                    return false;
                }
                return total == 0 && send == 0 && wait == 0 && receive == 0;
            }

            internal static bool TryDecimal(JsonObject parent, string name, out decimal value)
            {
                value = 0;
                return parent[name] is JsonValue scalar && scalar.TryGetValue(out value);
            }

            private static bool TryNumber(
                JsonObject parent,
                string name,
                out decimal? decimalValue,
                out double? floatingPoint)
            {
                decimalValue = null;
                floatingPoint = null;
                if (parent[name] is not JsonValue scalar)
                {
                    return false;
                }
                if (scalar.TryGetValue(out decimal decimalResult))
                {
                    decimalValue = decimalResult;
                    return true;
                }
                if (scalar.TryGetValue(out double floatingResult) && double.IsFinite(floatingResult))
                {
                    floatingPoint = floatingResult;
                    return true;
                }
                return false;
            }
        }

        private sealed record TimingOutput(
            decimal Time,
            JsonObject Timings,
            bool ZeroPlaceholder,
            decimal? ElapsedMilliseconds)
        {
            internal static TimingOutput From(
                IReadOnlyDictionary<string, object> values,
                SourceEntry source,
                HarTimingPolicy policy)
            {
                if (source?.HasValidTimings == true)
                {
                    return new TimingOutput(
                        source.Claims["time"].GetValue<decimal>(),
                        ReportedTimings(source.Claims["timings"].AsObject()),
                        false,
                        null);
                }
                if (policy != HarTimingPolicy.ZeroPlaceholder)
                {
                    throw new CaptureExportException(
                        CaptureExportErrorCodes.HarTimingsUnavailable,
                        OperationOutcome.InvalidInput);
                }
                decimal? elapsed = Elapsed(values);
                return new TimingOutput(
                    0,
                    new JsonObject
                    {
                        ["send"] = 0,
                        ["wait"] = 0,
                        ["receive"] = 0,
                    },
                    true,
                    elapsed);
            }

            private static JsonObject ReportedTimings(JsonObject source)
            {
                var result = new JsonObject();
                foreach (string name in HarTimingNames)
                {
                    if (!source.ContainsKey(name))
                    {
                        continue;
                    }
                    if (!SourceEntry.TryDecimal(source, name, out decimal value))
                    {
                        throw SourceEntry.InvalidBody();
                    }
                    result[name] = JsonValue.Create(value);
                }
                return result;
            }

            private static decimal? Elapsed(IReadOnlyDictionary<string, object> values)
            {
                string startText = Text(values, WebServiceCaptureMethod.FieldKey_RequestTimestamp);
                string endText = Text(values, WebServiceCaptureMethod.FieldKey_ResponseTimestamp);
                if (!DateTimeOffset.TryParse(
                        startText,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind,
                        out DateTimeOffset start) ||
                    !DateTimeOffset.TryParse(
                        endText,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind,
                        out DateTimeOffset end))
                {
                    return null;
                }
                return (decimal)(end - start).TotalMilliseconds;
            }
        }

        private sealed record RequestOutput(
            string Method,
            string Url,
            string Version,
            IReadOnlyList<KeyValuePair<string, string>> Headers,
            byte[] Body,
            string TextBody,
            string MimeType,
            bool PrivateBody,
            bool BodyUnavailable,
            string UnavailableReason)
        {
            internal long BodyLength => Body.LongLength;

            internal static RequestOutput From(
                HttpHead head,
                byte[] body,
                string url,
                bool bodyOmitted,
                SourceEntry source)
            {
                string mimeType = LastHeader(head.Headers, "Content-Type") ?? "application/octet-stream";
                string contentEncoding = CombinedHeader(head.Headers, "Content-Encoding");
                string text = null;
                bool privateBody = false;
                string sourceReason = source?.RequestBodyClaim.State == "unavailable"
                    ? source.RequestBodyClaim.Reason ?? "missing"
                    : null;
                string unavailableReason = sourceReason ??
                    (bodyOmitted
                        ? "uninspectable"
                        : HasHeader(head.Headers, RequestReplayDraft.RequestBodyNotKeptHeader)
                            ? "not-kept"
                            : null);
                bool sourceText = source?.RequestBodyClaim.IsAvailable == true &&
                    source.RequestBodyClaim.Shape == "post-data-text";
                bool sourcePrivate = source?.RequestBodyClaim.IsAvailable == true &&
                    source.RequestBodyClaim.Shape == "xmat-private";
                if (unavailableReason == null && (body.Length != 0 || sourceText || sourcePrivate))
                {
                    bool compatible = !sourcePrivate && ContentCodings(contentEncoding).Count == 0;
                    compatible &= CompatibleTextEncoding(mimeType, body);
                    if (compatible)
                    {
                        try
                        {
                            text = StrictUtf8.GetString(body);
                        }
                        catch (DecoderFallbackException)
                        {
                            privateBody = true;
                        }
                    }
                    else
                    {
                        privateBody = true;
                    }
                }
                return new RequestOutput(
                    head.Method,
                    url,
                    source?.RequestVersionUnknown == true ? string.Empty : head.Version,
                    head.Headers,
                    body,
                    text,
                    mimeType,
                    privateBody,
                    unavailableReason != null,
                    unavailableReason);
            }

            private static bool CompatibleTextEncoding(string mimeType, byte[] body)
            {
                string charset = mimeType.Split(';')
                    .Select(part => part.Trim())
                    .FirstOrDefault(part => part.StartsWith("charset=", StringComparison.OrdinalIgnoreCase));
                if (charset == null)
                {
                    return true;
                }
                string value = charset["charset=".Length..].Trim().Trim('"');
                if (value.Equals("utf-8", StringComparison.OrdinalIgnoreCase) ||
                    value.Equals("utf8", StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
                return value.Equals("us-ascii", StringComparison.OrdinalIgnoreCase) &&
                    body.All(item => item <= 0x7F);
            }
        }

        private sealed record ResponseOutput(
            int Status,
            string StatusText,
            string Version,
            bool HeadAvailable,
            IReadOnlyList<KeyValuePair<string, string>> Headers,
            byte[] Body,
            long ContentSize,
            bool ContentSizeClaimed,
            string MimeType,
            bool MimeTypeUnknown,
            bool Available,
            long StoredBodyBytes,
            long? Compression,
            string UnavailableReason)
        {
            internal static ResponseOutput From(
                IReadOnlyDictionary<string, object> values,
                HttpHead head,
                byte[] body,
                bool sanitized,
                SourceEntry source,
                bool bodyOmitted,
                CancellationToken cancellationToken)
            {
                if (head == null)
                {
                    bool bodyAvailable = !sanitized &&
                        !bodyOmitted &&
                        source?.ResponseBodyClaim.IsAvailable == true &&
                        source.ResponseBodyClaim.ByteLength == body.LongLength;
                    string claimedMimeType = sanitized
                        ? "x-unknown"
                        : source?.ResponseMimeTypeClaim ?? "x-unknown";
                    long? claimedSize = source?.ResponseBodyClaim.State == "unavailable"
                        ? source.ResponseBodySizeClaim
                        : null;
                    long size = bodyAvailable ? body.LongLength : claimedSize ?? -1;
                    return new ResponseOutput(
                        0,
                        string.Empty,
                        string.Empty,
                        false,
                        Array.Empty<KeyValuePair<string, string>>(),
                        bodyAvailable ? body : Array.Empty<byte>(),
                        size,
                        !bodyAvailable && claimedSize.HasValue,
                        claimedMimeType,
                        sanitized ||
                            source?.ResponseMimeTypeUnknown == true ||
                            claimedMimeType == "x-unknown",
                        bodyAvailable,
                        bodyAvailable ? body.LongLength : -1,
                        null,
                        bodyAvailable
                            ? null
                            : source?.ResponseBodyClaim.Reason ?? "status-zero");
                }
                if (Number(values, WebProxyCaptureSchema.ResponseBodyTruncatedAt) > 0 && !sanitized)
                {
                    throw new CaptureExportException(
                        CaptureExportErrorCodes.HarContentUnavailable,
                        OperationOutcome.InvalidInput);
                }
                string contentEncoding = CombinedHeader(head.Headers, "Content-Encoding");
                string sourceReason = source?.ResponseBodyClaim.State == "unavailable"
                    ? source.ResponseBodyClaim.Reason ?? "missing"
                    : null;
                string unavailableReason = sourceReason ??
                    (bodyOmitted
                        ? "uninspectable"
                        : HasHeader(head.Headers, RequestReplayDraft.ResponseBodyNotKeptHeader)
                            ? "not-kept"
                            : null);
                byte[] decoded = unavailableReason != null ||
                    sanitized ||
                    source?.Claims != null && string.IsNullOrWhiteSpace(contentEncoding)
                        ? body
                        : DecodeContent(body, contentEncoding, cancellationToken);
                DemandMessage(head.Raw, decoded);
                long? compression = source?.Claims == null &&
                    !string.IsNullOrWhiteSpace(contentEncoding) &&
                    decoded.LongLength > body.LongLength
                        ? decoded.LongLength - body.LongLength
                        : null;
                string mimeType = LastHeader(head.Headers, "Content-Type");
                bool mimeTypeUnknown = source?.ResponseMimeTypeUnknown == true;
                if (mimeType == null)
                {
                    mimeType = "x-unknown";
                    mimeTypeUnknown = true;
                }
                bool available = unavailableReason == null;
                long? unavailableSize = source?.ResponseBodyClaim.State == "unavailable"
                    ? source.ResponseBodySizeClaim
                    : null;
                long contentSize = available ? decoded.LongLength : unavailableSize ?? -1;
                return new ResponseOutput(
                    head.Status,
                    head.StatusText,
                    source?.ResponseVersionUnknown == true ? string.Empty : head.Version,
                    true,
                    head.Headers,
                    decoded,
                    contentSize,
                    !available && unavailableSize.HasValue,
                    mimeType,
                    mimeTypeUnknown,
                    available,
                    unavailableReason == null ? body.LongLength : -1,
                    unavailableReason == null ? compression : null,
                    unavailableReason);
            }
        }

        private sealed record HttpHead(
            string Raw,
            string Method,
            string Target,
            int Status,
            string StatusText,
            string Version,
            IReadOnlyList<KeyValuePair<string, string>> Headers)
        {
            internal static HttpHead Parse(string value, bool request)
            {
                if (string.IsNullOrEmpty(value) ||
                    StrictUtf8.GetByteCount(value) > HarCaptureReader.MaximumMessageBytes)
                {
                    throw new CaptureExportException(
                        CaptureExportErrorCodes.InvalidHttp,
                        OperationOutcome.InvalidInput);
                }
                string[] lines = value.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
                if (lines.Length == 0 || lines.Any(line => line.Contains('\r') || line.Contains('\0')))
                {
                    throw new CaptureExportException(
                        CaptureExportErrorCodes.InvalidHttp,
                        OperationOutcome.InvalidInput);
                }
                var headers = new List<KeyValuePair<string, string>>();
                for (var index = 1; index < lines.Length; index++)
                {
                    if (lines[index].Length == 0)
                    {
                        continue;
                    }
                    int colon = lines[index].IndexOf(':');
                    if (colon <= 0)
                    {
                        throw new CaptureExportException(
                            CaptureExportErrorCodes.InvalidHttp,
                            OperationOutcome.InvalidInput);
                    }
                    headers.Add(new(
                        lines[index][..colon],
                        lines[index][(colon + 1)..].TrimStart(' ', '\t')));
                }
                if (request)
                {
                    int first = lines[0].IndexOf(' ');
                    int last = lines[0].LastIndexOf(' ');
                    if (first <= 0)
                    {
                        throw new CaptureExportException(
                            CaptureExportErrorCodes.InvalidHttp,
                            OperationOutcome.InvalidInput);
                    }
                    string target = last == first ? lines[0][(first + 1)..] : lines[0][(first + 1)..last];
                    string version = last == first ? string.Empty : lines[0][(last + 1)..];
                    return new HttpHead(
                        value,
                        lines[0][..first],
                        target,
                        0,
                        null,
                        version,
                        headers);
                }

                string[] status = lines[0].Split(' ', 3);
                bool unknownVersion = int.TryParse(
                    status[0],
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out int code);
                if (!unknownVersion &&
                    (status.Length < 2 ||
                        !int.TryParse(status[1], NumberStyles.None, CultureInfo.InvariantCulture, out code)))
                {
                    throw new CaptureExportException(
                        CaptureExportErrorCodes.InvalidHttp,
                        OperationOutcome.InvalidInput);
                }
                int firstSpace = lines[0].IndexOf(' ');
                string statusText;
                if (unknownVersion)
                {
                    statusText = firstSpace < 0 ? string.Empty : lines[0][(firstSpace + 1)..].TrimStart(' ');
                }
                else
                {
                    statusText = status.Length == 3 ? status[2] : string.Empty;
                }
                return new HttpHead(
                    value,
                    null,
                    null,
                    code,
                    statusText,
                    unknownVersion ? string.Empty : status[0],
                    headers);
            }
        }

        private static string LastHeader(IReadOnlyList<KeyValuePair<string, string>> headers, string name) =>
            headers.LastOrDefault(header => header.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;

        private static bool HasHeader(IReadOnlyList<KeyValuePair<string, string>> headers, string name) =>
            headers.Any(header => header.Key.Equals(name, StringComparison.OrdinalIgnoreCase));

        private static string CombinedHeader(
            IReadOnlyList<KeyValuePair<string, string>> headers,
            string name) =>
            string.Join(
                ",",
                headers.Where(header => header.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
                    .Select(header => header.Value));

        private static byte[] DecodeTransferFraming(
            HttpHead head,
            byte[] body,
            bool allowed,
            CancellationToken cancellationToken)
        {
            if (!allowed)
            {
                return body;
            }
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                byte[] decoded = ChunkedBodyDecoder.DecodeIfFramed(
                    CombinedHeader(head.Headers, "Transfer-Encoding"),
                    body,
                    HarCaptureReader.MaximumMessageBytes);
                cancellationToken.ThrowIfCancellationRequested();
                return decoded;
            }
            catch (InvalidDataException exception)
            {
                throw new CaptureExportException(
                    CaptureExportErrorCodes.HarContentUnavailable,
                    OperationOutcome.InvalidInput,
                    exception);
            }
        }

        private static byte[] DecodeContent(
            byte[] body,
            string contentEncoding,
            CancellationToken cancellationToken)
        {
            List<string> encodings = ContentCodings(contentEncoding);
            byte[] decoded = body;
            foreach (string encoding in encodings.AsEnumerable().Reverse())
            {
                cancellationToken.ThrowIfCancellationRequested();
                decoded = DecodeOne(decoded, encoding, cancellationToken);
            }
            if (decoded.LongLength > HarCaptureReader.MaximumMessageBytes)
            {
                throw new CaptureExportException(
                    CaptureExportErrorCodes.HarContentUnavailable,
                    OperationOutcome.InvalidInput);
            }
            return decoded;
        }

        private static List<string> ContentCodings(string contentEncoding)
        {
            List<string> encodings = (contentEncoding ?? string.Empty)
                .Split(',')
                .Select(value => value.Trim().ToLowerInvariant())
                .Where(value => value.Length != 0 && value != "identity")
                .ToList();
            if (encodings.Count > 3)
            {
                throw new CaptureExportException(
                    CaptureExportErrorCodes.HarContentUnavailable,
                    OperationOutcome.InvalidInput);
            }
            return encodings;
        }

        private static byte[] DecodeOne(
            byte[] body,
            string encoding,
            CancellationToken cancellationToken)
        {
            if (encoding is not ("gzip" or "x-gzip" or "deflate" or "br"))
            {
                throw new CaptureExportException(
                    CaptureExportErrorCodes.HarContentUnavailable,
                    OperationOutcome.InvalidInput);
            }
            try
            {
                return Inflate(
                    body,
                    encoding,
                    rawDeflate: false,
                    cancellationToken: cancellationToken);
            }
            catch (InvalidDataException) when (encoding == "deflate")
            {
                try
                {
                    return Inflate(
                        body,
                        encoding,
                        rawDeflate: true,
                        cancellationToken: cancellationToken);
                }
                catch (Exception exception) when (
                    exception is InvalidDataException or InvalidOperationException or IOException)
                {
                    throw new CaptureExportException(
                        CaptureExportErrorCodes.HarContentUnavailable,
                        OperationOutcome.InvalidInput,
                        exception);
                }
            }
            catch (Exception exception) when (
                exception is InvalidDataException or InvalidOperationException or IOException)
            {
                throw new CaptureExportException(
                    CaptureExportErrorCodes.HarContentUnavailable,
                    OperationOutcome.InvalidInput,
                    exception);
            }
        }

        private static byte[] Inflate(
            byte[] body,
            string encoding,
            bool rawDeflate,
            CancellationToken cancellationToken)
        {
            using var input = new MemoryStream(body, writable: false);
            using Stream decoder = encoding switch
            {
                "gzip" or "x-gzip" => new GZipStream(input, CompressionMode.Decompress),
                "deflate" when rawDeflate => new DeflateStream(input, CompressionMode.Decompress),
                "deflate" => new ZLibStream(input, CompressionMode.Decompress),
                "br" => new BrotliStream(input, CompressionMode.Decompress),
                _ => throw new InvalidDataException(),
            };
            using var output = new MemoryStream();
            var buffer = new byte[64 * 1024];
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = decoder.Read(buffer, 0, buffer.Length);
                if (read == 0)
                {
                    return output.ToArray();
                }
                if (output.Length + read > HarCaptureReader.MaximumMessageBytes)
                {
                    throw new CaptureExportException(
                        CaptureExportErrorCodes.HarContentUnavailable,
                        OperationOutcome.InvalidInput);
                }
                output.Write(buffer, 0, read);
            }
        }

        private static void DemandMessage(string head, byte[] body)
        {
            if (StrictUtf8.GetByteCount(head) + body.LongLength > HarCaptureReader.MaximumMessageBytes)
            {
                throw new CaptureExportException(
                    CaptureExportErrorCodes.HarContentUnavailable,
                    OperationOutcome.InvalidInput);
            }
        }
    }
}
