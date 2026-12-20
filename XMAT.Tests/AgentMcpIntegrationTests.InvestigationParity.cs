// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using ModelContextProtocol.Client;
using XMAT.AgentAccess;
using XMAT.DataAbstractionLayer;
using XMAT.Models;
using XMAT.Operations.Processes;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;
using CaptureInvestigation = XMAT.ApplicationServices.CaptureInvestigation;
using ReplayExchange = XMAT.Operations.Replay.ReplayExchange;
using ReplayItemResult = XMAT.Operations.Replay.ReplayItemResult;
using ReplayMessage = XMAT.Operations.Replay.ReplayMessage;
using ReplayOutcome = XMAT.Operations.Replay.ReplayOutcome;
using ReplayProvenance = XMAT.WebServiceCapture.ReplayProvenance;
using ReplayRecording = XMAT.WebServiceCapture.ReplayRecording;
using ReplayRecordingTarget = XMAT.WebServiceCapture.ReplayRecordingTarget;
using ReplaySummaryReader = XMAT.Operations.Replay.ReplaySummaryReader;
using ReplayTransportOptions = XMAT.Operations.Replay.ReplayTransportOptions;
using ReplayVerification = XMAT.Operations.Replay.ReplayVerification;
using ReplayVerificationDisposition = XMAT.Operations.Replay.ReplayVerificationDisposition;
using ReplayVerifier = XMAT.Operations.Replay.ReplayVerifier;
using RequestId = ModelContextProtocol.Protocol.RequestId;
using Web = XMAT.WebServiceCapture.WebServiceCaptureMethod;
using WebServiceDeviceCaptureController = XMAT.WebServiceCapture.WebServiceDeviceCaptureController;

namespace XMAT.Tests
{
    public partial class AgentMcpIntegrationTests
    {
        [Fact]
        public void WebSummaryReportsRecordedInterventionsWithoutExposingRuleIdsOrImportedText()
        {
            _application.Run(_ =>
            {
                using var database = new SqLtDatabase();
                database.Initialize();
                var table = database.CreateTable(Web.TableName, WebProxyCaptureSchema.CreateFields());
                string ruleId = Guid.NewGuid().ToString("D");
                (string Stored, string Expected)[] cases =
                [
                    ("none", "None"), ("auto-responder:" + ruleId, "AutoResponder"),
                    ("auto-responder-miss", "AutoResponderMiss"), ("proxy-generated", "ProxyGenerated"),
                    ("breakpoint-aborted", "BreakpointAborted"), ("breakpoint-expired", "BreakpointExpired"),
                    ("breakpoint-limit", "BreakpointLimit"), ("breakpoint-revoked", "BreakpointRevoked"),
                    ("managed-replay-refused", "ManagedReplayRefused"),
                    ("breakpoint-edited", "BreakpointEdited"),
                    (CaptureInvestigationTestData.Secret, "Unknown"),
                    (new string('x', 8192), "Unknown"), ("", "Unknown")
                ];
                foreach (var values in cases.Select(sample => new Dictionary<string, object>
                {
                    [Web.FieldKey_RequestTimestamp] = "2026-01-01T00:00:00Z",
                    [Web.FieldKey_RequestHost] = "127.0.0.1",
                    [Web.FieldKey_RequestMethod] = "GET",
                    [Web.FieldKey_RequestStatus] = "429",
                    [WebProxyCaptureSchema.ResponseInterventionField] = sample.Stored,
                }))
                {
                    table.AddRow(WebProxyCaptureSchema.Project(values, ClientProcessInfo.NotRecorded));
                }
                WithConfirmationClient(new CaptureAppModel { ActiveDatabase = database }, (host, owner, client, _) =>
                {
                    var source = Complete(host.GetSourcesAsync()).Single().Id;
                    var result = RunData(client, host, owner, source, "WebProxy", false, "inspect-intervention");
                    var page = DataPage(client, result);
                    Assert.Equal(cases.Select(sample => sample.Expected), page.GetProperty("rows").EnumerateArray()
                        .Select(row => row.GetProperty("responseIntervention").GetString()));
                    Assert.DoesNotContain(ruleId, page.GetRawText());
                    Assert.DoesNotContain(CaptureInvestigationTestData.Secret, page.GetRawText());
                });
            });
        }

        // Any other stored text reports neither and never appears.
        [Fact]
        public void WebSummaryReportsManagedReplayHopsOnlyFromTheFormXmatRecords()
        {
            _application.Run(_ =>
            {
                using var database = new SqLtDatabase();
                database.Initialize();
                var table = database.CreateTable(Web.TableName, WebProxyCaptureSchema.CreateFields());
                Guid send = Guid.NewGuid();
                string id = send.ToString("N");
                (string Stored, string SendId, int? Hop)[] cases =
                [
                    (new ManagedReplayProvenance(send, 0).ToStoredValue(), id, 0),
                    (new ManagedReplayProvenance(send, 3).ToStoredValue(), id, 3),
                    (new ManagedReplayProvenance(send, 1).ToStoredValue().ToUpperInvariant(), null, null),
                    ("send:" + CaptureInvestigationTestData.Secret + ";hop:1", null, null),
                    (CaptureInvestigationTestData.Secret, null, null),
                    (new string('x', 8192), null, null), ("", null, null)
                ];
                foreach (var values in cases.Select(sample => new Dictionary<string, object>
                {
                    [Web.FieldKey_RequestTimestamp] = "2026-01-01T00:00:00Z",
                    [Web.FieldKey_RequestHost] = "127.0.0.1",
                    [Web.FieldKey_RequestMethod] = "GET",
                    [Web.FieldKey_RequestStatus] = "200",
                    [WebProxyCaptureSchema.ManagedReplay] = sample.Stored,
                }))
                {
                    table.AddRow(WebProxyCaptureSchema.Project(values, ClientProcessInfo.NotRecorded));
                }
                WithConfirmationClient(new CaptureAppModel { ActiveDatabase = database }, (host, owner, client, _) =>
                {
                    var source = Complete(host.GetSourcesAsync()).Single().Id;
                    var result = RunData(client, host, owner, source, "WebProxy", false, "inspect-managed-replay");
                    var page = DataPage(client, result);
                    Assert.Equal(
                        cases.Select(sample => (sample.SendId, sample.Hop)),
                        page.GetProperty("rows").EnumerateArray().Select(row => (
                            row.TryGetProperty("managedSendId", out var sent) ? sent.GetString() : null,
                            row.TryGetProperty("managedHop", out var hop) ? hop.GetInt32() : (int?)null)));
                    Assert.DoesNotContain(CaptureInvestigationTestData.Secret, page.GetRawText());
                });
            });
        }

