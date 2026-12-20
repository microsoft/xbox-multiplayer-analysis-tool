// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Text.Json;
using System.Threading;
using XMAT.Operations.Storage;
using XMAT.WebServiceCapture;

namespace XMAT.Operations.Captures
{
    internal static class BreakpointPatchFileReader
    {
        internal const int MaximumFileBytes = 48 * 1024 * 1024;
        internal const int MaximumDepth = 16;
        internal const string InvalidCode = "capture.breakpoint.patch.invalid";
        internal const string DepthExceededCode = "capture.breakpoint.patch.depth";
        internal const string TooLargeCode = "capture.breakpoint.patch.too-large";
        internal const string UnreadableCode = "capture.breakpoint.patch.unreadable";

        internal static OperationResult<BreakpointPatch> Read(
            string path,
            CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                string json = LocalInputFile.ReadBoundedUtf8(
                    path,
                    MaximumFileBytes,
                    cancellationToken);
                return Read(json);
            }
            catch (InvalidDataException)
            {
                return Failure(
                    TooLargeCode,
                    "The breakpoint patch file exceeds the 48 MiB limit.");
            }
            catch (Exception exception) when (
                exception is ArgumentException or
                    IOException or
                    NotSupportedException or
                    UnauthorizedAccessException or
                    System.Security.SecurityException)
            {
                return Failure(UnreadableCode, "The breakpoint patch file could not be read.");
            }
        }

        internal static OperationResult<BreakpointPatch> Read(
            Stream stream,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(stream);
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                byte[] json = ReadBounded(stream, cancellationToken);
                if (json == null)
                {
                    return Failure(TooLargeCode, "The breakpoint patch file exceeds the 48 MiB limit.");
                }
                using JsonDocument document = JsonDocument.Parse(
                    json,
                    new JsonDocumentOptions
                    {
                        MaxDepth = MaximumDepth,
                        CommentHandling = JsonCommentHandling.Disallow,
                        AllowTrailingCommas = false,
                    });
                return Parse(document.RootElement);
            }

