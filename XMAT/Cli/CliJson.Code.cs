// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.IO;
using System.Text.Json;
using XMAT.Operations.Replay;

namespace XMAT.Cli
{
    internal static partial class CliJson
    {
        internal static byte[] SerializeCodeSummary(CliReport report)
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, Options))
            {
                writer.WriteStartObject();
                writer.WriteString("schema", CliCodeCommand.SummarySchema);
                writer.WriteString("command", report.Command);
                writer.WriteString("runId", report.RunId);
                writer.WriteString("version", CliReport.ToolVersion);
                WriteCode(writer, report.Code, includeFiles: true);
                WriteDiagnostics(writer, "warnings", report.Warnings);
                writer.WriteEndObject();
            }

            return stream.ToArray();
        }

        private static void WriteCode(Utf8JsonWriter writer, CliCodeReport code, bool includeFiles)
        {
            if (code.InputKind != null)
            {
                writer.WriteStartObject("input");
                writer.WriteString("kind", code.InputKind);
                writer.WriteString("sha256", code.InputSha256);
                writer.WriteEndObject();
            }

            if (code.Limits != null)
            {
                WriteLimits(writer, code.Limits);
            }

            if (includeFiles && code.StoredText != null)
            {
                WriteStoredText(writer, code.StoredText);
            }

            CodeLanguageFeatures features = RequestCodeExportOperation.Features(code.Language);
            CliReplay options = code.Options;
            writer.WriteStartObject("options");
            writer.WriteString("language", features.Name);
            writer.WriteBoolean("includeSensitive", options.IncludeSensitive);
            writer.WriteBoolean("allowOriginChange", options.AllowOriginChange);
            writer.WriteBoolean("acceptStoredText", options.AcceptStoredText);
            writer.WriteBoolean("unconditional", options.Unconditional);
            writer.WriteString(
                "httpVersion", options.HttpVersionSet ? ReplayTransportOptions.VersionName(options.HttpVersion) : null);
            WriteIncludes(writer, options);
            writer.WriteEndObject();

            writer.WriteStartObject("runtime");
            writer.WriteString("name", features.Runtime);
            writer.WriteString("minimumVersion", features.MinimumVersion);
            writer.WriteEndObject();

            writer.WriteStartArray("programs");
            foreach (CliCodeProgram program in code.Programs)
            {
                writer.WriteStartObject();
                writer.WriteNumber("id", program.Id);
                writer.WriteString("device", program.DeviceId);
                if (program.RequestNumber is long request)
                {
                    writer.WriteNumber("request", request);
                }
                else
                {
                    writer.WriteNull("request");
                }

                writer.WriteNumber("bodyBytes", program.BodyBytes);
                writer.WriteString("httpVersion", ReplayTransportOptions.VersionName(program.HttpVersion));
                writer.WriteStartObject("recognized");
                writer.WriteNumber("headers", program.Recognized.HeaderNames.Count);
                writer.WriteNumber("queryParameters", program.Recognized.QueryParameterNames.Count);
                writer.WriteEndObject();
                writer.WriteString("code", includeFiles ? CliCodeCommand.CodeOf(program.Id, code.Language) : null);
                writer.WriteString(
                    "body", includeFiles && program.BodyBytes > 0 ? CliCodeCommand.BodyOf(program.Id) : null);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }
    }
}