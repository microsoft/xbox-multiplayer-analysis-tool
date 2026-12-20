// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using XMAT.DataAbstractionLayer;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;

namespace XMAT.AgentAccess
{
    internal sealed class AgentResponseProjection(AgentDataPolicy policy, CancellationToken cancellationToken)
    {
        private static readonly HashSet<string> ControlFields = new(StringComparer.OrdinalIgnoreCase)
        {
            "id", "sessionId", "captureId", "scriptId", "sourceId", "snapshotId", "resultId", "artifactId",
            "operationId", "targetId", "inputId", "folderId", "reportId", "credentialId",
            "requestHash", "sourceHash", "inputHash",
            "revision", "expectedRevision", "captureEpoch", "epoch", "cursor", "nextCursor", "sha256", "fingerprint",
            "argumentsHash", "confirmationToken", "encoding", "kind", "type", "state"
        };
        private static readonly HashSet<string> AuthenticationValues =
            Enum.GetNames<CaptureGatewayAuthentication>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> FailureValues =
            Enum.GetNames<AdministrationFailure>().Concat(Enum.GetNames<CaptureDeviceFailure>()).Concat(
                    Enum.GetNames<CaptureFileFailure>())
                .Concat(Enum.GetNames<CaptureGatewayFailure>())
                .Concat(Enum.GetNames<CaptureOperationFailure>())
                .Concat(Enum.GetNames<CaptureProxyFailure>())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> EgressValues =
            Enum.GetNames<EgressProvenance>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        private long _redacted;
        private long _omitted;

        internal JsonElement Project(JsonElement content, string toolName)
        {
            var node = JsonNode.Parse(content.GetRawText());
            if (policy.Redacts && !IsProjectedTransfer(toolName))
                node = Visit(node, null, null, null, 0);
            else if (policy.Redacts && toolName == "xmat_read_script" && node is JsonObject scriptResult &&
                scriptResult["script"] is { } descriptor)
                scriptResult["script"] = Visit(descriptor, "script", null, null, 0);
            if (node is JsonObject root)
                root["dataSharing"] = new JsonObject
                {
                    ["view"] = policy.Redacts ? "redacted" : "complete",
                    ["bestEffort"] = policy.Redacts,
                    ["redactedValues"] = _redacted,
                    ["omittedValues"] = _omitted
                };
            return JsonSerializer.SerializeToElement(node, AgentJson.Options);
        }