        [Fact]
        public void WebSummaryReportsOnlyDescriptiveEgressWithoutGatewayIdentity()
        {
            _application.Run(_ =>
            {
                using var database = new SqLtDatabase();
                database.Initialize();
                var table = database.CreateTable(Web.TableName, WebProxyCaptureSchema.CreateFields());
                foreach (string value in new[]
                {
                    "not-forwarded",
                    "direct",
                    "upstream",
                    "https://gateway-secret.example:8443",
                })
                {
                    table.AddRow(WebProxyCaptureSchema.Project(
                        new Dictionary<string, object>
                        {
                            [Web.FieldKey_RequestTimestamp] = "2026-01-01T00:00:00Z",
                            [Web.FieldKey_RequestHost] = "127.0.0.1",
                            [Web.FieldKey_RequestMethod] = "GET",
                            [Web.FieldKey_RequestStatus] = "200",
                            [WebProxyCaptureSchema.Egress] = value,
                        },
                        ClientProcessInfo.NotRecorded));
                }
                WithConfirmationClient(new CaptureAppModel { ActiveDatabase = database }, (host, owner, client, _) =>
                {
                    Guid source = Complete(host.GetSourcesAsync()).Single().Id;
                    Guid result = RunData(client, host, owner, source, "WebProxy", false, "inspect-egress");
                    JsonElement[] rows = DataPage(client, result).GetProperty("rows").EnumerateArray().ToArray();
                    Assert.Equal(
                        new[] { "NotForwarded", "Direct", "Upstream", "Unknown" },
                        rows.Select(row => row.GetProperty("egress").GetString()));
                    Assert.DoesNotContain("gateway-secret", JsonSerializer.Serialize(rows), StringComparison.Ordinal);
                });
            });
        }

        [Fact]
        public void RawInspectionThroughTheRealCompanionIsExactSourceOwnedBoundedAndOriginalSnapshotBound()
        {
            _application.Run(_ =>
            {
                using var database = CaptureInvestigationTestData.WebDatabase();
                using var replacement = CaptureInvestigationTestData.WebDatabase();
                var row = CaptureInvestigationTestData.AddWeb(database, 1);
                var path = CaptureInvestigationTestData.Secret + new string('雪', 8000);
                database.TableByName(Web.TableName).UpdateRow(row, new FieldValue<string>(Web.FieldKey_RequestPath, path));
                var model = new CaptureAppModel { ActiveDatabase = database };
                var host = new AgentAccessHost(model, Dispatcher.CurrentDispatcher);
                McpClient client = null;
                McpClient other = null;
                try
                {
                    host.MarkReady();
                    host.Enable();
                    client = Complete(Connect(host));
                    Complete(client.CallToolAsync("xmat_get_session").AsTask());
                    var owner = host.FindSession(host.Runtime.GetSessions().Single().Id);
                    var source = Complete(host.GetSourcesAsync()).Single().Id;
                    var summary = new AgentPermission(AgentCapability.SummaryRead, AgentScope.Source(source));
                    var raw = new AgentPermission(AgentCapability.RawDataRead, AgentScope.Source(source));
                    Finish(host.Runtime.SetPermissionsAsync(owner, [summary], new(responseRows: 2, responseBytes: 4096)));
                    var result = RunData(client, host, owner, source, "WebProxy", false, "original");
                    var args = new Dictionary<string, object> { ["resultId"] = result, ["kind"] = "Record", ["itemId"] = row };
                    Assert.Equal("PermissionDenied", Payload(Complete(client.CallToolAsync("xmat_get_data_details", args).AsTask()))
                        .GetProperty("error").GetString());
                    Finish(host.Runtime.SetPermissionsAsync(owner, [summary, raw], new(responseRows: 2, responseBytes: 4096)));
                    database.TableByName(Web.TableName).UpdateRow(row, new FieldValue<string>(Web.FieldKey_RequestPath, "changed"));
                    CaptureInvestigationTestData.AddWeb(replacement, 1);
                    model.ActiveDatabase = replacement;
                    database.Dispose();
                    JsonElement field = default;
                    string cursor = null;
                    do
                    {
                        if (cursor != null)
                            args["cursor"] = cursor;
                        var page = Payload(Complete(client.CallToolAsync("xmat_get_data_details", args).AsTask()));
                        Assert.True(Encoding.UTF8.GetByteCount(page.GetRawText()) <= 4096);
                        Assert.Equal(source, page.GetProperty("sourceId").GetGuid());
                        foreach (var value in page.GetProperty("rows").EnumerateArray())
                            if (value.GetProperty("cells")[0].GetProperty("value").GetString() == Web.FieldKey_RequestPath)
                                field = value.Clone();
                        cursor = page.GetProperty("nextCursor").ValueKind == JsonValueKind.Null ? null :
                            page.GetProperty("nextCursor").GetString();
                    } while (cursor != null && field.ValueKind == JsonValueKind.Undefined);
                    Assert.Equal(JsonValueKind.Object, field.ValueKind);
                    Assert.True(field.GetProperty("cells")[1].GetProperty("isTruncated").GetBoolean());
                    var chunkArgs = new Dictionary<string, object>
                    {
                        ["resultId"] = result,
                        ["kind"] = "Record",
                        ["itemId"] = row,
                        ["row"] = field.GetProperty("ordinal").GetInt64(),
                        ["column"] = 1,
                        ["byteOffset"] = Encoding.UTF8.GetByteCount(path) - 13,
                        ["maximumBytes"] = 65536
                    };
                    var chunk = Payload(Complete(client.CallToolAsync("xmat_get_data_detail_value", chunkArgs).AsTask()));
                    Assert.True(chunk.TryGetProperty("bytes", out var chunkBytes), chunk.GetRawText());
                    Assert.Equal(Encoding.UTF8.GetBytes(path)[^13..], chunkBytes.GetBytesFromBase64());
                    Assert.False(chunk.GetProperty("hasMore").GetBoolean());
                    other = Complete(Connect(host, "raw borrower"));
                    Complete(other.CallToolAsync("xmat_get_session").AsTask());
                    var borrower = host.FindSession(host.Runtime.GetSessions().Single(session => session.DeclaredClientName == "raw borrower").Id);
                    Finish(host.Runtime.SetPermissionsAsync(borrower, [summary, raw]));
                    Assert.Equal("OperationNotFound", Payload(Complete(other.CallToolAsync("xmat_get_data_detail_value", chunkArgs).AsTask()))
                        .GetProperty("error").GetString());
                    Finish(host.Runtime.SetPermissionsAsync(owner, [summary]));
                    Finish(host.Runtime.SetPermissionsAsync(owner, [summary, raw]));
                    Assert.Equal("OperationNotFound", Payload(Complete(client.CallToolAsync("xmat_get_data_detail_value", chunkArgs).AsTask()))
                        .GetProperty("error").GetString());
                    Assert.DoesNotContain(CaptureInvestigationTestData.Secret, DataPage(client, result).GetRawText());
                    Complete(client.CallToolAsync("xmat_release_data_result", new Dictionary<string, object> { ["resultId"] = result }).AsTask());
                    Assert.Empty(host.Runtime.GetOwnedResources());
                    Assert.Null(model.SelectedDeviceContext);
                }
                finally
                {
                    if (client != null)
                        Finish(client.DisposeAsync().AsTask());
                    if (other != null)
                        Finish(other.DisposeAsync().AsTask());
                    Finish(host.DisposeAsync().AsTask());
                }
            });
        }