            catch (JsonException)
            {
                return Failure(
                    ExceedsDepth(stream) ? DepthExceededCode : InvalidCode,
                    "The breakpoint patch JSON is invalid.");
            }
            catch (Exception exception) when (
                exception is IOException or
                    UnauthorizedAccessException or
                    System.Security.SecurityException)
            {
                return Failure(UnreadableCode, "The breakpoint patch could not be read.");
            }
        }

        private static OperationResult<BreakpointPatch> Read(string json)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(
                    json,
                    new JsonDocumentOptions
                    {
                        MaxDepth = MaximumDepth,
                        CommentHandling = JsonCommentHandling.Disallow,
                        AllowTrailingCommas = false,
                    });
                return Parse(document.RootElement);
            }
            catch (JsonException)
            {
                return Failure(
                    ExceedsDepth(json) ? DepthExceededCode : InvalidCode,
                    "The breakpoint patch JSON is invalid.");
            }
        }

        private static byte[] ReadBounded(Stream stream, CancellationToken cancellationToken)
        {
            using var copy = new MemoryStream();
            var buffer = new byte[81920];
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                int read = stream.Read(buffer, 0, buffer.Length);
                if (read == 0)
                {
                    return copy.ToArray();
                }
                if (copy.Length + read > MaximumFileBytes)
                {
                    return null;
                }
                copy.Write(buffer, 0, read);
            }
        }

        private static OperationResult<BreakpointPatch> Parse(JsonElement root)
        {
            if (root.ValueKind != JsonValueKind.Object ||
                !Only(root, "version", "request", "response") ||
                !root.TryGetProperty("version", out JsonElement version) ||
                version.ValueKind != JsonValueKind.Number ||
                !version.TryGetInt32(out int parsedVersion) ||
                parsedVersion != 1)
            {
                return Invalid();
            }
            bool hasRequest = root.TryGetProperty("request", out JsonElement requestElement);
            bool hasResponse = root.TryGetProperty("response", out JsonElement responseElement);
            if (hasRequest == hasResponse)
            {
                return Invalid();
            }
            try
            {
                BreakpointPatch patch = hasRequest
                    ? new(Request: ReadRequest(requestElement))
                    : new(Response: ReadResponse(responseElement));
                return OperationResult<BreakpointPatch>.Success(patch);
            }
            catch (FormatException)
            {
                return Invalid();
            }
        }

        private static BreakpointRequestPatch ReadRequest(JsonElement value)
        {
            DemandObject(value, "method", "target", "headers", "body");
            string method = OptionalString(value, "method");
            string target = OptionalString(value, "target");
            BreakpointHeaderPatch headers = OptionalHeaders(value, "headers");
            BreakpointBodyPatch body = OptionalBody(value, "body");
            if (method == null && target == null && headers == null && body == null)
            {
                throw new FormatException();
            }
            return new(method, target, headers, body);
        }

        private static BreakpointResponsePatch ReadResponse(JsonElement value)
        {
            DemandObject(value, "statusCode", "reason", "headers", "trailers", "body");
            int? status = OptionalInt(value, "statusCode");
            string reason = OptionalString(value, "reason");
            BreakpointHeaderPatch headers = OptionalHeaders(value, "headers");
            BreakpointHeaderPatch trailers = OptionalHeaders(value, "trailers");
            BreakpointBodyPatch body = OptionalBody(value, "body");
            if (!status.HasValue && reason == null && headers == null && trailers == null && body == null)
            {
                throw new FormatException();
            }
            return new(status, reason, headers, trailers, body);
        }

        private static BreakpointHeaderPatch OptionalHeaders(JsonElement parent, string name)
        {
            if (!parent.TryGetProperty(name, out JsonElement value))
            {
                return null;
            }
            DemandObject(value, "remove", "set");
            var remove = new List<string>();
            var affected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (value.TryGetProperty("remove", out JsonElement removed))
            {
                DemandArray(removed);
                foreach (JsonElement item in removed.EnumerateArray())
                {
                    string header = DemandString(item);
                    if (!ValidHeader(header, string.Empty) ||
                        !affected.Add(header))
                    {
                        throw new FormatException();
                    }
                    remove.Add(header);
                }
            }
            var set = new List<BreakpointHeaderValue>();
            if (value.TryGetProperty("set", out JsonElement settings))
            {
                DemandArray(settings);
                foreach (JsonElement item in settings.EnumerateArray())
                {
                    DemandObject(item, "name", "values");
                    if (!item.TryGetProperty("name", out JsonElement headerName) ||
                        !item.TryGetProperty("values", out JsonElement headerValues))
                    {
                        throw new FormatException();
                    }
                    string header = DemandString(headerName);
                    if (!affected.Add(header))
                    {
                        throw new FormatException();
                    }
                    DemandArray(headerValues);
                    var values = ImmutableArray.CreateBuilder<string>();
                    foreach (JsonElement headerValue in headerValues.EnumerateArray())
                    {
                        string text = DemandString(headerValue);
                        if (!ValidHeader(header, text))
                        {
                            throw new FormatException();
                        }
                        values.Add(text);
                    }
                    if (values.Count == 0)
                    {
                        throw new FormatException();
                    }
                    set.Add(new(header, values.ToImmutable()));
                }
            }
            if (remove.Count == 0 && set.Count == 0)
            {
                throw new FormatException();
            }
            return new(remove.AsReadOnly(), set.AsReadOnly());
        }

        private static BreakpointBodyPatch OptionalBody(JsonElement parent, string name)
        {
            if (!parent.TryGetProperty(name, out JsonElement value))
            {
                return null;
            }
            DemandObject(value, "representation", "mediaType", "contentEncoding", "base64");
            if (!value.TryGetProperty("representation", out JsonElement representationElement) ||
                !value.TryGetProperty("mediaType", out JsonElement mediaTypeElement) ||
                !value.TryGetProperty("base64", out JsonElement bodyElement))
            {
                throw new FormatException();
            }
            string representationText = DemandString(representationElement);
            string mediaType = DemandString(mediaTypeElement);
            string contentEncoding = OptionalString(value, "contentEncoding");
            if (string.IsNullOrWhiteSpace(mediaType) ||
                !ValidHeader("Content-Type", mediaType) ||
                contentEncoding != null &&
                !ValidHeader("Content-Encoding", contentEncoding))
            {
                throw new FormatException();
            }
            BreakpointBodyRepresentation representation = representationText switch
            {
                "identity" => BreakpointBodyRepresentation.Identity,
                "raw" => BreakpointBodyRepresentation.Raw,
                _ => throw new FormatException(),
            };
            if (representation == BreakpointBodyRepresentation.Identity
                ? contentEncoding != null
                : string.IsNullOrWhiteSpace(contentEncoding))
            {
                throw new FormatException();
            }
            byte[] bytes = Convert.FromBase64String(DemandString(bodyElement));
            return new(bytes, representation, mediaType, contentEncoding);
        }

        private static void DemandObject(JsonElement value, params string[] names)
        {
            if (value.ValueKind != JsonValueKind.Object || !Only(value, names))
            {
                throw new FormatException();
            }
        }

        private static bool Only(JsonElement value, params string[] names)
        {
            var allowed = new HashSet<string>(names, StringComparer.Ordinal);
            foreach (JsonProperty property in value.EnumerateObject())
            {
                if (!allowed.Remove(property.Name))
                {
                    return false;
                }
            }
            return true;
        }

        private static string OptionalString(JsonElement parent, string name)
        {
            if (!parent.TryGetProperty(name, out JsonElement value))
            {
                return null;
            }
            return DemandString(value);
        }

        private static string DemandString(JsonElement value) =>
            value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : throw new FormatException();

        private static int? OptionalInt(JsonElement parent, string name)
        {
            if (!parent.TryGetProperty(name, out JsonElement value))
            {
                return null;
            }
            return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int parsed)
                ? parsed
                : throw new FormatException();
        }

        private static void DemandArray(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.Array)
            {
                throw new FormatException();
            }
        }

        private static bool ValidHeader(string name, string value) =>
            RequestReplayDraft.IsValidHeader(name, value) &&
            RequestReplayDraft.IsSendableHeaderValue(value);

        private static bool ExceedsDepth(string json)
        {
            using var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json));
            return ExceedsDepth(stream);
        }

        private static bool ExceedsDepth(Stream stream)
        {
            if (!stream.CanSeek)
            {
                return false;
            }
            long position = stream.Position;
            try
            {
                stream.Position = 0;
                int depth = 0;
                bool quoted = false;
                bool escaped = false;
                while (stream.ReadByte() is int next && next >= 0)
                {
                    char value = (char)next;
                    if (quoted)
                    {
                        if (escaped)
                        {
                            escaped = false;
                        }
                        else if (value == '\\')
                        {
                            escaped = true;
                        }
                        else if (value == '"')
                        {
                            quoted = false;
                        }
                    }
                    else if (value == '"')
                    {
                        quoted = true;
                    }
                    else if (value is '{' or '[')
                    {
                        if (++depth > MaximumDepth)
                        {
                            return true;
                        }
                    }
                    else if (value is '}' or ']')
                    {
                        depth--;
                    }
                }
                return false;
            }
            finally
            {
                stream.Position = position;
            }
        }

        private static OperationResult<BreakpointPatch> Invalid() =>
            Failure(InvalidCode, "The breakpoint patch schema or values are invalid.");

        private static OperationResult<BreakpointPatch> Failure(string code, string message) =>
            OperationResult<BreakpointPatch>.Failure(
                OperationOutcome.InvalidInput,
                [new(code, OperationDiagnosticSeverity.Error, message)]);
    }
}
