// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Buffers;
using System.Buffers.Text;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Xml;
using XMAT.DataAbstractionLayer;
using XMAT.Operations.Analysis;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;

namespace XMAT.Operations.Captures
{
    internal sealed record HarCaptureReadResult(
        ProxyConnectionsCollection Records,
        bool PagesDropped,
        int NormalizedEntries,
        int TimingUnavailableEntries,
        int SkippedWebSocketEntries);

    internal enum HarCaptureFailure
    {
        Malformed,
        Limit,
        Unsupported,
    }

    internal sealed class HarCaptureException : Exception
    {
        internal HarCaptureException(HarCaptureFailure failure, Exception innerException = null)
            : base("The HAR input is invalid.", innerException)
        {
            Failure = failure;
        }

        internal HarCaptureFailure Failure { get; }
    }

    internal static class HarCaptureReader
    {
        internal sealed record MetadataFacts(
            bool IsPresent,
            bool HasValidTimings,
            bool HasUnavailableResponse,
            bool HasUnknownRequestVersion,
            bool HasUnknownResponseVersion)
        {
            internal static MetadataFacts Absent { get; } = new(false, false, false, false, false);
        }

        internal sealed class MetadataReference
        {
            private readonly string _metadata;
            private MetadataFacts _facts;

            internal MetadataReference(string metadata)
            {
                _metadata = metadata ?? string.Empty;
            }

            private MetadataReference(string metadata, MetadataFacts facts)
            {
                ArgumentNullException.ThrowIfNull(facts);
                _metadata = metadata ?? string.Empty;
                _facts = facts;
            }

            [TestSeam]
            internal static readonly Func<string, MetadataFacts, MetadataReference> FromFactsForTest =
                (metadata, facts) => new(metadata, facts);

            internal MetadataFacts GetFacts() =>
                _facts ??= ReadMetadataFacts(_metadata);
        }

        internal const string Schema = "xmat-har/1";
        internal const string UnknownSynthesizedHttp11 = "unknown-synthesized-http/1.1";
        internal const int MaximumJsonDepth = 64;
        internal const int MaximumMetadataJsonDepth = MaximumJsonDepth + 4;
        internal const int MaximumPropertyNameBytes = 256;
        internal const int MaximumUrlBytes = 64 * 1024;
        internal const int MaximumScalarBytes = 1024 * 1024;
        internal const int MaximumNumberBytes = 1024;
        internal const int InitialTokenBufferBytes = 64 * 1024;
        internal const int MaximumHeadersPerMessage = 16_384;
        internal const int MaximumMessageBytes = 16 * 1024 * 1024;
        internal const int MaximumTokensPerEntry = 262_144;
        internal const int MaximumTokensPerFile = 4_194_304;
        internal const decimal TimingToleranceMilliseconds = 0.001m;
        private const int RetainedTokenBytes = 64;
        private const int RawNumberNodeBytes = 192;

        private static readonly UTF8Encoding StrictUtf8 = new(false, true);
        private static readonly string[] OptionalTimingNames = ["blocked", "dns", "connect"];

        internal static HarCaptureReadResult Read(
            Stream input,
            AnalysisLimits limits,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(input);
            ArgumentNullException.ThrowIfNull(limits);
            try
            {
                var parser = new Parser(input, limits, cancellationToken);
                return parser.Read();
            }
            catch (HarCaptureException)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception exception) when (exception is JsonException or DecoderFallbackException)
            {
                throw new HarCaptureException(HarCaptureFailure.Malformed, exception);
            }
        }