        [Fact]
        public void WebSocketMetadataAndRawPayloadThroughTheCompanionUseExplicitControllerEpochs()
        {
            _application.Run(_ =>
            {
                using var database = CaptureInvestigationTestData.WebDatabase();
                var model = new CaptureAppModel { ActiveDatabase = database };
                var context = new ScriptCaptureContext("websocket device");
                model.CaptureDeviceContexts.Add(context);
                var bytes = Encoding.UTF8.GetBytes(CaptureInvestigationTestData.Secret);
                context.Controller.WebSocketMessages.Add(new WebSocketMessageModel(new WebSocketMessageEventArgs
                {
                    Timestamp = CaptureInvestigationTestData.Start,
                    ConnectionID = 5,
                    RequestNumber = 9,
                    MessageType = WebSocketMessageType.Text,
                    Message = bytes,
                    FromHost = false
                }));
                var host = new AgentAccessHost(model, Dispatcher.CurrentDispatcher);
                McpClient client = null;
                try
                {
                    host.MarkReady();
                    host.Enable();
                    client = Complete(Connect(host));
                    Complete(client.CallToolAsync("xmat_get_session").AsTask());
                    var owner = host.FindSession(host.Runtime.GetSessions().Single().Id);
                    var source = Complete(host.GetSourcesAsync()).Single().Id;
                    var summary = new AgentPermission(AgentCapability.SummaryRead, AgentScope.Source(source));
                    Finish(host.Runtime.SetPermissionsAsync(owner, [summary]));
                    var availability = Payload(Complete(client.CallToolAsync("xmat_list_websocket_captures",
                        new Dictionary<string, object> { ["sourceId"] = source }).AsTask())).GetProperty("rows")[0];
                    Assert.True(availability.GetProperty("available").GetBoolean());
                    var args = new Dictionary<string, object>
                    {
                        ["sourceId"] = source,
                        ["kind"] = "WebSocket",
                        ["idempotencyKey"] = "websockets",
                        ["filter"] = new
                        {
                            deviceName = context.DeviceName,
                            captureId = availability.GetProperty("captureId").GetGuid(),
                            captureEpoch = availability.GetProperty("captureEpoch").GetInt64(),
                            connectionId = 5,
                            messageType = "Text"
                        }
                    };
                    var operation = Payload(Complete(client.CallToolAsync("xmat_search_captures", args).AsTask())).GetProperty("id").GetGuid();
                    Finish(host.Runtime.WaitForCompletionAsync(owner, operation));
                    var result = host.Runtime.GetResult(owner, operation).GetProperty("resultId").GetGuid();
                    var page = DataPage(client, result);
                    Assert.DoesNotContain(CaptureInvestigationTestData.Secret, page.GetRawText());
                    Assert.DoesNotContain(Convert.ToBase64String(bytes), page.GetRawText());
                    Assert.Equal(5, page.GetProperty("rows")[0].GetProperty("connectionId").GetInt32());
                    Finish(host.Runtime.SetPermissionsAsync(owner,
                        [summary, new AgentPermission(AgentCapability.RawDataRead, AgentScope.Source(source))]));
                    var fields = Payload(Complete(client.CallToolAsync("xmat_get_data_details", new Dictionary<string, object>
                    { ["resultId"] = result, ["kind"] = "Record", ["itemId"] = 1 }).AsTask()));
                    var payload = fields.GetProperty("rows").EnumerateArray().Single(row =>
                        row.GetProperty("cells")[0].GetProperty("value").GetString() == "payload");
                    context.Controller.WebSocketMessages.Clear();
                    var chunk = Payload(Complete(client.CallToolAsync("xmat_get_data_detail_value", new Dictionary<string, object>
                    {
                        ["resultId"] = result,
                        ["kind"] = "Record",
                        ["itemId"] = 1,
                        ["row"] = payload.GetProperty("ordinal").GetInt64(),
                        ["column"] = 1
                    }).AsTask()));
                    Assert.True(chunk.TryGetProperty("bytes", out var chunkBytes), chunk.GetRawText());
                    Assert.Equal(bytes, chunkBytes.GetBytesFromBase64());
                    context.Controller.IsRunning = true;
                    context.Controller.IsRunning = false;
                    args["idempotencyKey"] = "stale epoch";
                    operation = Payload(Complete(client.CallToolAsync("xmat_search_captures", args).AsTask())).GetProperty("id").GetGuid();
                    Finish(host.Runtime.WaitForCompletionAsync(owner, operation));
                    Assert.Equal(AgentAccessError.SourceChanged, host.Runtime.GetOperation(owner, operation).Error);
                    Assert.Null(model.SelectedDeviceContext);
                }
                finally
                {
                    if (client != null)
                        Finish(client.DisposeAsync().AsTask());
                    Finish(host.DisposeAsync().AsTask());
                }
            });
        }

