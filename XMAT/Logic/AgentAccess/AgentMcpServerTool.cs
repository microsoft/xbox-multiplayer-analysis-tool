// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using XMAT.Operations.Replay;
using XMAT.SharedInterfaces;

namespace XMAT.AgentAccess
{
    // Server-classified M2 replies are bounded exactly as transported, even after data retirement.
    // Unknown bounds send nothing.
    internal sealed class AgentMcpServerTool(
        McpServerTool inner, AgentRuntime runtime, AgentSession session,
        IAgentReplyClassifier classifier = null, Action closeConnection = null, int? responseBytes = null)
        : DelegatingMcpServerTool(inner)
    {
        private static readonly string[] ReturnedIdentities = ["id", "resultId"];

        public override async ValueTask<CallToolResult> InvokeAsync(
            RequestContext<CallToolRequestParams> request, CancellationToken cancellationToken = default)
        {
            var dataRevision = runtime.DataRevision;
            var bounded = Classifies(request.Params);
            var submission = AgentSubmissionProvenance.Begin();
            try
            {
                var result = runtime.DataPolicy.Redacts && ProtocolTool.Name == "xmat_get_data_detail_value"
                    ? new CallToolResult
                    {
                        StructuredContent = AgentJson.Encode(new
                        {
                            omitted = true,
                            reason = Localization.GetLocalizedString("AGENT_FILTERED_DETAIL_OMITTED")
                        })
                    }
                    : await InvokeToolAsync(request, bounded, cancellationToken);
                // A server reply may newly classify the call; bounded calls stay bounded.
                bounded = bounded || ClassifiesReturned(result);
                if (bounded && result.IsError == true)
                    result = FixedError(result);
                result = await ConfirmAsync(result, request, bounded, submission.Created, cancellationToken);
                if (dataRevision != runtime.DataRevision)
                    return Bound(Error(AgentAccessError.SourceChanged), request, bounded);
                if (result.StructuredContent is { } content)
                {
                    var projected = new AgentResponseProjection(runtime.DataPolicy, cancellationToken).Project(content, ProtocolTool.Name);
                    result.StructuredContent = projected;
                    result.Content = [new TextContentBlock { Text = projected.GetRawText() }];
                }
                else
                    result.Content = result.Content.OfType<TextContentBlock>().Select(block => new TextContentBlock
                    {
                        Text = runtime.DataPolicy.Redacts ? runtime.DataPolicy.Text(block.Text, cancellationToken) : block.Text
                    }).Cast<ContentBlock>().ToArray();
                if (bounded)
                    return Bound(result, request);
                return JsonSerializer.SerializeToUtf8Bytes(result, McpJsonUtilities.DefaultOptions).Length >
                    runtime.GetSession(session).Limits.ResponseBytes ? Error(AgentAccessError.LimitExceeded) : result;
            }
            catch (OperationCanceledException) { throw; }
            catch (AgentAccessException exception) { return Bound(Error(exception.Error), request, bounded); }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            { return Bound(Error(AgentAccessError.ExecutionFailed), request, bounded); }
            finally
            {
                submission.End();
            }
        }

        // SDK argument binding can throw before tool code and echo client input;
        // M2 calls replace it with fixed InvalidRequest.
        private async ValueTask<CallToolResult> InvokeToolAsync(
            RequestContext<CallToolRequestParams> request, bool bounded, CancellationToken cancellationToken)
        {
            try
            {
                return await base.InvokeAsync(request, cancellationToken);
            }
            catch (Exception exception) when (bounded && exception is JsonException or ArgumentException { ParamName: "arguments" })
            {
                return Error(AgentAccessError.InvalidRequest);
            }
        }

        // A classifier that cannot answer leaves the call bounded, never under the weaker generic check.
        private bool Classifies(CallToolRequestParams parameters)
        {
            try
            { return classifier?.Classifies(parameters) == true; }
            catch (AgentAccessException)
            { return true; }
        }

        private bool ClassifiesReturned(CallToolResult result)
        {
            if (classifier == null || result.IsError == true ||
                result.StructuredContent is not { ValueKind: JsonValueKind.Object } content)
                return false;
            foreach (var name in ReturnedIdentities)
            {
                if (content.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
                    value.TryGetGuid(out var id) && classifier.ClassifiesReply(id))
                    return true;
            }
            return false;
        }

        private CallToolResult Bound(CallToolResult result, RequestContext<CallToolRequestParams> request, bool bounded) =>
            bounded ? Bound(result, request) : result;

        // Send the reply or fixed LimitExceeded only if the exact wire image fits; otherwise close the connection.
        private CallToolResult Bound(CallToolResult result, RequestContext<CallToolRequestParams> request)
        {
            if (Fits(result, request))
                return result;
            var refusal = Error(AgentAccessError.LimitExceeded);
            if (Fits(refusal, request))
                return refusal;
            closeConnection?.Invoke();
            throw new OperationCanceledException("The reply could not be bounded.");
        }

        private bool Fits(CallToolResult reply, RequestContext<CallToolRequestParams> request) =>
            responseBytes is int bytes &&
            AgentReplyLimit.WireBytes(reply, request.JsonRpcRequest?.Id ?? AgentReplyLimit.ReserveId,
                request.Server?.ServerOptions?.ServerInfo) <= AgentReplyLimit.Ceiling(bytes);

        // Connection response limits remain authoritative after close/revocation; unknown limits send nothing.
        internal static int? ResponseBytesOf(AgentRuntime runtime, AgentSession session)
        {
            try
            { return runtime.GetSession(session).Limits.ResponseBytes; }
            catch (AgentAccessException)
            { return null; }
        }

        // M2 errors expose only fixed server text and an allow-listed refusal code.
        private static CallToolResult FixedError(CallToolResult result)
        {
            if (result.StructuredContent is not { ValueKind: JsonValueKind.Object } content ||
                !content.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.String ||
                !Enum.TryParse(error.GetString(), out AgentAccessError known) || !Enum.IsDefined(known) ||
                known.ToString() != error.GetString())
                return Error(AgentAccessError.InvalidRequest);
            if (!content.TryGetProperty("code", out var code) || code.ValueKind != JsonValueKind.String ||
                code.GetString() is not (ReplaySummaryReader.InvalidCode or ReplaySummaryReader.UnsupportedCode))
                return Error(known);
            return new()
            {
                IsError = true,
                StructuredContent = AgentJson.Encode(new { error = known, code = code.GetString() }),
                Content = [new TextContentBlock { Text = known.ToString() }]
            };
        }

        private async Task<CallToolResult> ConfirmAsync(
            CallToolResult result, RequestContext<CallToolRequestParams> request, bool bounded, Guid? created,
            CancellationToken cancellationToken)
        {
            if (result.IsError == true || result.StructuredContent is not { ValueKind: JsonValueKind.Object } content ||
                !content.TryGetProperty("state", out var state) || state.GetString() != nameof(AgentOperationState.AwaitingApproval) ||
                !content.TryGetProperty("id", out var id) || !id.TryGetGuid(out var operationId))
                return result;
            var confirmation = runtime.GetConfirmation(session, operationId);
            if (confirmation == null)
                return new() { StructuredContent = AgentJson.Encode(runtime.GetOperation(session, operationId)) };
            var pending = Pending(operationId, confirmation);
            if (bounded)
            {
                // Show confirmation only after its exact reply fits; otherwise its creating call withdraws it.
                var projected = new AgentResponseProjection(runtime.DataPolicy, cancellationToken).Project(pending, ProtocolTool.Name);
                if (!Fits(AgentReplyLimit.Reply(projected), request))
                {
                    if (created == operationId && classifier != null)
                        await classifier.RetractCreatedAsync(operationId);
                    return Error(AgentAccessError.LimitExceeded);
                }
                if (classifier?.ExposePending(operationId) == false)
                {
                    await classifier.RetractCreatedAsync(operationId);
                    return new() { StructuredContent = AgentJson.Encode(runtime.GetOperation(session, operationId)) };
                }
            }
            if (ProtocolTool.Name is not "xmat_get_operation" and not "xmat_confirm_operation" &&
                request.Server.ClientCapabilities?.Elicitation?.Form != null)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromMinutes(2));
                try
                {
                    var response = await request.Server.ElicitAsync(new ElicitRequestParams
                    {
                        Mode = "form",
                        Message = runtime.DataPolicy.Redacts
                            ? runtime.DataPolicy.Text(confirmation.Warning, timeout.Token) : confirmation.Warning,
                        RequestedSchema = new()
                        {
                            Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
                            {
                                ["accept"] = new ElicitRequestParams.BooleanSchema
                                {
                                    Title = Localization.GetLocalizedString("AGENT_CONFIRM_ACCEPT"),
                                    Description = Localization.GetLocalizedString("AGENT_CONFIRM_ADVISORY"),
                                    Default = false
                                }
                            },
                            Required = ["accept"]
                        }
                    }, timeout.Token);
                    var accepted = response.IsAccepted && response.Content?.TryGetValue("accept", out var acceptedValue) == true &&
                        acceptedValue.ValueKind == JsonValueKind.True;
                    return new()
                    {
                        StructuredContent = AgentJson.Encode(runtime.Confirm(
                        session, operationId, confirmation.ConfirmationToken, accepted))
                    };
                }
                catch (OperationCanceledException)
                {
                    await runtime.CancelAsync(session, operationId);
                    cancellationToken.ThrowIfCancellationRequested();
                    return new() { StructuredContent = AgentJson.Encode(runtime.GetOperation(session, operationId)) };
                }
                catch (McpException) { }
            }
            return new() { StructuredContent = pending };
        }

        private JsonElement Pending(Guid operationId, AgentConfirmation confirmation)
        {
            var pending = JsonSerializer.SerializeToNode(runtime.GetOperation(session, operationId), AgentJson.Options).AsObject();
            pending["confirmation"] = JsonSerializer.SerializeToNode(confirmation, AgentJson.Options);
            pending["continueWith"] = "xmat_confirm_operation";
            return AgentJson.Encode(pending);
        }

        private static CallToolResult Error(AgentAccessError error) => new()
        {
            IsError = true,
            StructuredContent = AgentJson.Encode(new { error }),
            Content = [new TextContentBlock { Text = error.ToString() }]
        };
    }

    internal interface IAgentReplyClassifier
    {
        bool Classifies(CallToolRequestParams parameters);

        bool ClassifiesReply(Guid id);

        bool ExposePending(Guid operationId);

        // Withdraw only operations no reply has exposed, coalescing concurrent withdrawal.
        Task RetractCreatedAsync(Guid operationId);
    }

    // Async-local operation admitted by this call, which alone may withdraw it before exposure.
    internal sealed class AgentSubmissionProvenance
    {
        private static readonly AsyncLocal<AgentSubmissionProvenance> Current = new();

        internal Guid? Created { get; private set; }

        internal static AgentSubmissionProvenance Begin() => Current.Value = new AgentSubmissionProvenance();

        internal static void RecordCreated(Guid operationId)
        {
            if (Current.Value is { } call)
                call.Created = operationId;
        }

        internal void End()
        {
            if (ReferenceEquals(Current.Value, this))
                Current.Value = null;
        }
    }

    // M2 bound is min(session limit, 1 MiB) over the complete framed JSON-RPC wire image.
    internal static class AgentReplyLimit
    {
        internal const int MaximumBytes = 1024 * 1024;

        // Reserve covers numeric IDs and bounded unescaped strings; final sending measures the actual ID.
        internal const int CorrelationReserveBytes = 128;

        internal static RequestId ReserveId { get; } = new(new string('0', CorrelationReserveBytes));

        internal static Implementation ReserveServerInfo { get; } = new() { Name = "XMAT", Version = "0.3.0" };

        internal static int Ceiling(int sessionResponseBytes) => Math.Min(sessionResponseBytes, MaximumBytes);

        internal static CallToolResult Reply(JsonElement projected) => new()
        {
            StructuredContent = projected,
            Content = [new TextContentBlock { Text = projected.GetRawText() }]
        };

        // Model SDK defaults (`resultType:"complete"` and serverInfo) on a serialized copy, never the caller's result.
        internal static long WireBytes(CallToolResult result, RequestId id, Implementation serverInfo = null)
        {
            ArgumentNullException.ThrowIfNull(result);
            var node = JsonSerializer.SerializeToNode(result, McpJsonUtilities.DefaultOptions);
            if (node is JsonObject typed && typed["resultType"] is null)
                typed["resultType"] = JsonValue.Create("complete");
            if (serverInfo != null && node is JsonObject body)
            {
                if (body["_meta"] is not JsonObject meta)
                {
                    meta = new JsonObject();
                    body["_meta"] = meta;
                }

                meta[MetaKeys.ServerInfo] = JsonSerializer.SerializeToNode(serverInfo, McpJsonUtilities.DefaultOptions);
            }

            JsonRpcMessage message = new JsonRpcResponse { Id = id, Result = node };
            return JsonSerializer.SerializeToUtf8Bytes(message, McpJsonUtilities.DefaultOptions).LongLength + 1;
        }

        // Preflight includes reserved correlation ID and server metadata.
        internal static bool Fits(JsonElement projected, int ceiling) =>
            WireBytes(Reply(projected), ReserveId, ReserveServerInfo) <= ceiling;
    }
}