        internal static MetadataFacts ReadMetadataFacts(string metadata)
        {
            if (string.IsNullOrEmpty(metadata))
            {
                return MetadataFacts.Absent;
            }
            try
            {
                ValidateMetadata(metadata, CancellationToken.None);
                using JsonDocument document = JsonDocument.Parse(
                    metadata,
                    new JsonDocumentOptions { MaxDepth = MaximumMetadataJsonDepth });
                JsonElement root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    Text(root, "schema") != Schema ||
                    !root.TryGetProperty("availability", out JsonElement availability) ||
                    availability.ValueKind != JsonValueKind.Object)
                {
                    throw new HarCaptureException(HarCaptureFailure.Malformed);
                }
                bool validTimings = Text(availability, "timing") == "har-total";
                bool unavailableResponse = Text(availability, "responseHead") == "unavailable";
                bool unknownRequestVersion =
                    Text(availability, "requestVersion") == UnknownSynthesizedHttp11 ||
                    HasEmptyClaimedVersion(root, "request");
                bool unknownResponseVersion =
                    Text(availability, "responseVersion") == UnknownSynthesizedHttp11 ||
                    HasEmptyClaimedVersion(root, "response");
                ValidateMetadataShape(root, unknownRequestVersion, unknownResponseVersion);
                return new MetadataFacts(
                    true,
                    validTimings,
                    unavailableResponse,
                    unknownRequestVersion,
                    unknownResponseVersion);
            }
            catch (JsonException exception)
            {
                throw new HarCaptureException(HarCaptureFailure.Malformed, exception);
            }
        }

        internal static JsonObject ReadMetadata(string metadata, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(metadata);
            MetadataFacts facts = ReadMetadataFacts(metadata);
            cancellationToken.ThrowIfCancellationRequested();
            return MaterializeMetadata(metadata, facts);
        }

        internal static JsonObject MaterializeMetadata(string metadata, MetadataFacts facts)
        {
            ArgumentNullException.ThrowIfNull(metadata);
            ArgumentNullException.ThrowIfNull(facts);
            Demand(facts.IsPresent);
            try
            {
                return JsonNode.Parse(
                    metadata,
                    documentOptions: new JsonDocumentOptions
                    {
                        MaxDepth = MaximumMetadataJsonDepth,
                    }) as JsonObject ??
                    throw new HarCaptureException(HarCaptureFailure.Malformed);
            }
            catch (JsonException exception)
            {
                throw new HarCaptureException(HarCaptureFailure.Malformed, exception);
            }
        }

        internal static void WriteJsonNode(Utf8JsonWriter writer, JsonNode node)
        {
            ArgumentNullException.ThrowIfNull(writer);
            if (node == null)
            {
                writer.WriteNullValue();
                return;
            }
            if (node is JsonObject item)
            {
                writer.WriteStartObject();
                foreach (KeyValuePair<string, JsonNode> property in item)
                {
                    writer.WritePropertyName(property.Key);
                    WriteJsonNode(writer, property.Value);
                }
                writer.WriteEndObject();
                return;
            }
            if (node is JsonArray array)
            {
                writer.WriteStartArray();
                foreach (JsonNode value in array)
                {
                    WriteJsonNode(writer, value);
                }
                writer.WriteEndArray();
                return;
            }
            if (node is not JsonValue scalar)
            {
                throw new HarCaptureException(HarCaptureFailure.Malformed);
            }
            if (scalar.TryGetValue(out string text))
            {
                WriteStringValue(writer, text);
                return;
            }
            if (scalar.TryGetValue(out JsonElement element))
            {
                if (element.ValueKind == JsonValueKind.String)
                {
                    WriteStringValue(writer, element.GetString());
                }
                else
                {
                    element.WriteTo(writer);
                }
                return;
            }
            if (scalar.TryGetValue(out decimal number))
            {
                writer.WriteNumberValue(number);
                return;
            }
            if (scalar.TryGetValue(out int integer))
            {
                writer.WriteNumberValue(integer);
                return;
            }
            if (scalar.TryGetValue(out long longInteger))
            {
                writer.WriteNumberValue(longInteger);
                return;
            }
            if (scalar.TryGetValue(out double floatingPoint))
            {
                writer.WriteNumberValue(floatingPoint);
                return;
            }
            if (scalar.TryGetValue(out bool boolean))
            {
                writer.WriteBooleanValue(boolean);
                return;
            }
            throw new HarCaptureException(HarCaptureFailure.Malformed);
        }

        internal static void WriteStringValue(Utf8JsonWriter writer, string value)
        {
            const int SegmentCharacters = 16 * 1024;
            if (value.Length == 0)
            {
                writer.WriteStringValueSegment(ReadOnlySpan<char>.Empty, isFinalSegment: true);
                return;
            }
            var offset = 0;
            while (offset < value.Length)
            {
                int count = Math.Min(SegmentCharacters, value.Length - offset);
                if (offset + count < value.Length && char.IsHighSurrogate(value[offset + count - 1]))
                {
                    count--;
                }
                bool final = offset + count == value.Length;
                writer.WriteStringValueSegment(
                    value.AsSpan(offset, count),
                    isFinalSegment: final);
                if (!final)
                {
                    writer.Flush();
                }
                offset += count;
            }
        }

        private static void ValidateMetadata(string metadata, CancellationToken cancellationToken)
        {
            AnalysisLimits limits = AnalysisLimits.Default;
            int byteCount;
            try
            {
                byteCount = StrictUtf8.GetByteCount(metadata);
            }
            catch (EncoderFallbackException exception)
            {
                throw new HarCaptureException(HarCaptureFailure.Malformed, exception);
            }
            if (byteCount > limits.MaxEntryBytes)
            {
                Limit();
            }
            if (MetadataStorageBytes(metadata, byteCount) > limits.MaxEntryBytes)
            {
                Limit();
            }
            byte[] bytes = StrictUtf8.GetBytes(metadata);
            using (var input = new MemoryStream(bytes, writable: false))
            {
                new Parser(input, limits, cancellationToken).ValidateMetadata();
            }
        }

        internal static string CreateVersionAvailabilityMetadata(
            bool unknownRequestVersion,
            bool unknownResponseVersion)
        {
            var availability = new JsonObject();
            if (unknownRequestVersion)
            {
                availability["requestVersion"] = UnknownSynthesizedHttp11;
            }
            if (unknownResponseVersion)
            {
                availability["responseVersion"] = UnknownSynthesizedHttp11;
            }
            return new JsonObject
            {
                ["schema"] = Schema,
                ["availability"] = availability,
            }.ToJsonString();
        }

        private static bool HasEmptyClaimedVersion(JsonElement metadata, string message) =>
            metadata.TryGetProperty("claims", out JsonElement claims) &&
            claims.ValueKind == JsonValueKind.Object &&
            claims.TryGetProperty(message, out JsonElement head) &&
            head.ValueKind == JsonValueKind.Object &&
            Text(head, "httpVersion") == string.Empty;

        private static string Text(JsonElement parent, string name) =>
            !parent.TryGetProperty(name, out JsonElement value)
                ? null
                : value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : throw new HarCaptureException(HarCaptureFailure.Malformed);

        private static void ValidateMetadataShape(
            JsonElement metadata,
            bool unknownRequestVersion,
            bool unknownResponseVersion)
        {
            foreach (JsonProperty property in metadata.EnumerateObject())
            {
                if (property.Name is not ("schema" or "claims" or "availability"))
                {
                    throw new HarCaptureException(HarCaptureFailure.Malformed);
                }
            }
            if (!metadata.TryGetProperty("claims", out JsonElement claims))
            {
                if (!unknownRequestVersion && !unknownResponseVersion)
                {
                    throw new HarCaptureException(HarCaptureFailure.Malformed);
                }
                return;
            }
            if (claims.ValueKind != JsonValueKind.Object ||
                Text(claims, "startedDateTime") == null ||
                !IsObject(claims, "request") ||
                !IsObject(claims, "response") ||
                !IsObject(claims, "cache") ||
                !IsObject(claims, "timings") ||
                !metadata.TryGetProperty("availability", out JsonElement availability) ||
                Text(availability, "timing") == null ||
                Text(availability, "harTimings") == null ||
                Text(availability, "responseHead") == null)
            {
                throw new HarCaptureException(HarCaptureFailure.Malformed);
            }
            ValidateBodyAvailability(availability, "requestBody");
            ValidateBodyAvailability(availability, "responseBody");
        }

        private static bool IsObject(JsonElement parent, string name) =>
            parent.TryGetProperty(name, out JsonElement value) &&
            value.ValueKind == JsonValueKind.Object;

        private static void ValidateBodyAvailability(JsonElement availability, string name)
        {
            if (!availability.TryGetProperty(name, out JsonElement body))
            {
                return;
            }
            if (body.ValueKind != JsonValueKind.Object)
            {
                throw new HarCaptureException(HarCaptureFailure.Malformed);
            }
            string state = Text(body, "state");
            string reason = Text(body, "reason");
            if (state is not ("available" or "unavailable") ||
                state == "unavailable" &&
                reason is not ("missing" or "params-only" or "status-zero" or
                    "not-kept" or "uninspectable"))
            {
                throw new HarCaptureException(HarCaptureFailure.Malformed);
            }
        }

        private static long MetadataStorageBytes(string metadata, int utf8Bytes = -1)
        {
            long encoded = utf8Bytes >= 0 ? utf8Bytes : StrictUtf8.GetByteCount(metadata);
            return CheckedAdd(encoded, checked(2L * metadata.Length));
        }

        internal static bool IsHttpScheme(string scheme) =>
            string.Equals(scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

        private static bool IsWebSocketScheme(string scheme) =>
            string.Equals(scheme, "ws", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(scheme, "wss", StringComparison.OrdinalIgnoreCase);

        private enum JsonPath
        {
            Other,
            Entry,
            Request,
            RequestPostData,
            RequestPostDataText,
            Response,
            ResponseContent,
            ResponseContentText,
            Xmat,
            XmatRequestBody,
            XmatRequestBodyData,
            MetadataRoot,
            MetadataEntry,
            MetadataXmat,
            MetadataEnvelope,
        }

        private sealed class Parser
        {
            private readonly TokenReader _tokens;
            private readonly AnalysisLimits _limits;
            private readonly CancellationToken _cancellationToken;
            private readonly ProxyConnectionsCollection _records = new();
            private readonly EntryBudget _documentBudget;
            private long _aggregateRetainedBytes;
            private bool _pagesDropped;
            private int _entryCount;
            private int _normalizedEntries;
            private int _timingUnavailableEntries;
            private int _skippedWebSocketEntries;

            internal Parser(Stream input, AnalysisLimits limits, CancellationToken cancellationToken)
            {
                _limits = limits;
                _cancellationToken = cancellationToken;
                _documentBudget = new EntryBudget(limits.MaxEntryBytes);
                _tokens = new TokenReader(input, limits.MaxEntryBytes, cancellationToken);
            }

            internal HarCaptureReadResult Read()
            {
                Token root = _tokens.Read(MaximumScalarBytes, _documentBudget);
                Demand(root.Type == JsonTokenType.StartObject);
                var rootNames = new HashSet<string>(StringComparer.Ordinal);
                var sawLog = false;
                while (true)
                {
                    Token property = _tokens.Read(MaximumPropertyNameBytes, _documentBudget);
                    if (property.Type == JsonTokenType.EndObject)
                    {
                        break;
                    }
                    Demand(property.Type == JsonTokenType.PropertyName && rootNames.Add(property.Text));
                    if (property.Text == "log")
                    {
                        Demand(!sawLog);
                        ParseLog(_tokens.Read(MaximumScalarBytes, _documentBudget));
                        sawLog = true;
                    }
                    else
                    {
                        var budget = new EntryBudget(_limits.MaxEntryBytes);
                        Token value = _tokens.Read(
                            MaximumScalarBytes,
                            budget,
                            retainNumber: false);
                        Skip(value, budget, JsonPath.Other);
                    }
                }

                Demand(sawLog);
                Demand(!_tokens.TryRead(MaximumScalarBytes, out _));
                return new HarCaptureReadResult(
                    _records,
                    _pagesDropped,
                    _normalizedEntries,
                    _timingUnavailableEntries,
                    _skippedWebSocketEntries);
            }

            internal void ValidateMetadata()
            {
                var totalBudget = new EntryBudget(
                    _limits.MaxEntryBytes,
                    MaximumTokensPerEntry + 1024);
                var claimsBudget = new EntryBudget(
                    _limits.MaxEntryBytes,
                    MaximumTokensPerEntry,
                    totalBudget);
                Token root = _tokens.Read(MaximumScalarBytes, totalBudget);
                _ = Node(
                    root,
                    totalBudget,
                    false,
                    JsonPath.MetadataRoot,
                    MaximumMetadataJsonDepth,
                    metadataClaimsBudget: claimsBudget,
                    metadataEnvelopeBudget: totalBudget);
                Demand(!_tokens.TryRead(MaximumScalarBytes, out _));
            }

            private void ParseLog(Token first)
            {
                Demand(first.Type == JsonTokenType.StartObject);
                var names = new HashSet<string>(StringComparer.Ordinal);
                string version = null;
                var sawCreator = false;
                var sawEntries = false;
                while (true)
                {
                    Token property = _tokens.Read(MaximumPropertyNameBytes, _documentBudget);
                    if (property.Type == JsonTokenType.EndObject)
                    {
                        break;
                    }
                    Demand(property.Type == JsonTokenType.PropertyName && names.Add(property.Text));
                    switch (property.Text)
                    {
                        case "version":
                            version = Text(_tokens.Read(
                                MaximumScalarBytes,
                                _documentBudget));
                            break;
                        case "creator":
                        {
                            Demand(!sawCreator);
                            var creatorBudget = new EntryBudget(_limits.MaxEntryBytes);
                            ParseCreator(
                                _tokens.Read(MaximumScalarBytes, creatorBudget),
                                creatorBudget);
                            sawCreator = true;
                            break;
                        }
                        case "entries":
                            Demand(!sawEntries);
                            ParseEntries(_tokens.Read(MaximumScalarBytes, _documentBudget));
                            sawEntries = true;
                            break;
                        case "pages":
                        {
                            var pagesBudget = new EntryBudget(_limits.MaxEntryBytes);
                            Skip(
                                _tokens.Read(
                                    MaximumScalarBytes,
                                    pagesBudget,
                                    retainNumber: false),
                                pagesBudget,
                                JsonPath.Other);
                            _pagesDropped = true;
                            break;
                        }
                        default:
                        {
                            var extensionBudget = new EntryBudget(_limits.MaxEntryBytes);
                            Skip(
                                _tokens.Read(
                                    MaximumScalarBytes,
                                    extensionBudget,
                                    retainNumber: false),
                                extensionBudget,
                                JsonPath.Other);
                            break;
                        }
                    }
                }

                Demand(version != null && sawCreator && sawEntries);
                if (version != "1.2")
                {
                    throw new HarCaptureException(HarCaptureFailure.Unsupported);
                }
            }

            private void ParseCreator(Token first, EntryBudget budget)
            {
                Demand(first.Type == JsonTokenType.StartObject);
                var names = new HashSet<string>(StringComparer.Ordinal);
                string creatorName = null;
                string creatorVersion = null;
                while (true)
                {
                    Token property = _tokens.Read(MaximumPropertyNameBytes, budget);
                    if (property.Type == JsonTokenType.EndObject)
                    {
                        break;
                    }
                    Demand(property.Type == JsonTokenType.PropertyName && names.Add(property.Text));
                    Token value = _tokens.Read(
                        MaximumScalarBytes,
                        budget,
                        retainNumber: false);
                    if (property.Text == "name")
                    {
                        creatorName = Text(value);
                    }
                    else if (property.Text == "version")
                    {
                        creatorVersion = Text(value);
                    }
                    else
                    {
                        Skip(value, budget, JsonPath.Other);
                    }
                }
                Demand(!string.IsNullOrEmpty(creatorName) && !string.IsNullOrEmpty(creatorVersion));
            }

            private void ParseEntries(Token first)
            {
                Demand(first.Type == JsonTokenType.StartArray);
                while (true)
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                    var budget = new EntryBudget(_limits.MaxEntryBytes);
                    Token item = _tokens.Read(MaximumScalarBytes, budget);
                    if (item.Type == JsonTokenType.EndArray)
                    {
                        return;
                    }
                    if (_entryCount >= _limits.MaxRecords)
                    {
                        Limit();
                    }
                    _entryCount++;
                    JsonObject entry = Node(item, budget, true, JsonPath.Entry) as JsonObject;
                    Demand(entry != null);
                    ProxyConnectionModel record = Map(
                        entry,
                        _entryCount,
                        out bool pagerefDropped,
                        out bool normalized,
                        out bool timingUnavailable,
                        out bool skippedWebSocket);
                    _pagesDropped |= pagerefDropped;
                    if (skippedWebSocket)
                    {
                        _skippedWebSocketEntries++;
                        continue;
                    }
                    if (normalized)
                    {
                        _normalizedEntries++;
                    }
                    if (timingUnavailable)
                    {
                        _timingUnavailableEntries++;
                    }
                    long retained = RetainedBytes(record);
                    if (retained > _limits.MaxEntryBytes)
                    {
                        Limit();
                    }
                    _aggregateRetainedBytes = CheckedAdd(_aggregateRetainedBytes, retained);
                    if (_aggregateRetainedBytes > _limits.MaxTotalRetainedBytes)
                    {
                        Limit();
                    }
                    _records.Add(record);
                }
            }

            private ProxyConnectionModel Map(
                JsonObject entry,
                int ordinal,
                out bool pagerefDropped,
                out bool normalized,
                out bool timingUnavailable,
                out bool skippedWebSocket)
            {
                normalized = false;
                skippedWebSocket = false;
                pagerefDropped = entry.Remove("pageref");
                string startedText = RequiredText(entry, "startedDateTime");
                DateTimeOffset started = ParseStartedDateTime(startedText);
                string normalizedStarted = started.ToString("O", CultureInfo.InvariantCulture);
                entry["startedDateTime"] = normalizedStarted;
                var sourceClaims = new JsonObject();
                if (startedText != normalizedStarted)
                {
                    sourceClaims["originalStartedDateTime"] = startedText;
                }
                JsonObject request = RequiredObject(entry, "request");
                JsonObject response = RequiredObject(entry, "response");
                _ = RequiredObject(entry, "cache");
                JsonObject timings = RequiredObject(entry, "timings");
                Timing timing = ReadTiming(entry, timings, out bool missingTimings);
                normalized |= missingTimings;
                timingUnavailable = timing.Kind == "unavailable";
                RequestData requestData = ReadRequest(
                    entry,
                    request,
                    sourceClaims,
                    ref normalized);
                ResponseData responseData = ReadResponse(
                    response,
                    sourceClaims,
                    ref normalized);
                if (IsWebSocketScheme(requestData.Scheme))
                {
                    skippedWebSocket = true;
                    return null;
                }
                bool hasResponseTimestamp = responseData.Available && timing.Kind == "har-total";
                HeaderProvenance headerProvenance = ReadHeaderHistory(entry);
                DateTime requestTime;
                TimeSpan duration;
                try
                {
                    requestTime = started.LocalDateTime;
                    duration = hasResponseTimestamp
                        ? TimeSpan.FromMilliseconds(decimal.ToDouble(timing.Total))
                        : TimeSpan.Zero;
                    if (hasResponseTimestamp)
                    {
                        _ = ProxyConnectionModel.EndOf(requestTime, duration);
                    }
                }
                catch (Exception exception) when (
                    exception is ArgumentOutOfRangeException or OverflowException)
                {
                    throw new HarCaptureException(HarCaptureFailure.Malformed, exception);
                }

                var model = new ProxyConnectionModel(
                    ordinal,
                    responseData.Status,
                    requestTime,
                    duration,
                    requestData.Scheme,
                    requestData.Authority,
                    requestData.Method,
                    requestData.Path,
                    requestData.Head,
                    requestData.Body,
                    responseData.Head,
                    responseData.Body,
                    "0.0.0.0");
                model.SetImportedIdentity(ordinal, ordinal);
                model.SetImportedAuthority(requestData.Host, requestData.Port);
                model.SetImportedTiming(requestTime, duration, hasResponseTimestamp);
                model.SetHeaderProvenance(headerProvenance);
                JsonObject availability = Availability(requestData, responseData, timing);
                RemoveBodyPayloads(entry);
                JsonObject claims = entry;
                NormalizeSourceExtension(
                    claims,
                    availability,
                    timing,
                    sourceClaims,
                    headerProvenance);
                JsonObject metadata = new()
                {
                    ["schema"] = Schema,
                    ["claims"] = claims,
                    ["availability"] = availability,
                };
                long retainedWithoutMetadata = RetainedBytes(model);
                long entryRemaining = _limits.MaxEntryBytes - retainedWithoutMetadata;
                long aggregateRemaining =
                    _limits.MaxTotalRetainedBytes - _aggregateRetainedBytes - retainedWithoutMetadata;
                string serialized = SerializeMetadata(metadata, Math.Min(entryRemaining, aggregateRemaining));
                HarCaptureReader.ValidateMetadata(serialized, _cancellationToken);
                model.SetHarMetadata(serialized);
                return model;
            }

            private RequestData ReadRequest(
                JsonObject entry,
                JsonObject request,
                JsonObject sourceClaims,
                ref bool normalized)
            {
                string method = RequiredText(request, "method");
                DemandToken(method);
                string urlText = RequiredText(request, "url");
                if (Utf8ByteCount(urlText) > MaximumUrlBytes)
                {
                    Limit();
                }
                Demand(urlText.Length != 0 && !HasUrlOrVersionControl(urlText));
                Uri url = ParseRequestUri(urlText);
                Demand(string.IsNullOrEmpty(url.Fragment));
                if (!IsHttpScheme(url.Scheme) && !IsWebSocketScheme(url.Scheme))
                {
                    throw Unsupported();
                }
                string absoluteUrl = url.AbsoluteUri;
                string sourceVersion = RequiredText(request, "httpVersion");
                string version = Version(sourceVersion, ref normalized, out bool versionUnknown);
                if (!versionUnknown && sourceVersion != version)
                {
                    sourceClaims["originalRequestHttpVersion"] = sourceVersion;
                    request["httpVersion"] = version;
                }
                JsonArray headers = RequiredArray(request, "headers");
                _ = RequiredArray(request, "cookies");
                _ = RequiredArray(request, "queryString");
                _ = RequiredDecimal(request, "headersSize");
                decimal bodySize = RequiredDecimal(request, "bodySize");
                BodyData body = RequestBody(entry, request, bodySize, ref normalized);
                bool decoded = body.Representation != "xmat-base64";
                string requestLine = $"{method} {absoluteUrl} {version}";
                string head = Head(
                    requestLine,
                    headers,
                    removeContentCoding: decoded,
                    utf8Text: body.Representation == "utf8-transcoded",
                    ref normalized);
                DemandMessage(head, body.Bytes);
                string path = url.PathAndQuery;
                if (string.IsNullOrEmpty(path))
                {
                    path = "/";
                }
                string port = url.Port.ToString(CultureInfo.InvariantCulture);
                string authority = url.IdnHost + ":" + port;
                return new RequestData(
                    method,
                    url.Scheme,
                    url.IdnHost,
                    port,
                    authority,
                    path,
                    head,
                    body.Bytes,
                    body.State,
                    body.Representation,
                    body.Reason,
                    body.Shape,
                    versionUnknown);
            }

            private ResponseData ReadResponse(
                JsonObject response,
                JsonObject sourceClaims,
                ref bool normalized)
            {
                decimal statusNumber = RequiredDecimal(response, "status");
                Demand(decimal.Truncate(statusNumber) == statusNumber && statusNumber is >= 0 and <= 999);
                int status = decimal.ToInt32(statusNumber);
                string statusText = RequiredText(response, "statusText");
                Demand(!HasStatusTextControl(statusText));
                string sourceVersion = RequiredText(response, "httpVersion");
                string version = Version(sourceVersion, ref normalized, out bool versionUnknown);
                if (!versionUnknown && sourceVersion != version)
                {
                    sourceClaims["originalResponseHttpVersion"] = sourceVersion;
                    response["httpVersion"] = version;
                }
                JsonArray headers = RequiredArray(response, "headers");
                _ = RequiredArray(response, "cookies");
                JsonObject content = RequiredObject(response, "content");
                _ = RequiredText(response, "redirectURL");
                _ = RequiredDecimal(response, "headersSize");
                _ = RequiredDecimal(response, "bodySize");
                long? bodySizeClaim = ReadContentSize(content, out bool invalidBodySize);
                normalized |= invalidBodySize;
                bool mimeTypeUnknown = OptionalText(content, "mimeType") == null;
                normalized |= mimeTypeUnknown;
                if (status == 0)
                {
                    return new ResponseData(
                        string.Empty,
                        string.Empty,
                        Array.Empty<byte>(),
                        false,
                        "unavailable",
                        null,
                        "status-zero",
                        "content-missing",
                        bodySizeClaim,
                        invalidBodySize,
                        versionUnknown,
                        mimeTypeUnknown);
                }
                Demand(status >= 100);
                BodyData body = ResponseBody(content);
                string statusLine =
                    $"{version} {status.ToString(CultureInfo.InvariantCulture)} {statusText}";
                string head = Head(
                    statusLine,
                    headers,
                    removeContentCoding: true,
                    utf8Text: body.Representation == "utf8-transcoded",
                    ref normalized);
                DemandMessage(head, body.Bytes);
                return new ResponseData(
                    status.ToString(CultureInfo.InvariantCulture),
                    head,
                    body.Bytes,
                    true,
                    body.State,
                    body.Representation,
                    body.Reason,
                    body.Shape,
                    bodySizeClaim,
                    invalidBodySize,
                    versionUnknown,
                    mimeTypeUnknown);
            }

            private BodyData RequestBody(
                JsonObject entry,
                JsonObject request,
                decimal bodySize,
                ref bool normalized)
            {
                JsonObject postData = OptionalObject(request, "postData");
                if (postData != null)
                {
                    _ = RequiredText(postData, "mimeType");
                }
                bool hasText = postData?.ContainsKey("text") == true;
                bool hasParameters = postData?.ContainsKey("params") == true;
                if (hasParameters)
                {
                    _ = RequiredArray(postData, "params");
                }
                if (hasText && hasParameters)
                {
                    hasParameters = false;
                    normalized = true;
                }
                JsonObject sourceExtension = OptionalObject(entry, "_xmat");
                JsonObject privateBody = sourceExtension != null &&
                    OptionalText(sourceExtension, "schema") == Schema
                    ? OptionalObject(sourceExtension, "requestBody")
                    : null;
                Demand(privateBody == null || postData == null);
                if (privateBody != null)
                {
                    if (RequiredText(privateBody, "encoding") != "base64")
                    {
                        throw Unsupported();
                    }
                    string data = RequiredText(privateBody, "data");
                    int expected = NonNegativeInt(RequiredDecimal(privateBody, "byteLength"));
                    byte[] bytes = DecodeBase64(data);
                    Demand(bytes.Length == expected);
                    return Available(bytes, "xmat-base64", "xmat-private");
                }
                if (hasText)
                {
                    return Available(
                        EncodeUtf8(RequiredText(postData, "text")),
                        "utf8-transcoded",
                        "post-data-text");
                }
                if (hasParameters)
                {
                    return Unavailable("params-only", "post-data-params");
                }
                return bodySize == 0
                    ? Available(Array.Empty<byte>(), "utf8-transcoded", "no-post-data")
                    : Unavailable("missing", "no-post-data");
            }

            private static BodyData ResponseBody(JsonObject content)
            {
                if (!content.TryGetPropertyValue("text", out JsonNode textNode))
                {
                    return Unavailable("missing", "content-missing");
                }
                if (textNode is not JsonValue scalar || !scalar.TryGetValue(out string text))
                {
                    throw new HarCaptureException(HarCaptureFailure.Malformed);
                }
                string encoding = OptionalText(content, "encoding");
                return encoding switch
                {
                    null or "" => Available(EncodeUtf8(text), "utf8-transcoded", "content-text"),
                    "base64" => Available(DecodeBase64(text), "base64-content", "content-text"),
                    _ => throw new HarCaptureException(HarCaptureFailure.Unsupported),
                };
            }

            private static Timing ReadTiming(
                JsonObject entry,
                JsonObject timings,
                out bool missingStandardTimings)
            {
                decimal total = RequiredDecimal(entry, "time");
                decimal? sendValue = OptionalDecimal(timings, "send");
                decimal? waitValue = OptionalDecimal(timings, "wait");
                decimal? receiveValue = OptionalDecimal(timings, "receive");
                missingStandardTimings =
                    !sendValue.HasValue || !waitValue.HasValue || !receiveValue.HasValue;
                bool placeholder = IsZeroPlaceholder(entry);
                if (missingStandardTimings)
                {
                    foreach (string name in OptionalTimingNames)
                    {
                        _ = OptionalDecimal(timings, name);
                    }
                    _ = OptionalDecimal(timings, "ssl");
                    Demand(!placeholder);
                    return new Timing(0, "unavailable", "missing");
                }
                decimal send = sendValue.Value;
                decimal wait = waitValue.Value;
                decimal receive = receiveValue.Value;
                bool valid = total >= 0 && send >= 0 && wait >= 0 && receive >= 0;
                decimal sum = 0;
                valid &= TryAdd(ref sum, send);
                valid &= TryAdd(ref sum, wait);
                valid &= TryAdd(ref sum, receive);
                foreach (string name in OptionalTimingNames)
                {
                    decimal? value = OptionalDecimal(timings, name);
                    if (value.HasValue)
                    {
                        valid &= value.Value == -1 || value.Value >= 0;
                        if (value.Value >= 0)
                        {
                            valid &= TryAdd(ref sum, value.Value);
                        }
                    }
                }
                decimal? ssl = OptionalDecimal(timings, "ssl");
                valid &= !ssl.HasValue || ssl.Value == -1 || ssl.Value >= 0;
                if (placeholder)
                {
                    Demand(valid && total == 0 && sum == 0 && (!ssl.HasValue || ssl.Value is -1 or 0));
                    return new Timing(total, "xmat-elapsed", "zero-placeholder");
                }
                return valid && WithinTimingTolerance(total, sum)
                    ? new Timing(total, "har-total", "reported")
                    : new Timing(0, "unavailable", "invalid");
            }

            private static bool IsZeroPlaceholder(JsonObject entry)
            {
                JsonObject extension = OptionalObject(entry, "_xmat");
                JsonObject availability = extension != null && OptionalText(extension, "schema") == Schema
                    ? OptionalObject(extension, "availability")
                    : null;
                return availability != null &&
                    OptionalText(availability, "harTimings") == "zero-placeholder";
            }

            private static HeaderProvenance ReadHeaderHistory(JsonObject entry)
            {
                JsonObject extension = OptionalObject(entry, "_xmat");
                if (extension == null || OptionalText(extension, "schema") != Schema)
                {
                    return HeaderProvenance.Unknown;
                }
                if (!extension.TryGetPropertyValue("headerHistory", out JsonNode value))
                {
                    return HeaderProvenance.Unknown;
                }
                if (value is not JsonValue scalar || !scalar.TryGetValue(out string history))
                {
                    return HeaderProvenance.Uninspectable;
                }
                return history switch
                {
                    "uninspectable" => HeaderProvenance.Uninspectable,
                    "unknown" or "noKnownLoss" => HeaderProvenance.Unknown,
                    _ => HeaderProvenance.Uninspectable,
                };
            }

            private static JsonObject Availability(
                RequestData request,
                ResponseData response,
                Timing timing)
            {
                var result = new JsonObject
                {
                    ["requestHead"] = "synthesized-har-decoded",
                    ["responseHead"] = response.Available ? "synthesized-har-decoded" : "unavailable",
                    ["requestVersion"] = request.VersionUnknown ? UnknownSynthesizedHttp11 : "reported",
                    ["responseVersion"] = !response.Available
                        ? "unavailable"
                        : response.VersionUnknown ? UnknownSynthesizedHttp11 : "reported",
                    ["responseMimeType"] = response.MimeTypeUnknown ? "unknown" : "reported",
                    ["responseBodySize"] = response.BodySizeInvalid
                        ? "invalid"
                        : response.BodySizeClaim.HasValue ? "har-claimed" : "unknown",
                    ["requestBody"] = BodyAvailability(
                        request.BodyState,
                        request.Body.Length,
                        request.BodyRepresentation,
                        request.BodyReason,
                        request.BodyShape),
                    ["responseBody"] = BodyAvailability(
                        response.BodyState,
                        response.Body.Length,
                        response.BodyRepresentation,
                        response.BodyReason,
                        response.BodyShape),
                    ["timing"] = timing.Kind,
                    ["harTimings"] = timing.Profile,
                    ["wireFraming"] = "unavailable",
                    ["transferSizes"] = "har-claimed",
                };
                if (response.BodySizeClaim.HasValue)
                {
                    result["responseBodySizeValue"] = response.BodySizeClaim.Value;
                }
                return result;
            }

            private static void NormalizeSourceExtension(
                JsonObject claims,
                JsonObject availability,
                Timing timing,
                JsonObject compatibilityClaims,
                HeaderProvenance headerProvenance)
            {
                JsonObject source = claims["_xmat"] as JsonObject;
                var normalized = new JsonObject
                {
                    ["schema"] = Schema,
                    ["headerHistory"] = HeaderHistoryValue(headerProvenance),
                    ["availability"] = availability.DeepClone(),
                };
                if (source != null && OptionalText(source, "schema") == Schema)
                {
                    if (source["requestBody"] is JsonObject privateBody)
                    {
                        source.Remove("requestBody");
                        normalized["requestBody"] = privateBody;
                    }
                    string[] extensionNames = source
                        .Where(property => property.Key.StartsWith('_') && property.Value != null)
                        .Select(property => property.Key)
                        .ToArray();
                    foreach (string name in extensionNames)
                    {
                        JsonNode value = source[name];
                        source.Remove(name);
                        normalized[name] = value;
                    }
                    if (timing.Profile == "zero-placeholder" &&
                        source["claims"] is JsonObject sourceClaims &&
                        OptionalDecimal(sourceClaims, "elapsedMilliseconds") is decimal elapsed &&
                        elapsed >= 0)
                    {
                        compatibilityClaims["elapsedMilliseconds"] = elapsed;
                        compatibilityClaims["elapsedKind"] = "untrusted-har-claim";
                    }
                }
                if (compatibilityClaims.Count != 0)
                {
                    normalized["claims"] = compatibilityClaims;
                }
                claims["_xmat"] = normalized;
            }

            private static string HeaderHistoryValue(HeaderProvenance provenance) =>
                provenance == HeaderProvenance.Uninspectable ? "uninspectable" : "unknown";

            private static JsonObject BodyAvailability(
                string state,
                int byteLength,
                string representation,
                string reason,
                string shape)
            {
                var result = new JsonObject
                {
                    ["state"] = state,
                    ["shape"] = shape,
                };
                if (state == "available")
                {
                    result["byteLength"] = byteLength;
                    result["representation"] = representation;
                    result["storage"] = "session-body";
                }
                else
                {
                    result["reason"] = reason;
                }
                return result;
            }

            private static void RemoveBodyPayloads(JsonObject entry)
            {
                if (entry["request"] is JsonObject request &&
                    request["postData"] is JsonObject postData)
                {
                    postData.Remove("text");
                }
                if (entry["response"] is JsonObject response &&
                    response["content"] is JsonObject content)
                {
                    content.Remove("text");
                }
                if (entry["_xmat"] is JsonObject xmat &&
                    xmat["requestBody"] is JsonObject requestBody)
                {
                    requestBody.Remove("data");
                }
            }

            private string Head(
                string firstLine,
                JsonArray headers,
                bool removeContentCoding,
                bool utf8Text,
                ref bool normalized)
            {
                Demand(!HasHeadControl(firstLine));
                if (headers.Count > MaximumHeadersPerMessage)
                {
                    Limit();
                }
                var result = new StringBuilder(firstLine);
                result.Append("\r\n");
                foreach (JsonNode node in headers)
                {
                    JsonObject header = node as JsonObject ??
                        throw new HarCaptureException(HarCaptureFailure.Malformed);
                    string name = RequiredText(header, "name");
                    string value = RequiredText(header, "value");
                    if (IsHttp2PseudoHeader(name))
                    {
                        normalized = true;
                        continue;
                    }
                    DemandHeaderName(name);
                    DemandHeaderValue(value);
                    if (IsFramingHeader(name) ||
                        removeContentCoding && name.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (utf8Text && name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase))
                    {
                        value = Utf8ContentType(value);
                    }
                    result.Append(name).Append(": ").Append(value).Append("\r\n");
                }
                result.Append("\r\n");
                return result.ToString();
            }

            private static string Utf8ContentType(string value)
            {
                IReadOnlyList<string> parts = SplitContentType(value);
                var result = new List<string> { parts[0].Trim() };
                result.AddRange(parts.Skip(1).Select(part => part.Trim())
                    .Where(part => !part.StartsWith("charset=", StringComparison.OrdinalIgnoreCase)));
                result.Add("charset=utf-8");
                return string.Join("; ", result);
            }

            private static IReadOnlyList<string> SplitContentType(string value)
            {
                var result = new List<string>();
                var start = 0;
                var quoted = false;
                var escaped = false;
                for (var index = 0; index < value.Length; index++)
                {
                    char current = value[index];
                    if (escaped)
                    {
                        escaped = false;
                    }
                    else if (current == '\\' && quoted)
                    {
                        escaped = true;
                    }
                    else if (current == '"')
                    {
                        quoted = !quoted;
                    }
                    else if (current == ';' && !quoted)
                    {
                        result.Add(value[start..index]);
                        start = index + 1;
                    }
                }
                result.Add(value[start..]);
                return result;
            }

            private static bool IsFramingHeader(string name) =>
                name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("Trailer", StringComparison.OrdinalIgnoreCase);

            private static bool IsHttp2PseudoHeader(string name) =>
                name is ":authority" or ":method" or ":path" or ":scheme" or ":status";

            private static void DemandHeaderName(string name)
            {
                Demand(name.Length != 0 && name.All(RequestReplayDraft.IsTokenCharacter));
            }

            private static void DemandHeaderValue(string value)
            {
                Demand(!value.Any(character => character is '\r' or '\n' or '\0' ||
                    character < ' ' && character != '\t' || character == '\u007f'));
            }

            private static void DemandToken(string value)
            {
                Demand(value.Length != 0 && value.All(RequestReplayDraft.IsTokenCharacter));
            }

            private static string Version(string value, ref bool normalized, out bool unknown)
            {
                Demand(!HasUrlOrVersionControl(value));
                unknown = false;
                if (value.Length == 0)
                {
                    unknown = true;
                    return "HTTP/1.1";
                }
                if (value.Equals("h2", StringComparison.OrdinalIgnoreCase))
                {
                    normalized |= value != "HTTP/2";
                    return "HTTP/2";
                }
                if (value.Equals("h3", StringComparison.OrdinalIgnoreCase))
                {
                    normalized |= value != "HTTP/3";
                    return "HTTP/3";
                }
                if (!value.StartsWith("HTTP/", StringComparison.OrdinalIgnoreCase) ||
                    value.Length <= "HTTP/".Length)
                {
                    throw Unsupported();
                }
                for (int index = "HTTP/".Length; index < value.Length; index++)
                {
                    if (value[index] is < '!' or > '~')
                    {
                        throw Unsupported();
                    }
                }
                string result = "HTTP/" + value["HTTP/".Length..];
                normalized |= !string.Equals(result, value, StringComparison.Ordinal);
                return result;
            }

            private static bool HasHeadControl(string value) =>
                value.Any(character => character is '\r' or '\n' or '\0');

            private static bool HasUrlOrVersionControl(string value) =>
                value.Any(character => character < ' ' || character == '\u007f');

            private static bool HasStatusTextControl(string value) =>
                value.Any(character => character < ' ' && character != '\t' || character == '\u007f');

            private static BodyData Available(byte[] bytes, string representation, string shape) =>
                new(bytes, "available", representation, null, shape);

            private static BodyData Unavailable(string reason, string shape) =>
                new(Array.Empty<byte>(), "unavailable", null, reason, shape);

            private static DateTimeOffset ParseStartedDateTime(string value)
            {
                if (!IsIsoDateTimeWithOffset(value))
                {
                    throw new HarCaptureException(HarCaptureFailure.Malformed);
                }
                try
                {
                    return XmlConvert.ToDateTimeOffset(value);
                }
                catch (Exception exception) when (
                    exception is FormatException or ArgumentOutOfRangeException)
                {
                    throw new HarCaptureException(HarCaptureFailure.Malformed, exception);
                }
            }

            private static bool IsIsoDateTimeWithOffset(string value)
            {
                if (value.Length < 20 ||
                    value[4] != '-' ||
                    value[7] != '-' ||
                    value[10] != 'T' ||
                    value[13] != ':' ||
                    value[16] != ':')
                {
                    return false;
                }
                for (var index = 0; index < 19; index++)
                {
                    if (index is 4 or 7 or 10 or 13 or 16)
                    {
                        continue;
                    }
                    if (value[index] is < '0' or > '9')
                    {
                        return false;
                    }
                }
                int zoneStart;
                if (value[^1] == 'Z')
                {
                    zoneStart = value.Length - 1;
                }
                else
                {
                    zoneStart = value.Length - 6;
                    if (zoneStart < 19 ||
                        value[zoneStart] is not ('+' or '-') ||
                        value[zoneStart + 3] != ':' ||
                        value[zoneStart + 1] is < '0' or > '9' ||
                        value[zoneStart + 2] is < '0' or > '9' ||
                        value[zoneStart + 4] is < '0' or > '9' ||
                        value[zoneStart + 5] is < '0' or > '9')
                    {
                        return false;
                    }
                }
                if (zoneStart == 19)
                {
                    return true;
                }
                if (zoneStart <= 20 || value[19] != '.')
                {
                    return false;
                }
                for (var index = 20; index < zoneStart; index++)
                {
                    if (value[index] is < '0' or > '9')
                    {
                        return false;
                    }
                }
                return true;
            }

            private static Uri ParseRequestUri(string value)
            {
                try
                {
                    var result = new Uri(value, UriKind.Absolute);
                    _ = result.IdnHost;
                    _ = result.PathAndQuery;
                    _ = result.Port;
                    return result;
                }
                catch (Exception exception) when (
                    exception is UriFormatException or ArgumentOutOfRangeException)
                {
                    throw new HarCaptureException(HarCaptureFailure.Malformed, exception);
                }
            }

            private static byte[] EncodeUtf8(string value)
            {
                try
                {
                    return StrictUtf8.GetBytes(value);
                }
                catch (EncoderFallbackException exception)
                {
                    throw new HarCaptureException(HarCaptureFailure.Malformed, exception);
                }
            }

            private static int Utf8ByteCount(string value)
            {
                try
                {
                    return StrictUtf8.GetByteCount(value);
                }
                catch (EncoderFallbackException exception)
                {
                    throw new HarCaptureException(HarCaptureFailure.Malformed, exception);
                }
            }

            private static bool WithinTimingTolerance(decimal total, decimal sum)
            {
                try
                {
                    return decimal.Abs(total - sum) <= TimingToleranceMilliseconds;
                }
                catch (OverflowException)
                {
                    return false;
                }
            }

            private static bool TryAdd(ref decimal total, decimal value)
            {
                try
                {
                    total = checked(total + value);
                    return true;
                }
                catch (OverflowException)
                {
                    return false;
                }
            }

            private static byte[] DecodeBase64(string text)
            {
                long maximum = ((long)text.Length / 4) * 3 + 3;
                if (maximum > MaximumMessageBytes)
                {
                    Limit();
                }
                try
                {
                    return Convert.FromBase64String(text);
                }
                catch (FormatException exception)
                {
                    throw new HarCaptureException(HarCaptureFailure.Malformed, exception);
                }
            }

            private static void DemandMessage(string head, byte[] body)
            {
                long bytes = CheckedAdd(Utf8ByteCount(head), body.LongLength);
                if (bytes > MaximumMessageBytes)
                {
                    Limit();
                }
            }

            private static long RetainedBytes(ProxyConnectionModel model) =>
                CheckedAdd(
                    CheckedAdd(
                        Utf8ByteCount(model.RequestLineAndHeaders),
                        model.RequestBody.LongLength),
                    CheckedAdd(
                        CheckedAdd(
                            Utf8ByteCount(model.ResponseLineAndHeaders),
                            model.ResponseBody.LongLength),
                        MetadataStorageBytes(model.HarMetadata)));

            private static string SerializeMetadata(JsonObject metadata, long maximumBytes)
            {
                if (maximumBytes <= 0)
                {
                    Limit();
                }
                var output = new BoundedBufferWriter(maximumBytes);
                using (var writer = new Utf8JsonWriter(output))
                {
                    WriteJsonNode(writer, metadata);
                    writer.Flush();
                }
                return output.ToUtf8String(maximumBytes);
            }

            private JsonNode Node(
                Token first,
                EntryBudget budget,
                bool retain,
                JsonPath path,
                int maximumDepth = MaximumJsonDepth,
                int depth = 0,
                EntryBudget metadataClaimsBudget = null,
                EntryBudget metadataEnvelopeBudget = null)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                if (depth > maximumDepth)
                {
                    Limit();
                }
                switch (first.Type)
                {
                    case JsonTokenType.StartObject:
                    {
                        JsonObject result = retain ? new JsonObject() : null;
                        var names = new HashSet<string>(StringComparer.Ordinal);
                        while (true)
                        {
                            Token property = _tokens.Read(MaximumPropertyNameBytes, budget);
                            if (property.Type == JsonTokenType.EndObject)
                            {
                                return result;
                            }
                            Demand(property.Type == JsonTokenType.PropertyName && names.Add(property.Text));
                            JsonPath childPath = ChildPath(path, property.Text);
                            bool generatedEnvelope =
                                metadataClaimsBudget != null &&
                                ReferenceEquals(budget, metadataClaimsBudget) &&
                                (path == JsonPath.MetadataEntry && property.Text == "_xmat" ||
                                    path == JsonPath.MetadataXmat &&
                                    property.Text is ("schema" or "headerHistory" or "availability" or "claims"));
                            if (generatedEnvelope)
                            {
                                budget.RemoveOwnToken(CheckedAdd(
                                    RetainedTokenBytes,
                                    checked(2L * property.Text.Length)));
                            }
                            EntryBudget childBudget = budget;
                            if (metadataClaimsBudget != null &&
                                path == JsonPath.MetadataRoot &&
                                property.Text == "claims")
                            {
                                childBudget = metadataClaimsBudget;
                            }
                            else if (metadataEnvelopeBudget != null &&
                                path == JsonPath.MetadataXmat &&
                                property.Text is ("schema" or "headerHistory" or "availability" or "claims"))
                            {
                                childBudget = metadataEnvelopeBudget;
                            }
                            Token value = _tokens.Read(
                                childBudget.MaximumNext(MaxStringBytes(childPath)),
                                childBudget,
                                retainNumber: retain);
                            if (generatedEnvelope &&
                                path == JsonPath.MetadataEntry &&
                                value.Type == JsonTokenType.StartObject)
                            {
                                childBudget.RemoveOwnToken(RetainedTokenBytes);
                            }
                            JsonNode child = Node(
                                value,
                                childBudget,
                                retain,
                                childPath,
                                maximumDepth,
                                depth + 1,
                                metadataClaimsBudget,
                                metadataEnvelopeBudget);
                            if (retain)
                            {
                                result.Add(property.Text, child);
                            }
                        }
                    }
                    case JsonTokenType.StartArray:
                    {
                        JsonArray result = retain ? new JsonArray() : null;
                        const JsonPath ItemPath = JsonPath.Other;
                        int maximumStringBytes = budget.MaximumNext(MaxStringBytes(ItemPath));
                        while (true)
                        {
                            Token value = _tokens.Read(
                                maximumStringBytes,
                                budget,
                                retainNumber: retain);
                            if (value.Type == JsonTokenType.EndArray)
                            {
                                return result;
                            }
                            JsonNode child = Node(
                                value,
                                budget,
                                retain,
                                ItemPath,
                                maximumDepth,
                                depth + 1,
                                metadataClaimsBudget,
                                metadataEnvelopeBudget);
                            if (retain)
                            {
                                result.Add(child);
                            }
                        }
                    }
                    case JsonTokenType.String:
                        return retain ? JsonValue.Create(first.Text) : null;
                    case JsonTokenType.Number:
                        if (!retain)
                        {
                            return null;
                        }
                        return first.DecimalNumber.HasValue
                            ? JsonValue.Create(first.DecimalNumber.Value)
                            : JsonNode.Parse(first.RawNumber);
                    case JsonTokenType.True:
                        return retain ? JsonValue.Create(true) : null;
                    case JsonTokenType.False:
                        return retain ? JsonValue.Create(false) : null;
                    case JsonTokenType.Null:
                        return null;
                    default:
                        throw new HarCaptureException(HarCaptureFailure.Malformed);
                }
            }

            private void Skip(Token first, EntryBudget budget, JsonPath path)
            {
                _ = Node(first, budget, false, path);
            }

            private static JsonPath ChildPath(JsonPath parent, string name) =>
                (parent, name) switch
                {
                    (JsonPath.Entry, "request") => JsonPath.Request,
                    (JsonPath.MetadataEntry, "request") => JsonPath.Request,
                    (JsonPath.Request, "postData") => JsonPath.RequestPostData,
                    (JsonPath.RequestPostData, "text") => JsonPath.RequestPostDataText,
                    (JsonPath.Entry, "response") => JsonPath.Response,
                    (JsonPath.MetadataEntry, "response") => JsonPath.Response,
                    (JsonPath.Response, "content") => JsonPath.ResponseContent,
                    (JsonPath.ResponseContent, "text") => JsonPath.ResponseContentText,
                    (JsonPath.Entry, "_xmat") => JsonPath.Xmat,
                    (JsonPath.MetadataEntry, "_xmat") => JsonPath.MetadataXmat,
                    (JsonPath.Xmat, "requestBody") => JsonPath.XmatRequestBody,
                    (JsonPath.MetadataXmat, "requestBody") => JsonPath.XmatRequestBody,
                    (JsonPath.XmatRequestBody, "data") => JsonPath.XmatRequestBodyData,
                    (JsonPath.MetadataRoot, "claims") => JsonPath.MetadataEntry,
                    (JsonPath.MetadataXmat, "schema" or "headerHistory" or "availability" or "claims") =>
                        JsonPath.MetadataEnvelope,
                    _ => JsonPath.Other,
                };

            private int MaxStringBytes(JsonPath path)
            {
                if (path == JsonPath.RequestPostDataText)
                {
                    return MaximumMessageBytes;
                }
                if (path is JsonPath.ResponseContentText or JsonPath.XmatRequestBodyData)
                {
                    const int MaximumBase64TextBytes = ((MaximumMessageBytes + 2) / 3) * 4;
                    return (int)Math.Min(_limits.MaxEntryBytes, MaximumBase64TextBytes);
                }
                return MaximumScalarBytes;
            }
        }

        private sealed class TokenReader
        {
            private readonly Stream _input;
            private readonly long _maximumTokenBytes;
            private readonly CancellationToken _cancellationToken;
            private byte[] _buffer = new byte[InitialTokenBufferBytes];
            private int _offset;
            private int _length;
            private bool _final;
            private bool _bomChecked;
            private long _fileTokens;
            private JsonReaderState _state = new(new JsonReaderOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = 1024,
            });

            internal TokenReader(Stream input, long maximumTokenBytes, CancellationToken cancellationToken)
            {
                _input = input;
                _maximumTokenBytes = maximumTokenBytes;
                _cancellationToken = cancellationToken;
            }

            internal Token Read(
                int maximumStringBytes,
                EntryBudget budget = null,
                bool retainNumber = true)
            {
                if (!TryRead(maximumStringBytes, out Token token, budget, retainNumber))
                {
                    throw new HarCaptureException(HarCaptureFailure.Malformed);
                }
                return token;
            }

            internal bool TryRead(
                int maximumStringBytes,
                out Token token,
                EntryBudget budget = null,
                bool retainNumber = true)
            {
                StringPrefixScanner prefix = null;
                InterTokenWhitespaceCompactor whitespace = null;
                while (true)
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                    Fill();
                    var reader = new Utf8JsonReader(
                        _buffer.AsSpan(_offset, _length - _offset),
                        _final,
                        _state);
                    try
                    {
                        if (reader.Read())
                        {
                            token = ToToken(ref reader, maximumStringBytes, budget, retainNumber);
                            _offset += checked((int)reader.BytesConsumed);
                            _state = reader.CurrentState;
                            return true;
                        }
                    }
                    catch (JsonException exception)
                    {
                        throw new HarCaptureException(HarCaptureFailure.Malformed, exception);
                    }

                    _offset += checked((int)reader.BytesConsumed);
                    _state = reader.CurrentState;
                    if (_final)
                    {
                        token = default;
                        return false;
                    }
                    int compacted = _offset;
                    Compact();
                    whitespace ??= new InterTokenWhitespaceCompactor();
                    whitespace.RemoveCompactedBytes(compacted);
                    whitespace.Compact(_buffer, ref _length, _cancellationToken);
                    prefix ??= new StringPrefixScanner(maximumStringBytes);
                    prefix.RemoveCompactedBytes(compacted);
                    prefix.Scan(_buffer.AsSpan(0, _length));
                    if (NumberPrefixOverLimit(_buffer.AsSpan(0, _length)))
                    {
                        Limit();
                    }
                    long pending = _length;
                    long maximum = Math.Min(
                        _maximumTokenBytes,
                        checked((maximumStringBytes * 6L) + 16));
                    if (pending > maximum)
                    {
                        Limit();
                    }
                    Grow();
                }
            }

            private Token ToToken(
                ref Utf8JsonReader reader,
                int maximumStringBytes,
                EntryBudget budget,
                bool retainNumber)
            {
                JsonTokenType type = reader.TokenType;
                if (type is JsonTokenType.String or JsonTokenType.PropertyName)
                {
                    StringMeasure measure = reader.ValueIsEscaped
                        ? MeasureEscapedString(reader.ValueSpan)
                        : MeasureUnescapedString(reader.ValueSpan);
                    if (measure.Utf8Bytes > maximumStringBytes)
                    {
                        Limit();
                    }
                    Charge(type, checked(2L * measure.Utf16Characters), budget);
                    string text;
                    try
                    {
                        text = reader.GetString();
                    }
                    catch (InvalidOperationException exception)
                    {
                        throw new HarCaptureException(HarCaptureFailure.Malformed, exception);
                    }
                    Demand(text.Length == measure.Utf16Characters);
                    return new Token(type, text, null, null);
                }
                if (type == JsonTokenType.Number)
                {
                    if (reader.ValueSpan.Length > MaximumNumberBytes)
                    {
                        Limit();
                    }
                    Charge(type, reader.ValueSpan.Length, budget);
                    Span<byte> formatted = stackalloc byte[64];
                    if (reader.TryGetDecimal(out decimal decimalNumber) &&
                        Utf8Formatter.TryFormat(decimalNumber, formatted, out int written) &&
                        reader.ValueSpan.SequenceEqual(formatted[..written]))
                    {
                        return new Token(type, null, decimalNumber, null);
                    }
                    if (!reader.TryGetDouble(out double floatingPoint) ||
                        !double.IsFinite(floatingPoint))
                    {
                        throw new HarCaptureException(HarCaptureFailure.Malformed);
                    }
                    if (!retainNumber)
                    {
                        return new Token(type, null, null, null);
                    }
                    budget?.AddRetainedBytes(RawNumberNodeBytes);
                    return new Token(
                        type,
                        null,
                        null,
                        StrictUtf8.GetString(reader.ValueSpan));
                }
                long payloadBytes = type is JsonTokenType.True or JsonTokenType.False ? 1 : 0;
                Charge(type, payloadBytes, budget);
                return new Token(type, null, null, null);
            }

            private void Charge(JsonTokenType type, long retainedPayload, EntryBudget budget)
            {
                if (type is JsonTokenType.EndObject or JsonTokenType.EndArray or JsonTokenType.None)
                {
                    return;
                }
                _fileTokens = CheckedAdd(_fileTokens, 1);
                if (_fileTokens > MaximumTokensPerFile)
                {
                    Limit();
                }
                budget?.AddToken(CheckedAdd(RetainedTokenBytes, retainedPayload));
            }

            private static bool NumberPrefixOverLimit(ReadOnlySpan<byte> pending)
            {
                var start = 0;
                while (start < pending.Length &&
                    pending[start] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or
                        (byte)':' or (byte)',')
                {
                    start++;
                }
                if (start == pending.Length ||
                    pending[start] != (byte)'-' &&
                    (pending[start] < (byte)'0' || pending[start] > (byte)'9'))
                {
                    return false;
                }
                int length = 0;
                for (int index = start; index < pending.Length; index++)
                {
                    byte item = pending[index];
                    if (item is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or
                        (byte)',' or (byte)']' or (byte)'}')
                    {
                        break;
                    }
                    length++;
                    if (length > MaximumNumberBytes)
                    {
                        return true;
                    }
                }
                return false;
            }

            private static StringMeasure MeasureUnescapedString(ReadOnlySpan<byte> value)
            {
                try
                {
                    return new StringMeasure(value.Length, StrictUtf8.GetCharCount(value));
                }
                catch (DecoderFallbackException exception)
                {
                    throw new HarCaptureException(HarCaptureFailure.Malformed, exception);
                }
            }

            private static StringMeasure MeasureEscapedString(ReadOnlySpan<byte> value)
            {
                int utf8Bytes = 0;
                int utf16Characters = 0;
                var index = 0;
                while (index < value.Length)
                {
                    int slash = value[index..].IndexOf((byte)'\\');
                    int segmentLength = slash < 0 ? value.Length - index : slash;
                    if (segmentLength != 0)
                    {
                        StringMeasure segment = MeasureUnescapedString(value.Slice(index, segmentLength));
                        utf8Bytes = checked(utf8Bytes + segment.Utf8Bytes);
                        utf16Characters = checked(utf16Characters + segment.Utf16Characters);
                        index += segmentLength;
                    }
                    if (index == value.Length)
                    {
                        break;
                    }
                    if (++index >= value.Length)
                    {
                        throw new HarCaptureException(HarCaptureFailure.Malformed);
                    }
                    byte escaped = value[index++];
                    if (escaped != (byte)'u')
                    {
                        if (escaped != (byte)'"' &&
                            escaped != (byte)'\\' &&
                            escaped != (byte)'/' &&
                            escaped != (byte)'b' &&
                            escaped != (byte)'f' &&
                            escaped != (byte)'n' &&
                            escaped != (byte)'r' &&
                            escaped != (byte)'t')
                        {
                            throw new HarCaptureException(HarCaptureFailure.Malformed);
                        }
                        utf8Bytes = checked(utf8Bytes + 1);
                        utf16Characters = checked(utf16Characters + 1);
                        continue;
                    }
                    int codeUnit = ReadHexCodeUnit(value, ref index);
                    if (codeUnit is >= 0xD800 and <= 0xDBFF)
                    {
                        if (index + 2 > value.Length ||
                            value[index++] != (byte)'\\' ||
                            value[index++] != (byte)'u')
                        {
                            throw new HarCaptureException(HarCaptureFailure.Malformed);
                        }
                        int low = ReadHexCodeUnit(value, ref index);
                        if (low is < 0xDC00 or > 0xDFFF)
                        {
                            throw new HarCaptureException(HarCaptureFailure.Malformed);
                        }
                        utf8Bytes = checked(utf8Bytes + 4);
                        utf16Characters = checked(utf16Characters + 2);
                    }
                    else
                    {
                        if (codeUnit is >= 0xDC00 and <= 0xDFFF)
                        {
                            throw new HarCaptureException(HarCaptureFailure.Malformed);
                        }
                        utf8Bytes = checked(utf8Bytes + (codeUnit <= 0x7F ? 1 : codeUnit <= 0x7FF ? 2 : 3));
                        utf16Characters = checked(utf16Characters + 1);
                    }
                }
                return new StringMeasure(utf8Bytes, utf16Characters);
            }

            private static int ReadHexCodeUnit(ReadOnlySpan<byte> value, ref int index)
            {
                if (index > value.Length - 4)
                {
                    throw new HarCaptureException(HarCaptureFailure.Malformed);
                }
                var result = 0;
                for (var offset = 0; offset < 4; offset++)
                {
                    byte item = value[index++];
                    int digit = item switch
                    {
                        >= (byte)'0' and <= (byte)'9' => item - (byte)'0',
                        >= (byte)'A' and <= (byte)'F' => item - (byte)'A' + 10,
                        >= (byte)'a' and <= (byte)'f' => item - (byte)'a' + 10,
                        _ => -1,
                    };
                    if (digit < 0)
                    {
                        throw new HarCaptureException(HarCaptureFailure.Malformed);
                    }
                    result = (result << 4) | digit;
                }
                return result;
            }

            private sealed class InterTokenWhitespaceCompactor
            {
                private int _scannedBytes;
                private int _writtenBytes;
                private CompactState _state;

                internal void RemoveCompactedBytes(int count)
                {
                    _scannedBytes = Math.Max(0, _scannedBytes - count);
                    _writtenBytes = Math.Max(0, _writtenBytes - count);
                }

                internal void Compact(
                    byte[] buffer,
                    ref int length,
                    CancellationToken cancellationToken)
                {
                    int nextCancellation = _scannedBytes + (64 * 1024);
                    for (int read = _scannedBytes; read < length; read++)
                    {
                        if (read >= nextCancellation)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            nextCancellation = read + (64 * 1024);
                        }
                        byte item = buffer[read];
                        switch (_state)
                        {
                            case CompactState.Outside:
                                if (IsWhitespace(item))
                                {
                                    continue;
                                }
                                Write(buffer, item);
                                if (item == (byte)'"')
                                {
                                    _state = CompactState.String;
                                }
                                else if (item is not ((byte)'{' or (byte)'[' or (byte)'}' or
                                    (byte)']' or (byte)':' or (byte)','))
                                {
                                    _state = CompactState.Disabled;
                                }
                                break;
                            case CompactState.String:
                                Write(buffer, item);
                                if (item == (byte)'\\')
                                {
                                    _state = CompactState.Escape;
                                }
                                else if (item == (byte)'"')
                                {
                                    _state = CompactState.AfterString;
                                }
                                break;
                            case CompactState.Escape:
                                Write(buffer, item);
                                _state = CompactState.String;
                                break;
                            case CompactState.AfterString:
                                if (IsWhitespace(item))
                                {
                                    continue;
                                }
                                Write(buffer, item);
                                if (item is (byte)':' or (byte)',' or (byte)'}' or (byte)']')
                                {
                                    _state = CompactState.Outside;
                                }
                                else
                                {
                                    _state = CompactState.Disabled;
                                }
                                break;
                            case CompactState.Disabled:
                                if (_writtenBytes != read)
                                {
                                    Buffer.BlockCopy(buffer, read, buffer, _writtenBytes, length - read);
                                }
                                _writtenBytes += length - read;
                                read = length;
                                break;
                        }
                    }
                    _scannedBytes = _writtenBytes;
                    length = _writtenBytes;
                }

                private void Write(byte[] buffer, byte value)
                {
                    buffer[_writtenBytes++] = value;
                }

                private static bool IsWhitespace(byte value) =>
                    value is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';

                private enum CompactState
                {
                    Outside,
                    String,
                    Escape,
                    AfterString,
                    Disabled,
                }
            }

            private sealed class StringPrefixScanner
            {
                private readonly int _maximumBytes;
                private int _scannedBytes;
                private int _logicalBytes;
                private int _codeUnit;
                private int _unicodeDigits;
                private ScanState _state;

                internal StringPrefixScanner(int maximumBytes)
                {
                    _maximumBytes = maximumBytes;
                }

                internal void RemoveCompactedBytes(int count)
                {
                    _scannedBytes = Math.Max(0, _scannedBytes - count);
                }

                internal void Scan(ReadOnlySpan<byte> value)
                {
                    for (int index = _scannedBytes; index < value.Length; index++)
                    {
                        byte item = value[index];
                        switch (_state)
                        {
                            case ScanState.Prefix:
                                if (item is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or
                                    (byte)':' or (byte)',')
                                {
                                    continue;
                                }
                                _state = item == (byte)'"' ? ScanState.String : ScanState.Disabled;
                                break;
                            case ScanState.String:
                                if (item == (byte)'"')
                                {
                                    _state = ScanState.Complete;
                                }
                                else if (item == (byte)'\\')
                                {
                                    _state = ScanState.Escape;
                                }
                                else
                                {
                                    AddBytes(1);
                                }
                                break;
                            case ScanState.Escape:
                                if (item == (byte)'u')
                                {
                                    _state = ScanState.Unicode;
                                    _codeUnit = 0;
                                    _unicodeDigits = 0;
                                }
                                else if (item is (byte)'"' or (byte)'\\' or (byte)'/' or
                                    (byte)'b' or (byte)'f' or (byte)'n' or (byte)'r' or (byte)'t')
                                {
                                    AddBytes(1);
                                    _state = ScanState.String;
                                }
                                else
                                {
                                    throw new HarCaptureException(HarCaptureFailure.Malformed);
                                }
                                break;
                            case ScanState.Unicode:
                                AddHex(item);
                                if (_unicodeDigits == 4)
                                {
                                    if (_codeUnit is >= 0xD800 and <= 0xDBFF)
                                    {
                                        _state = ScanState.LowSlash;
                                    }
                                    else
                                    {
                                        if (_codeUnit is >= 0xDC00 and <= 0xDFFF)
                                        {
                                            throw new HarCaptureException(HarCaptureFailure.Malformed);
                                        }
                                        AddBytes(_codeUnit <= 0x7F ? 1 : _codeUnit <= 0x7FF ? 2 : 3);
                                        _state = ScanState.String;
                                    }
                                }
                                break;
                            case ScanState.LowSlash:
                                if (item != (byte)'\\')
                                {
                                    throw new HarCaptureException(HarCaptureFailure.Malformed);
                                }
                                _state = ScanState.LowU;
                                break;
                            case ScanState.LowU:
                                if (item != (byte)'u')
                                {
                                    throw new HarCaptureException(HarCaptureFailure.Malformed);
                                }
                                _state = ScanState.LowUnicode;
                                _codeUnit = 0;
                                _unicodeDigits = 0;
                                break;
                            case ScanState.LowUnicode:
                                AddHex(item);
                                if (_unicodeDigits == 4)
                                {
                                    if (_codeUnit is < 0xDC00 or > 0xDFFF)
                                    {
                                        throw new HarCaptureException(HarCaptureFailure.Malformed);
                                    }
                                    AddBytes(4);
                                    _state = ScanState.String;
                                }
                                break;
                            case ScanState.Disabled:
                            case ScanState.Complete:
                                index = value.Length;
                                break;
                        }
                    }
                    _scannedBytes = value.Length;
                }

                private void AddBytes(int count)
                {
                    _logicalBytes = checked(_logicalBytes + count);
                    if (_logicalBytes > _maximumBytes)
                    {
                        Limit();
                    }
                }

                private void AddHex(byte item)
                {
                    int digit = item switch
                    {
                        >= (byte)'0' and <= (byte)'9' => item - (byte)'0',
                        >= (byte)'A' and <= (byte)'F' => item - (byte)'A' + 10,
                        >= (byte)'a' and <= (byte)'f' => item - (byte)'a' + 10,
                        _ => -1,
                    };
                    if (digit < 0)
                    {
                        throw new HarCaptureException(HarCaptureFailure.Malformed);
                    }
                    _codeUnit = (_codeUnit << 4) | digit;
                    _unicodeDigits++;
                }

                private enum ScanState
                {
                    Prefix,
                    String,
                    Escape,
                    Unicode,
                    LowSlash,
                    LowU,
                    LowUnicode,
                    Disabled,
                    Complete,
                }
            }

            private void Fill()
            {
                if (_offset < _length || _final)
                {
                    return;
                }
                _offset = 0;
                _length = 0;
                while (_length < 3)
                {
                    int read = _input.Read(_buffer, _length, _buffer.Length - _length);
                    if (read == 0)
                    {
                        _final = true;
                        break;
                    }
                    _length += read;
                }
                CheckBom();
            }

            private void CheckBom()
            {
                if (_bomChecked)
                {
                    return;
                }
                _bomChecked = true;
                if (_length >= 3 &&
                    _buffer[0] == 0xEF &&
                    _buffer[1] == 0xBB &&
                    _buffer[2] == 0xBF)
                {
                    _offset = 3;
                }
            }

            private void Compact()
            {
                if (_offset == 0)
                {
                    return;
                }
                Buffer.BlockCopy(_buffer, _offset, _buffer, 0, _length - _offset);
                _length -= _offset;
                _offset = 0;
            }

            private void Grow()
            {
                if (_length < _buffer.Length)
                {
                    int read = _input.Read(_buffer, _length, _buffer.Length - _length);
                    if (read == 0)
                    {
                        _final = true;
                    }
                    else
                    {
                        _length += read;
                    }
                    return;
                }
                long next = Math.Min((long)_buffer.Length * 2, _maximumTokenBytes + 16);
                if (next <= _buffer.Length || next > Array.MaxLength)
                {
                    Limit();
                }
                Array.Resize(ref _buffer, checked((int)next));
            }
        }

        private sealed class EntryBudget
        {
            private readonly long _maximum;
            private readonly int _maximumTokens;
            private readonly EntryBudget _parent;
            private long _used;
            private int _tokens;

            internal EntryBudget(
                long maximum,
                int maximumTokens = MaximumTokensPerEntry,
                EntryBudget parent = null)
            {
                _maximum = maximum;
                _maximumTokens = maximumTokens;
                _parent = parent;
            }

            internal void AddToken(long bytes)
            {
                _tokens++;
                if (_tokens > _maximumTokens)
                {
                    Limit();
                }
                _used = CheckedAdd(_used, bytes);
                if (_used > _maximum)
                {
                    Limit();
                }
                _parent?.AddToken(bytes);
            }

            internal void RemoveOwnToken(long bytes)
            {
                _tokens--;
                _used -= bytes;
            }

            internal void AddRetainedBytes(long bytes)
            {
                _used = CheckedAdd(_used, bytes);
                if (_used > _maximum)
                {
                    Limit();
                }
                _parent?.AddRetainedBytes(bytes);
            }

            internal int MaximumNext(int requested)
            {
                int current = (int)Math.Min(requested, Math.Max(_maximum - _used, 0));
                return _parent?.MaximumNext(current) ?? current;
            }
        }

        private sealed class BoundedBufferWriter : IBufferWriter<byte>
        {
            private const int OutputSegmentBytes = 64 * 1024;
            private const int MaximumScratchBytes = 1024 * 1024;
            private readonly int _maximumBytes;
            private readonly List<byte[]> _segments = new();
            private byte[] _scratch = Array.Empty<byte>();
            private int _tailBytes;
            private int _written;

            internal BoundedBufferWriter(long maximumBytes)
            {
                if (maximumBytes <= 0 || maximumBytes > Array.MaxLength)
                {
                    Limit();
                }
                _maximumBytes = checked((int)maximumBytes);
            }

            public void Advance(int count)
            {
                if (count < 0 || count > _scratch.Length || _written > _maximumBytes - count)
                {
                    Limit();
                }
                int sourceOffset = 0;
                while (sourceOffset < count)
                {
                    if (_segments.Count == 0 || _tailBytes == OutputSegmentBytes)
                    {
                        _segments.Add(new byte[OutputSegmentBytes]);
                        _tailBytes = 0;
                    }
                    int copied = Math.Min(count - sourceOffset, OutputSegmentBytes - _tailBytes);
                    _scratch.AsSpan(sourceOffset, copied).CopyTo(_segments[^1].AsSpan(_tailBytes));
                    sourceOffset += copied;
                    _tailBytes += copied;
                    _written += copied;
                }
            }

            public Memory<byte> GetMemory(int sizeHint = 0)
            {
                EnsureScratch(sizeHint);
                return _scratch;
            }

            public Span<byte> GetSpan(int sizeHint = 0)
            {
                EnsureScratch(sizeHint);
                return _scratch;
            }

            internal string ToUtf8String(long maximumStorageBytes)
            {
                byte[] encoded = new byte[_written];
                int destination = 0;
                for (var index = 0; index < _segments.Count; index++)
                {
                    int count = index == _segments.Count - 1 ? _tailBytes : OutputSegmentBytes;
                    _segments[index].AsSpan(0, count).CopyTo(encoded.AsSpan(destination));
                    destination += count;
                }
                int characters = StrictUtf8.GetCharCount(encoded);
                if (CheckedAdd(_written, checked(2L * characters)) > maximumStorageBytes)
                {
                    Limit();
                }
                return StrictUtf8.GetString(encoded);
            }

            private void EnsureScratch(int sizeHint)
            {
                ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
                int requested = Math.Max(sizeHint, 256);
                if (requested > MaximumScratchBytes)
                {
                    Limit();
                }
                if (_scratch.Length < requested)
                {
                    _scratch = new byte[requested];
                }
            }
        }

        private readonly record struct Token(
            JsonTokenType Type,
            string Text,
            decimal? DecimalNumber,
            string RawNumber);

        private readonly record struct StringMeasure(
            int Utf8Bytes,
            int Utf16Characters);

        private readonly record struct BodyData(
            byte[] Bytes,
            string State,
            string Representation,
            string Reason,
            string Shape);

        private readonly record struct RequestData(
            string Method,
            string Scheme,
            string Host,
            string Port,
            string Authority,
            string Path,
            string Head,
            byte[] Body,
            string BodyState,
            string BodyRepresentation,
            string BodyReason,
            string BodyShape,
            bool VersionUnknown);

        private readonly record struct ResponseData(
            string Status,
            string Head,
            byte[] Body,
            bool Available,
            string BodyState,
            string BodyRepresentation,
            string BodyReason,
            string BodyShape,
            long? BodySizeClaim,
            bool BodySizeInvalid,
            bool VersionUnknown,
            bool MimeTypeUnknown);

        private readonly record struct Timing(
            decimal Total,
            string Kind,
            string Profile);

        private static JsonObject RequiredObject(JsonObject parent, string name) =>
            parent.TryGetPropertyValue(name, out JsonNode value) && value is JsonObject result
                ? result
                : throw new HarCaptureException(HarCaptureFailure.Malformed);

        private static JsonObject OptionalObject(JsonObject parent, string name) =>
            parent.TryGetPropertyValue(name, out JsonNode value)
                ? value as JsonObject ?? throw new HarCaptureException(HarCaptureFailure.Malformed)
                : null;

        private static JsonArray RequiredArray(JsonObject parent, string name) =>
            parent.TryGetPropertyValue(name, out JsonNode value) && value is JsonArray result
                ? result
                : throw new HarCaptureException(HarCaptureFailure.Malformed);

        private static string RequiredText(JsonObject parent, string name) =>
            parent.TryGetPropertyValue(name, out JsonNode value) && value is JsonValue scalar &&
                scalar.TryGetValue(out string result)
                ? result
                : throw new HarCaptureException(HarCaptureFailure.Malformed);

        private static string OptionalText(JsonObject parent, string name)
        {
            if (!parent.TryGetPropertyValue(name, out JsonNode value))
            {
                return null;
            }
            return value is JsonValue scalar && scalar.TryGetValue(out string result)
                ? result
                : throw new HarCaptureException(HarCaptureFailure.Malformed);
        }

        private static decimal RequiredDecimal(JsonObject parent, string name) =>
            OptionalDecimal(parent, name) ??
                throw new HarCaptureException(HarCaptureFailure.Malformed);

        private static decimal? OptionalDecimal(JsonObject parent, string name)
        {
            if (!parent.TryGetPropertyValue(name, out JsonNode value))
            {
                return null;
            }
            return value is JsonValue scalar && scalar.TryGetValue(out decimal result)
                ? result
                : throw new HarCaptureException(HarCaptureFailure.Malformed);
        }

        private static long? ReadContentSize(JsonObject content, out bool invalid)
        {
            invalid = false;
            if (!content.TryGetPropertyValue("size", out JsonNode value) ||
                value is not JsonValue scalar)
            {
                throw new HarCaptureException(HarCaptureFailure.Malformed);
            }
            if (scalar.TryGetValue(out decimal decimalValue))
            {
                if (decimalValue == -1)
                {
                    return null;
                }
                if (decimalValue >= 0 &&
                    decimalValue <= long.MaxValue &&
                    decimal.Truncate(decimalValue) == decimalValue)
                {
                    return decimal.ToInt64(decimalValue);
                }
                invalid = true;
                return null;
            }
            if (scalar.TryGetValue(out double floatingPoint) && double.IsFinite(floatingPoint))
            {
                invalid = true;
                return null;
            }
            throw new HarCaptureException(HarCaptureFailure.Malformed);
        }

        private static string Text(Token token)
        {
            Demand(token.Type == JsonTokenType.String);
            return token.Text;
        }

        private static int NonNegativeInt(decimal value)
        {
            Demand(value >= 0 && value <= int.MaxValue && decimal.Truncate(value) == value);
            return decimal.ToInt32(value);
        }

        private static long CheckedAdd(long first, long second)
        {
            try
            {
                return checked(first + second);
            }
            catch (OverflowException exception)
            {
                throw new HarCaptureException(HarCaptureFailure.Limit, exception);
            }
        }

        private static void Demand(bool condition)
        {
            if (!condition)
            {
                throw new HarCaptureException(HarCaptureFailure.Malformed);
            }
        }

        private static void Limit()
        {
            throw new HarCaptureException(HarCaptureFailure.Limit);
        }

        private static HarCaptureException Unsupported() =>
            new(HarCaptureFailure.Unsupported);
    }
}