        // Results join only through the recording that wrote that row (source, epoch, source stamp, table, row ID);
        // look-alike, foreign, cleared or recreated rows get none, and a change mid-search ends it with SourceChanged.
        [Fact]
        public void ReplaysTabRecordsCarryOnlyTheResultsOfTheirOwnRecording()
        {
            _application.Run(_ =>
            {
                using var directory = new CaptureFileExportTests.DirectoryFixture();
                using var database = CaptureInvestigationTestData.WebDatabase();
                var table = database.TableByName(Web.TableName);
                var model = new CaptureAppModel(Dispatcher.CurrentDispatcher) { ActiveDatabase = database };
                var replays = model.GetOrAddReplayContext();
                var controller = (WebServiceDeviceCaptureController)replays.CaptureController;
                CaptureInvestigationTestData.AddWeb(database, 1);
                RecordReplays(model, table, ReplaySend(1, 7, true), ReplaySend(2, 7, false));
                RecordReplays(model, table, ReplaySend(1, 7, false), ReplaySend(2, 9, true));
                CaptureInvestigationTestData.AddWeb(database, 2, device: replays.DeviceName);
                var recorded = controller.ProxyConnections.ToArray();
                var loadedPath = Replay.ReplayCaptures.WriteXmatcap(directory.Path, "loaded.xmatcap", (replays.DeviceName,
                    Enumerable.Range(1, 6).Select(number => new Replay.CapturedExchange("GET", $"http://127.0.0.1:9/{number}")).ToArray()));
                using var loaded = new SqLtReadonlyDatabase(loadedPath);
                WithConfirmationClient(model, (host, owner, client, _) =>
                {
                    var source = Complete(host.GetSourcesAsync()).Single(item => item.Kind == QuerySourceKind.Active).Id;
                    var first = SearchRecords(client, host, owner, source, "runs");
                    Assert.Equal(6, first.Length);
                    var replayed = first.Where(row => row.TryGetProperty("replay", out var _)).ToArray();
                    Assert.Equal(recorded.Select(row => row.RecordRowId), replayed.Select(row => row.GetProperty("recordId").GetInt64()));
                    Assert.All(replayed, row => Assert.Equal(
                        row.GetProperty("recordId").GetInt64(), row.GetProperty("replay").GetProperty("recordId").GetInt64()));
                    Assert.Equal(new long[] { 1, 2, 3, 4 }, replayed.Select(row => row.GetProperty("requestNumber").GetInt64()));
                    Assert.Equal(new[] { 1, 2, 1, 2 }, replayed.Select(row => row.GetProperty("replay").GetProperty("ordinal").GetInt32()));
                    Assert.Equal(new long[] { 7, 7, 7, 9 }, replayed.Select(row => row.GetProperty("replay").GetProperty("requestNumber").GetInt64()));
                    Assert.Equal(
                        new[] { "match", "mismatch", "mismatch", "match" },
                        replayed.Select(row => row.GetProperty("replay").GetProperty("verification").GetProperty("state").GetString()));
                    Assert.All(replayed, row => Assert.Equal(
                        ("liveMemory", "direct"),
                        (row.GetProperty("replay").GetProperty("evidence").GetString(),
                            row.GetProperty("replay").GetProperty("transport").GetString())));

                    // Another source whose rows have the same IDs and the tab's name.
                    model.LoadedDatabase = loaded;
                    var other = Complete(host.GetSourcesAsync()).Single(item => item.Kind == QuerySourceKind.Loaded).Id;
                    var loadedRecords = SearchRecords(client, host, owner, other, "loaded");
                    Assert.Contains(loadedRecords, row => row.GetProperty("recordId").GetInt64() == recorded[0].RecordRowId);
                    Assert.All(loadedRecords, row => Assert.False(row.TryGetProperty("replay", out var _)));

                    // Rows kept across a clear of the tab are not its rows, even when a new row reuses one of their IDs.
                    UseReplayTable(controller, table);
                    controller.ClearAllCaptures();
                    foreach (var row in recorded)
                        controller.ProxyConnections.Add(row);
                    RecordReplays(model, table, ReplaySend(1, 42, true));
                    var fresh = controller.ProxyConnections.Last();
                    Assert.Equal(recorded[0].RecordRowId, fresh.RecordRowId);
                    var afterClear = Assert.Single(
                        SearchRecords(client, host, owner, source, "after-clear"), row => row.TryGetProperty("replay", out var _));
                    Assert.Equal(
                        (fresh.RecordRowId, 42L, 1),
                        (afterClear.GetProperty("recordId").GetInt64(),
                            afterClear.GetProperty("replay").GetProperty("requestNumber").GetInt64(),
                            afterClear.GetProperty("replay").GetProperty("ordinal").GetInt32()));

                    // A table created again under the same name is another table, with the same source stamp and IDs again.
                    UseReplayTable(controller, null);
                    var recreated = database.CreateTable(Web.TableName, WebProxyCaptureSchema.CreateFields());
                    RecordReplays(model, recreated, ReplaySend(1, 51, true), ReplaySend(2, 52, false));
                    Assert.Equal(fresh.RecordRowId, controller.ProxyConnections.Last().RecordRowId);
                    var again = SearchRecords(client, host, owner, source, "recreated");
                    Assert.Equal(
                        new long[] { 51, 52 },
                        again.Select(row => row.GetProperty("replay").GetProperty("requestNumber").GetInt64()));

                    // A change to the tab after the snapshot was taken ends the search before anything is published.
                    var investigation = (CaptureInvestigation)model.CaptureInvestigation;
                    var dispatcher = Dispatcher.CurrentDispatcher;
                    investigation.SnapshotAcquired = async _ => await dispatcher.InvokeAsync(controller.ClearAllCaptures);
                    try
                    {
                        var operation = Payload(Complete(client.CallToolAsync("xmat_search_captures", new Dictionary<string, object>
                        {
                            ["sourceId"] = source,
                            ["kind"] = "WebProxy",
                            ["idempotencyKey"] = "rebound"
                        }).AsTask())).GetProperty("id").GetGuid();
                        Finish(host.Runtime.WaitForCompletionAsync(owner, operation));
                        Assert.Equal(AgentAccessError.SourceChanged, host.Runtime.GetOperation(owner, operation).Error);
                    }
                    finally
                    {
                        investigation.SnapshotAcquired = null;
                    }
                    Assert.Empty(host.Runtime.GetOwnedResources());
                });
            });
        }

