// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using XMAT.SharedInterfaces;

namespace XMAT.AgentAccess
{
    internal sealed class AgentGatewayMcpTools(
        AgentGatewayApplication gateway,
        AgentSession session,
        AgentRuntime runtime,
        Func<Func<Task<JsonElement>>, Task<CallToolResult>> wrap)
    {
        internal McpServerPrimitiveCollection<McpServerTool> Create() =>
        [
            AgentMcpTools.Tool(
                (Func<Guid, CancellationToken, Task<CallToolResult>>)GetAsync,
                "xmat_get_upstream_gateway",
                "AGENT_TOOL_GATEWAY_GET",
                true),
            AgentMcpTools.Tool(
                (Func<Guid, long, string, string, string, Guid?, int, string, CancellationToken, Task<CallToolResult>>)SetAsync,
                "xmat_set_upstream_gateway",
                "AGENT_TOOL_GATEWAY_SET",
                false),
            AgentMcpTools.Tool(
                (Func<int, CancellationToken, Task<CallToolResult>>)ListCredentialsAsync,
                "xmat_list_upstream_gateway_credentials",
                "AGENT_TOOL_GATEWAY_CREDENTIALS",
                true),
        ];

        private Task<CallToolResult> GetAsync(Guid captureId, CancellationToken cancellationToken = default) =>
            wrap(() => gateway.GetAsync(session, captureId, cancellationToken));

        private Task<CallToolResult> SetAsync(
            Guid captureId,
            long expectedRevision,
            string mode,
            string authentication,
            string idempotencyKey,
            Guid? credentialId = null,
            int connectTimeoutSeconds = 15,
            string endpoint = null,
            CancellationToken cancellationToken = default) => wrap(async () =>
            {
                if (!Enum.TryParse(mode, ignoreCase: true, out CaptureGatewayKind kind) ||
                    !Enum.TryParse(authentication, ignoreCase: true, out CaptureGatewayAuthentication auth))
                {
                    throw new AgentAccessException(AgentAccessError.InvalidRequest);
                }
                var settings = new CaptureGatewaySettings(kind, endpoint, auth, credentialId, connectTimeoutSeconds);
                Guid operationId = await gateway.SubmitSetAsync(
                    session,
                    captureId,
                    expectedRevision,
                    settings,
                    idempotencyKey,
                    cancellationToken);
                return AgentJson.Encode(runtime.GetOperation(session, operationId));
            });

        private Task<CallToolResult> ListCredentialsAsync(
            int offset = 0,
            CancellationToken cancellationToken = default) =>
            wrap(() => gateway.ListCredentialsAsync(session, offset, cancellationToken));
    }
}