        private JsonNode Visit(
            JsonNode node,
            string field,
            string column,
            string[] columns,
            int depth,
            bool validatedControl = false,
            IReadOnlyDictionary<string, string> projectedEvidence = null,
            IReadOnlySet<JsonNode> projectedDetailRows = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (depth > 64)
            {
                _omitted++;
                return JsonValue.Create("[OMITTED]");
            }
            if (node is JsonObject obj)
            {
                var localColumns = obj["columns"] is JsonArray schema
                    ? schema.Select(item => item is JsonObject descriptor
                        ? descriptor["name"]?.GetValue<string>()
                        : null).ToArray()
                    : columns;
                if (projectedDetailRows?.Contains(obj) == true)
                {
                    return obj.DeepClone();
                }
                var evidenceValues = new Dictionary<string, object>(
                    StringComparer.OrdinalIgnoreCase);
                foreach (KeyValuePair<string, JsonNode> item in obj)
                {
                    if (!AgentDataPolicy.IsBreakpointEvidenceField(item.Key))
                    {
                        continue;
                    }
                    object evidence = item.Value == null
                        ? null
                        : item.Value is JsonValue evidenceNode &&
                            evidenceNode.TryGetValue(
                                out string evidenceText)
                                ? evidenceText
                                : new object();
                    if (!evidenceValues.TryAdd(item.Key, evidence))
                    {
                        evidenceValues[item.Key] = new object();
                    }
                }
                BreakpointEvidenceProjection evidenceProjection =
                    evidenceValues.Count == 0
                        ? null
                        : policy.ProjectBreakpointEvidence(
                            evidenceValues,
                            cancellationToken);
                if (evidenceProjection != null)
                {
                    _redacted += evidenceProjection.Redacted;
                    _omitted += evidenceProjection.Omitted;
                }
                BreakpointEvidenceProjection cellEvidence =
                    ProjectCellEvidence(obj, localColumns);
                BreakpointEvidenceProjection detailEvidence =
                    ProjectDetailEvidence(obj, localColumns);
                var blob = obj["kind"] is JsonValue kind && kind.TryGetValue<string>(out var kindName) && kindName == "Blob";
                var output = new JsonObject();
                foreach (var item in obj)
                {
                    if (evidenceProjection?.Values.TryGetValue(
                            item.Key,
                            out string evidence) == true)
                    {
                        output[item.Key] = evidence == null
                            ? null
                            : JsonValue.Create(evidence);
                    }
                    else if (item.Key == "value" &&
                        TryProjectedEvidence(
                            column,
                            projectedEvidence,
                            out string cellValue))
                    {
                        output[item.Key] = cellValue == null
                            ? null
                            : JsonValue.Create(cellValue);
                    }
                    else if (item.Key == "kind" &&
                        TryProjectedEvidence(
                            column,
                            projectedEvidence,
                            out string kindValue))
                    {
                        output[item.Key] = kindValue == null
                            ? "Null"
                            : "Text";
                    }
                    else if (item.Key == "byteLength" &&
                        TryProjectedEvidence(
                            column,
                            projectedEvidence,
                            out string lengthValue))
                    {
                        output[item.Key] = lengthValue == null
                            ? 0
                            : Encoding.UTF8.GetByteCount(lengthValue);
                    }
                    else if (item.Key == "isTruncated" &&
                        TryProjectedEvidence(
                            column,
                            projectedEvidence,
                            out _))
                    {
                        output[item.Key] = false;
                    }
                    else if (item.Key == "cells" && cellEvidence != null)
                    {
                        output[item.Key] = Visit(
                            item.Value,
                            item.Key,
                            column,
                            localColumns,
                            depth + 1,
                            projectedEvidence: cellEvidence.Values);
                    }
                    else if (item.Key == "rows" && detailEvidence != null)
                    {
                        ProjectedDetailRows projectedRows =
                            ProjectDetailRows(
                                (JsonArray)item.Value,
                                detailEvidence.Values);
                        output[item.Key] = Visit(
                            projectedRows.Rows,
                            item.Key,
                            column,
                            localColumns,
                            depth + 1,
                            projectedEvidence: detailEvidence.Values,
                            projectedDetailRows:
                                projectedRows.Rewritten);
                    }
                    else if (blob && item.Key == "value")
                    {
                        output[item.Key] = string.Empty;
                        _omitted++;
                    }
                    else if (blob && item.Key == "byteLength")
                        output[item.Key] = 0;
                    else
                        output[item.Key] = Visit(
                            item.Value,
                            item.Key == "value" && column != null ? column : item.Key,
                            column,
                            localColumns,
                            depth + 1,
                            IsValidatedControl(obj, item.Key, item.Value),
                            projectedDetailRows:
                                projectedDetailRows);
                }
                return output;
            }
            if (node is JsonArray array)
            {
                var output = new JsonArray();
                for (var index = 0; index < array.Count; index++)
                    output.Add(Visit(array[index], field, field is "cells" or "values" && columns != null && index < columns.Length
                        ? columns[index] : column, columns, depth + 1,
                        projectedEvidence: projectedEvidence,
                        projectedDetailRows: projectedDetailRows));
                return output;
            }
            if (node is not JsonValue value || field != null && (ControlFields.Contains(field) || validatedControl))
                return node?.DeepClone();
            string projectedField = column ?? field;
            if (AgentDataPolicy.IsBreakpointEvidenceField(projectedField) &&
                !value.TryGetValue<string>(out _))
            {
                _omitted++;
                return null;
            }
            if (value.TryGetValue<string>(out var text))
            {
                string filtered;
                if (policy.TryProjectBreakpointEvidence(
                        projectedField,
                        text,
                        cancellationToken,
                        out string evidence,
                        out bool omitted))
                {
                    if (omitted)
                    {
                        _omitted++;
                    }
                    else if (!string.Equals(text, evidence, StringComparison.Ordinal))
                    {
                        _redacted++;
                    }
                    return evidence == null ? null : JsonValue.Create(evidence);
                }
                if (field?.Equals("deviceName", StringComparison.OrdinalIgnoreCase) == true ||
                    field?.Equals("captureName", StringComparison.OrdinalIgnoreCase) == true)
                    filtered = policy.Pseudonym("device", text);
                else if (field?.EndsWith("IP", StringComparison.OrdinalIgnoreCase) == true ||
                    field?.EndsWith("Address", StringComparison.OrdinalIgnoreCase) == true)
                    filtered = policy.Pseudonym("address", text);
                else if (field != null && (field.Contains("payload", StringComparison.OrdinalIgnoreCase) ||
                    field.Contains("body", StringComparison.OrdinalIgnoreCase) || field.Equals("bytes", StringComparison.OrdinalIgnoreCase)))
                {
                    filtered = "[OMITTED]";
                    _omitted++;
                }
                else
                    filtered = field != null && SazSanitizer.IsSensitiveField(field)
                        ? SazSanitizer.Redacted : policy.Text(text, cancellationToken);
                if (filtered != text)
                    _redacted++;
                return JsonValue.Create(filtered);
            }
            if (field != null && SazSanitizer.IsSensitiveField(field) && value.GetValueKind() == JsonValueKind.Number)
            {
                _redacted++;
                return JsonValue.Create(0);
            }
            return node.DeepClone();
        }