        // Every call naming the result or its operation, even after release or with malformed or escaped arguments, is
        // bounded as written with fixed errors. Managed send correlations keep their exact canonical form under redaction.
        [Fact]
        public void LiveReplayRecordsMakeTheirSearchAnM2ResultUntilTheConnectionEnds()
        {
            _application.Run(_ =>
            {
                using var database = CaptureInvestigationTestData.WebDatabase();
                var table = database.TableByName(Web.TableName);
                var model = new CaptureAppModel(Dispatcher.CurrentDispatcher) { ActiveDatabase = database };
                model.GetOrAddReplayContext();
                var numeric = Guid.ParseExact("00000000000000000000000000000123", "N");
                var mixed = Guid.ParseExact("0123abcd4567ef890123abcd4567ef89", "N");
                RecordReplays(model, table, ManagedSend(1, numeric), ManagedSend(2, mixed), ManagedSend(3, null), ReplaySend(4, 9, true));
                WithConfirmationClient(model, (host, owner, client, _) =>
                {
                    Assert.True(host.Runtime.DataPolicy.Redacts);
                    var source = Complete(host.GetSourcesAsync()).Single(item => item.Kind == QuerySourceKind.Active).Id;
                    var searched = Payload(Complete(client.CallToolAsync("xmat_search_captures", new Dictionary<string, object>
                    {
                        ["sourceId"] = source,
                        ["kind"] = "WebProxy",
                        ["idempotencyKey"] = "live"
                    }).AsTask())).GetProperty("id").GetGuid();
                    Finish(host.Runtime.WaitForCompletionAsync(owner, searched));
                    var result = Payload(Complete(client.CallToolAsync("xmat_get_result",
                        new Dictionary<string, object> { ["operationId"] = searched }).AsTask())).GetProperty("resultId").GetGuid();
                    var replays = DataPage(client, result).GetProperty("rows").EnumerateArray()
                        .Where(row => row.TryGetProperty("replay", out var _)).Select(row => row.GetProperty("replay").Clone())
                        .OrderBy(replay => replay.GetProperty("ordinal").GetInt32()).ToArray();
                    Assert.Equal(
                        new[] { numeric.ToString("N"), mixed.ToString("N"), null, null },
                        replays.Select(replay => replay.TryGetProperty("logicalSendId", out var id) ? id.GetString() : null));
                    Assert.Equal(
                        new[] { "managed", "managed", "managed", "direct" },
                        replays.Select(replay => replay.GetProperty("transport").GetString()));

                    var malformed = new Dictionary<string, JsonElement>
                    {
                        ["resultId"] = Json(result),
                        ["section"] = Json("Records"),
                        ["cursor"] = Json(new { canary = CaptureInvestigationTestData.Secret }),
                    };
                    AssertFixedError(ReplyTo(client, "xmat_get_data_page", malformed, new RequestId("malformed-active")), "InvalidRequest");
                    AssertRepliesBounded(client, host, owner, searched, result, "Records");
                    Assert.Equal("OperationNotFound", Payload(Complete(client.CallToolAsync("xmat_get_data_page",
                        new Dictionary<string, object> { ["resultId"] = result, ["section"] = "Records" }).AsTask()))
                        .GetProperty("error").GetString());
                    AssertFixedError(ReplyTo(client, "xmat_get_data_page", malformed, new RequestId("malformed-retired")), "InvalidRequest");
                    AssertRepliesBounded(client, host, owner, searched, result, "Records");
                    Assert.True(host.HasReplyClassification(owner));
                });
            });
        }

