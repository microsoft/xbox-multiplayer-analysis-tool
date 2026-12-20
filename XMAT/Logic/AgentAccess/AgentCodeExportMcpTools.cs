// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace XMAT.AgentAccess
{
    internal sealed class AgentCodeExportMcpTools(
        AgentDataApplication application, AgentSession session, AgentRuntime runtime,
        Func<Func<Task<JsonElement>>, Task<CallToolResult>> wrap)
    {
        internal const string ExportRequestCodeTool = "xmat_export_request_code";

        internal IEnumerable<McpServerTool> Create() =>
        [
            McpServerTool.Create(
                (Func<JsonElement, string, string, string, CancellationToken, Task<CallToolResult>>)ExportAsync,
                new McpServerToolCreateOptions
                {
                    Name = ExportRequestCodeTool,
                    Description = Localization.GetLocalizedString("AGENT_TOOL_EXPORT_REQUEST_CODE"),
                    ReadOnly = false,
                    Destructive = false,
                    Idempotent = true,
                    OpenWorld = true,
                    SerializerOptions = AgentJson.Options,
                }),
        ];

        private Task<CallToolResult> ExportAsync(
            JsonElement request,
            string language,
            string outputPath,
            string idempotencyKey,
            CancellationToken cancellationToken = default) =>
            wrap(async () => AgentJson.Encode(runtime.GetOperation(session,
                await application.ExportRequestCodePathAsync(
                    session, request, language, outputPath, idempotencyKey, cancellationToken))));
    }
}