        private BreakpointEvidenceProjection ProjectCellEvidence(
            JsonObject value,
            string[] columns)
        {
            if (columns == null ||
                value["cells"] is not JsonArray cells)
            {
                return null;
            }
            var evidence = new Dictionary<string, object>(
                StringComparer.OrdinalIgnoreCase);
            for (int index = 0;
                index < cells.Count && index < columns.Length;
                index++)
            {
                string name = columns[index];
                if (!AgentDataPolicy.IsBreakpointEvidenceField(name) ||
                    cells[index] is not JsonObject cell)
                {
                    continue;
                }
                evidence[name] = IsTruncated(cell)
                    ? new object()
                    : EvidenceValue(cell["value"]);
            }
            return ProjectEvidence(evidence);
        }

        private BreakpointEvidenceProjection ProjectDetailEvidence(
            JsonObject value,
            string[] columns)
        {
            if (columns is not { Length: 2 } ||
                !string.Equals(
                    columns[0],
                    "field",
                    StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(
                    columns[1],
                    "value",
                    StringComparison.OrdinalIgnoreCase) ||
                value["rows"] is not JsonArray rows)
            {
                return null;
            }
            var evidence = new Dictionary<string, object>(
                StringComparer.OrdinalIgnoreCase);
            foreach (JsonNode node in rows)
            {
                if (!TryGetEvidenceDetailRow(
                        node,
                        out _,
                        out JsonArray cells,
                        out string name,
                        out bool fieldCellValid))
                {
                    continue;
                }
                object projected;
                if (!fieldCellValid ||
                    cells.Count != 2 ||
                    cells[1] is not JsonObject cell)
                {
                    projected = new object();
                }
                else
                {
                    projected = IsTruncated(cell)
                        ? new object()
                        : EvidenceValue(cell["value"]);
                }
                if (!evidence.TryAdd(name, projected))
                {
                    evidence[name] = new object();
                }
            }
            return ProjectEvidence(evidence);
        }

        private BreakpointEvidenceProjection ProjectEvidence(
            IReadOnlyDictionary<string, object> values)
        {
            if (values.Count == 0)
            {
                return null;
            }
            BreakpointEvidenceProjection projection =
                policy.ProjectBreakpointEvidence(
                    values,
                    cancellationToken);
            _redacted += projection.Redacted;
            _omitted += projection.Omitted;
            return projection;
        }

        private static ProjectedDetailRows ProjectDetailRows(
            JsonArray rows,
            IReadOnlyDictionary<string, string> evidence)
        {
            var output = (JsonArray)rows.DeepClone();
            var rewritten = new HashSet<JsonNode>(
                ReferenceEqualityComparer.Instance);
            for (int index = 0; index < output.Count; index++)
            {
                JsonNode node = output[index];
                if (!TryGetEvidenceDetailRow(
                        node,
                        out JsonObject row,
                        out JsonArray cells,
                        out string name,
                        out bool fieldCellValid))
                {
                    continue;
                }
                bool malformed =
                    !fieldCellValid ||
                    cells.Count != 2 ||
                    cells[1] is not JsonObject;
                evidence.TryGetValue(name, out string projected);
                if (malformed)
                {
                    projected = null;
                }
                var rebuilt = new JsonObject();
                if (row["ordinal"] is JsonValue ordinalValue &&
                    ordinalValue.TryGetValue(out long ordinal))
                {
                    rebuilt["ordinal"] = ordinal;
                }
                rebuilt["cells"] = new JsonArray(
                    DetailFieldCell(name),
                    DetailValueCell(projected));
                output[index] = rebuilt;
                rewritten.Add(rebuilt);
            }
            return new(output, rewritten);
        }

        private static bool TryGetEvidenceDetailRow(
            JsonNode node,
            out JsonObject row,
            out JsonArray cells,
            out string name,
            out bool fieldCellValid)
        {
            row = node as JsonObject;
            cells = row?["cells"] as JsonArray;
            name = null;
            fieldCellValid = false;
            if (cells is not { Count: >= 1 })
            {
                return false;
            }
            if (cells[0] is JsonObject field &&
                field["value"] is JsonValue fieldValue &&
                fieldValue.TryGetValue(out name))
            {
                fieldCellValid = true;
            }
            else if (cells[0] is JsonValue fieldText &&
                !fieldText.TryGetValue(out name))
            {
                return false;
            }
            return AgentDataPolicy.IsBreakpointEvidenceField(name);
        }

        private static JsonObject DetailFieldCell(string name) =>
            new()
            {
                ["kind"] = "Text",
                ["value"] = name,
                ["byteLength"] = Encoding.UTF8.GetByteCount(name),
                ["isTruncated"] = false,
            };

        private static JsonObject DetailValueCell(string value) =>
            new()
            {
                ["kind"] = value == null ? "Null" : "Text",
                ["value"] = value,
                ["byteLength"] = value == null
                    ? 0
                    : Encoding.UTF8.GetByteCount(value),
                ["isTruncated"] = false,
            };

        private static object EvidenceValue(JsonNode value) =>
            value is JsonValue scalar &&
            scalar.TryGetValue(out string text)
                ? text
                : value == null
                    ? null
                    : new object();

        private static bool IsTruncated(JsonObject cell) =>
            cell["isTruncated"] is JsonValue value &&
            value.TryGetValue(out bool truncated) &&
            truncated;

        private static bool TryProjectedEvidence(
            string column,
            IReadOnlyDictionary<string, string> evidence,
            out string value)
        {
            value = null;
            return column != null &&
                AgentDataPolicy.IsBreakpointEvidenceField(column) &&
                evidence?.TryGetValue(column, out value) == true;
        }

        private sealed record ProjectedDetailRows(
            JsonArray Rows,
            IReadOnlySet<JsonNode> Rewritten);

        private static bool IsValidatedControl(JsonObject container, string field, JsonNode node)
        {
            if (node is not JsonValue value || !value.TryGetValue(out string text))
            {
                return false;
            }
            if (field.Equals("authentication", StringComparison.OrdinalIgnoreCase))
            {
                return AuthenticationValues.Contains(text) &&
                    (IsGatewaySettings(container) || IsGatewayCredential(container));
            }
            if (field.Equals("failure", StringComparison.OrdinalIgnoreCase))
            {
                return FailureValues.Contains(text) && IsTypedFailureResult(container);
            }
            return field.Equals("egress", StringComparison.OrdinalIgnoreCase) && EgressValues.Contains(text) &&
                IsCaptureRecord(container);
        }

        private static bool IsGatewaySettings(JsonObject value) =>
            value.ContainsKey("kind") && value.ContainsKey("endpoint") && value.ContainsKey("connectTimeoutSeconds");

        private static bool IsGatewayCredential(JsonObject value) =>
            value.ContainsKey("id") && value.ContainsKey("alias") && value.ContainsKey("endpoint");

        private static bool IsTypedFailureResult(JsonObject value) =>
            value.ContainsKey("succeeded") || value.ContainsKey("settings") && value.ContainsKey("revision") ||
            value.ContainsKey("available") && value.ContainsKey("captureId") ||
            value.ContainsKey("changed") && value.ContainsKey("committed") && value.ContainsKey("persisted");

        private static bool IsCaptureRecord(JsonObject value) =>
            value.ContainsKey("recordId") && value.ContainsKey("requestNumber") && value.ContainsKey("method");

        private static bool IsProjectedTransfer(string name) => name is
            "xmat_get_query_page" or "xmat_get_query_value" or "xmat_get_query_export_chunk" or "xmat_read_script";
    }
}