        // Joined replay results are charged before they are kept: one row over budget ends with LimitExceeded and keeps
        // nothing. A legacy grant-only host joins and charges none.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void LiveReplayResultsAreChargedBeforeASearchKeepsThem(bool policy)
        {
            _application.Run(_ =>
            {
                const long Budget = 32 * 1024;
                const int Sends = (int)(Budget / ReplaySummaryReader.RetainedBytesPerRow) + 1;
                using var database = CaptureInvestigationTestData.WebDatabase();
                var table = database.TableByName(Web.TableName);
                var model = new CaptureAppModel(Dispatcher.CurrentDispatcher) { ActiveDatabase = database };
                model.GetOrAddReplayContext();
                RecordReplays(model, table, Enumerable.Range(1, Sends).Select(ordinal => ReplaySend(ordinal, ordinal, true)).ToArray());

                void Check(AgentAccessHost host, AgentSession owner, McpClient client)
                {
                    var source = ActiveSource(host);

                    // A filter that no record matches, so that only the joined replay results are charged.
                    AgentOperationSnapshot Search(string key, long budget)
                    {
                        var operation = Payload(Complete(client.CallToolAsync("xmat_search_captures", new Dictionary<string, object>
                        {
                            ["sourceId"] = source,
                            ["kind"] = "WebProxy",
                            ["filter"] = new Dictionary<string, object> { ["statusCode"] = 418 },
                            ["maximumResultBytes"] = budget,
                            ["idempotencyKey"] = key
                        }).AsTask())).GetProperty("id").GetGuid();
                        Finish(host.Runtime.WaitForCompletionAsync(owner, operation));
                        return host.Runtime.GetOperation(owner, operation);
                    }

                    var over = Search("over-budget", Budget);
                    if (!policy)
                    {
                        Assert.Equal((AgentOperationState.Succeeded, (AgentAccessError?)null), (over.State, over.Error));
                        Assert.Single(host.Runtime.GetOwnedResources());
                        return;
                    }
                    Assert.Equal(
                        (AgentOperationState.Failed, (AgentAccessError?)AgentAccessError.LimitExceeded), (over.State, over.Error));
                    Assert.Empty(host.Runtime.GetOwnedResources());
                    var taken = Search("within-budget", 2 * Budget);
                    Assert.Equal(AgentOperationState.Succeeded, taken.State);
                    var result = Payload(Complete(client.CallToolAsync("xmat_get_result",
                        new Dictionary<string, object> { ["operationId"] = taken.Id }).AsTask())).GetProperty("resultId").GetGuid();
                    Assert.Single(host.Runtime.GetOwnedResources());
                    Assert.False(Complete(client.CallToolAsync("xmat_release_data_result",
                        new Dictionary<string, object> { ["resultId"] = result }).AsTask()).IsError ?? false);
                }

                if (policy)
                    WithConfirmationClient(model, (host, owner, client, _) => Check(host, owner, client));
                else
                    WithGrantOnlyClient(model, (host, owner, client) =>
                    {
                        Finish(host.Runtime.SetPermissionsAsync(owner,
                            [new AgentPermission(AgentCapability.SummaryRead, AgentScope.Source(ActiveSource(host)))]));
                        Check(host, owner, client);
                    });
            });
        }

        // liveMemory is a policy host's alone: a legacy grant-only host keeps the old record shape and no M2 bounds, while
        // capture-recorded provenance stays on both.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void LiveReplayResultsArePolicyHostOnly(bool policy)
        {
            _application.Run(_ =>
            {
                using var database = new SqLtDatabase();
                database.Initialize();
                var table = database.CreateTable(Web.TableName, WebProxyCaptureSchema.CreateFields());
                var send = Guid.NewGuid();
                var physical = table.AddRow(WebProxyCaptureSchema.Project(new Dictionary<string, object>
                {
                    [Web.FieldKey_RequestTimestamp] = "2026-01-01T00:00:00Z",
                    [Web.FieldKey_RequestHost] = "127.0.0.1",
                    [Web.FieldKey_RequestMethod] = "GET",
                    [Web.FieldKey_RequestStatus] = "403",
                    [WebProxyCaptureSchema.ManagedReplay] = new ManagedReplayProvenance(send, 1).ToStoredValue(),
                    [WebProxyCaptureSchema.ResponseInterventionField] = "managed-replay-refused",
                }, ClientProcessInfo.NotRecorded));
                var model = new CaptureAppModel(Dispatcher.CurrentDispatcher) { ActiveDatabase = database };
                model.CaptureAnalyzers.Add(CaptureInvestigationTestData.Analyzer());
                model.DesktopActions.ConfigureSourceNavigation((_, _) => Task.FromResult(false), (_, _) => Task.FromResult(false));
                var replays = (WebServiceDeviceCaptureController)model.GetOrAddReplayContext().CaptureController;
                RecordReplays(model, table, ReplaySend(1, 7, true), ReplaySend(2, 9, false));
                var recorded = replays.ProxyConnections.Select(row => row.RecordRowId).ToArray();
                Assert.Equal(2, recorded.Length);

                // grant gives a legacy session its grants and the rows of each of its pages; a policy host has nothing to give.
                void Check(AgentAccessHost host, AgentSession owner, McpClient client, Action<AgentSession, Guid, int> grant)
                {
                    var source = ActiveSource(host);

                    // The physical row keeps send, hop and refusal; Replays rows carry results only on a policy host.
                    void AssertRecords(Guid result, int[] pages)
                    {
                        var (rows, held) = PageRecords(client, result);
                        Assert.Equal(pages, held);
                        Assert.Equal(
                            recorded.Prepend(physical).Order(), rows.Select(row => row.GetProperty("recordId").GetInt64()).Order());
                        var refused = rows.Single(row => row.GetProperty("recordId").GetInt64() == physical);
                        Assert.Equal(
                            (send.ToString("N"), 1, "ManagedReplayRefused"),
                            (refused.GetProperty("managedSendId").GetString(), refused.GetProperty("managedHop").GetInt32(),
                                refused.GetProperty("responseIntervention").GetString()));
                        Assert.False(refused.TryGetProperty("replay", out var _), refused.GetRawText());
                        foreach (var row in rows.Where(row => recorded.Contains(row.GetProperty("recordId").GetInt64())))
                        {
                            if (policy)
                                Assert.Equal("liveMemory", row.GetProperty("replay").GetProperty("evidence").GetString());
                            else
                                Assert.False(row.TryGetProperty("replay", out var _), row.GetRawText());
                        }
                    }

                    grant(owner, source, 1);
                    var searched = RunData(client, host, owner, source, "WebProxy", false, "search");
                    AssertRecords(searched, policy ? new[] { 3 } : new[] { 1, 1, 1 });
                    Assert.Equal(policy, host.HasReplyClassification(owner));

                    // Limits given after the session connected apply to its next pages, of either result.
                    grant(owner, source, 2);
                    AssertRecords(searched, policy ? new[] { 3 } : new[] { 2, 1 });
                    var analyzed = RunData(client, host, owner, source, "WebProxy", true, "analysis");
                    AssertRecords(analyzed, policy ? new[] { 3 } : new[] { 2, 1 });
                    Assert.Equal(policy, host.HasReplyClassification(owner));

                    var target = Payload(Complete(client.CallToolAsync("xmat_prepare_data_navigation",
                        new Dictionary<string, object> { ["resultId"] = analyzed, ["kind"] = "Report" }).AsTask()));
                    Assert.Equal(source, target.GetProperty("provenance").GetProperty("sourceId").GetGuid());
                    var targetId = target.GetProperty("id").GetGuid();
                    Assert.Contains(Complete(model.DesktopActions.GetNavigationTargetsAsync()), item => item.Id == targetId);

                    McpClient other = null;
                    try
                    {
                        other = Complete(Connect(host, "replay borrower"));
                        Complete(other.CallToolAsync("xmat_get_session").AsTask());
                        var borrower = host.FindSession(
                            host.Runtime.GetSessions().Single(item => item.DeclaredClientName == "replay borrower").Id);
                        grant(borrower, source, 2);
                        foreach (var result in new[] { searched, analyzed })
                        {
                            Assert.Equal("OperationNotFound", Payload(Complete(other.CallToolAsync("xmat_get_data_page",
                                new Dictionary<string, object> { ["resultId"] = result }).AsTask())).GetProperty("error").GetString());
                        }
                    }
                    finally
                    {
                        if (other != null)
                            Finish(other.DisposeAsync().AsTask());
                    }

                    foreach (var result in new[] { searched, analyzed })
                    {
                        Assert.False(Complete(client.CallToolAsync("xmat_release_data_result",
                            new Dictionary<string, object> { ["resultId"] = result }).AsTask()).IsError ?? false);
                    }
                    Assert.Empty(host.Runtime.GetOwnedResources());
                    Assert.Empty(Complete(model.DesktopActions.GetNavigationTargetsAsync()));
                }

                if (policy)
                    WithConfirmationClient(model, (host, owner, client, _) => Check(host, owner, client, (_, _, _) => { }));
                else
                    WithGrantOnlyClient(model, (host, owner, client) => Check(host, owner, client, (session, source, rows) =>
                        Finish(host.Runtime.SetPermissionsAsync(session,
                            [
                                new AgentPermission(AgentCapability.SummaryRead, AgentScope.Source(source)),
                                new AgentPermission(AgentCapability.Navigation, AgentScope.Application)
                            ],
                            new AgentLimits(responseRows: rows)))));
            });
        }

        // The host keeps the result it was given but never makes it an M2 result.
        [Fact]
        public async Task ALegacyHostLeavesAProvidersReplayResultsOffItsPages()
        {
            await using var runtime = new AgentRuntime();
            runtime.Enable();
            var owner = runtime.Connect("legacy owner");
            var source = Guid.NewGuid();
            await runtime.SetPermissionsAsync(owner, [new AgentPermission(AgentCapability.SummaryRead, AgentScope.Source(source))]);
            var provider = new ReplayJoiningInvestigation();
            var application = new AgentDataApplication(runtime, provider, () => true);
            try
            {
                var operation = application.Run(owner, source, CaptureDataKind.WebProxy, null, "joined", false, null, null);
                await runtime.WaitForCompletionAsync(owner, operation);
                Assert.Equal(AgentOperationState.Succeeded, runtime.GetOperation(owner, operation).State);
                var resultId = runtime.GetResult(owner, operation).GetProperty("resultId").GetGuid();
                var row = Assert.Single(
                    application.ReadPage(owner, resultId, CaptureDataSection.Records, null).GetProperty("rows").EnumerateArray());
                Assert.False(row.TryGetProperty("replay", out var _), row.GetRawText());
                Assert.False(application.HasReplyClassification(owner));
                Assert.NotNull(Assert.Single(provider.Result.Records).Replay);
                await application.ReleaseAsync(owner, resultId);
                Assert.Empty(runtime.GetOwnedResources());
            }
            finally
            {
                await application.DisposeResultsAsync();
            }
        }

        // The result is released once read.
        private static JsonElement[] SearchRecords(McpClient client, AgentAccessHost host, AgentSession owner, Guid source, string key)
        {
            var result = RunData(client, host, owner, source, "WebProxy", false, key);
            var rows = DataPage(client, result).GetProperty("rows").EnumerateArray().Select(row => row.Clone())
                .OrderBy(row => row.GetProperty("recordId").GetInt64()).ToArray();
            var released = Complete(client.CallToolAsync("xmat_release_data_result",
                new Dictionary<string, object> { ["resultId"] = result }).AsTask());
            Assert.False(released.IsError ?? false);
            return rows;
        }

        private static Guid ActiveSource(AgentAccessHost host) =>
            Complete(host.GetSourcesAsync()).Single(item => item.Kind == QuerySourceKind.Active).Id;

        private static (JsonElement[] Rows, int[] Pages) PageRecords(McpClient client, Guid result)
        {
            var rows = new List<JsonElement>();
            var pages = new List<int>();
            string cursor = null;
            do
            {
                var page = DataPage(client, result, cursor: cursor);
                var held = page.GetProperty("rows").EnumerateArray().Select(row => row.Clone()).ToArray();
                rows.AddRange(held);
                pages.Add(held.Length);
                cursor = page.GetProperty("hasMore").GetBoolean() ? page.GetProperty("nextCursor").GetString() : null;
            } while (cursor != null);
            return (rows.ToArray(), pages.ToArray());
        }

        // A desktop host without a global policy (legacy tools): sessions get grants and limits only after connecting.
        private static void WithGrantOnlyClient(CaptureAppModel model, Action<AgentAccessHost, AgentSession, McpClient> action)
        {
            var host = new AgentAccessHost(model, Dispatcher.CurrentDispatcher);
            McpClient client = null;
            try
            {
                host.MarkReady();
                host.Enable();
                client = Complete(Connect(host));
                Complete(client.CallToolAsync("xmat_get_session").AsTask());
                Assert.Null(host.Runtime.Policy);
                action(host, host.FindSession(host.Runtime.GetSessions().Single().Id), client);
            }
            finally
            {
                if (client != null)
                    Finish(client.DisposeAsync().AsTask());
                Finish(host.DisposeAsync().AsTask());
            }
        }

        private sealed class ReplayJoiningInvestigation : ICaptureInvestigation
        {
            internal CaptureDataResult Result { get; private set; }

            public Task<IReadOnlyList<CaptureAnalyzerDescriptor>> GetAnalyzersAsync(CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyList<CaptureAnalyzerDescriptor>>([]);

            public Task<CaptureDataResult> SearchAsync(
                Guid sourceId, CaptureDataKind kind, CaptureDataFilter filter, QueryExecutionOptions options,
                CancellationToken cancellationToken = default)
            {
                var record = new CaptureRecordSummary(
                    1, "replays", DateTimeOffset.UnixEpoch, 1, "127.0.0.1", "GET", 200, null, null, null, null, null, false, false)
                {
                    Replay = new ReplayResultRow
                    {
                        Ordinal = 1,
                        RecordId = 1,
                        Outcome = "completed",
                        Verification = new ReplayResultVerification
                        {
                            State = "notRequested",
                            Reason = "none",
                            Differences = [],
                            DetailState = "notRequested",
                        },
                        Transport = "direct",
                        Evidence = "liveMemory",
                    },
                };
                Result = new CaptureDataResult(
                    Guid.NewGuid(), sourceId, Guid.NewGuid(), DateTimeOffset.UnixEpoch, kind, false, 1, 1, 0, 0, null, null,
                    [record], [], [], new Dictionary<long, IReadOnlyList<CaptureEvidence>>());
                return Task.FromResult(Result);
            }

            public Task<CaptureDataResult> AnalyzeAsync(
                Guid sourceId, CaptureDataKind kind, CaptureDataFilter filter, QueryExecutionOptions options,
                CancellationToken cancellationToken = default) =>
                Task.FromException<CaptureDataResult>(new CaptureDataException(CaptureDataError.UnsupportedData));
        }

        // One run of the model's Replays tab, recorded on the calling UI thread.
        private static void RecordReplays(CaptureAppModel model, IDataTable table, params ReplayItemResult[] sends)
        {
            using var cancellation = new CancellationTokenSource();
            using ReplayRecording recording = new ReplayRecordingTarget(model, action => action(), _ => table)
                .TryBegin(cancellation, _ => ReplayProvenance.Composed);
            Assert.NotNull(recording);
            foreach (var send in sends)
                recording.Recorder.Add(send, ReplayAnswer());
        }

        private static ReplayItemResult ReplaySend(int ordinal, long requestNumber, bool matched) => new(
            ordinal, null, requestNumber, 1, ReplayOutcome.Completed, 200, TimeSpan.Zero, 5, 0, null,
            new ReplayVerification(matched ? Array.Empty<string>() : new[] { ReplayVerifier.BodyDifference }),
            VerificationDisposition: matched ? ReplayVerificationDisposition.Matched : ReplayVerificationDisposition.Mismatched,
            VerifyDiffRequested: false);

        private static ReplayItemResult ManagedSend(int ordinal, Guid? send) => new(
            ordinal, null, ordinal, 1, ReplayOutcome.Completed, 200, TimeSpan.Zero, 5, 0, null, null,
            Transport: ReplayTransportOptions.ManagedName, ManagedSendId: send,
            VerificationDisposition: ReplayVerificationDisposition.NotRequested, VerifyDiffRequested: false);

        private static ReplayExchange ReplayAnswer() => new()
        {
            Outcome = ReplayOutcome.Completed,
            Request = new ReplayMessage(
                "GET / HTTP/1.1", new[] { new KeyValuePair<string, string>("Host", "127.0.0.1:9") }, null, null),
            Response = new ReplayMessage("HTTP/1.1 200 OK", null, null, "reply"u8.ToArray()),
            RequestUri = new Uri("http://127.0.0.1:9/"),
            StatusCode = 200,
            Started = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        };

        // The table that the tab's own operations, such as clearing it, read and write.
        private static void UseReplayTable(WebServiceDeviceCaptureController controller, IDataTable table) =>
            typeof(WebServiceDeviceCaptureController)
                .GetField("_dataTable", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .SetValue(controller, table);
    }
}
