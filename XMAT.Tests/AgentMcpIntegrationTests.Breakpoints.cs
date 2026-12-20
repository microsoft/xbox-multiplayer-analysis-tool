// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using XMAT.AgentAccess;
using XMAT.DataAbstractionLayer;
using XMAT.Models;
using XMAT.Operations.Captures;
using XMAT.SharedInterfaces;
using XMAT.Tests.Cli;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests
{
    public partial class AgentMcpIntegrationTests
    {
        private const string BreakpointUrl = "http://127.0.0.1:9/breakpoint-canary";

        // The closed set of members of a breakpoint reply and of each pending pause, in the order they are written.
        private static readonly string[] BreakpointStateFields =
        [
            "sourceId", "captureId", "captureEpoch", "availability", "reason", "localTestCapture", "stage", "stages",
            "listeningEndpoint", "capacity", "byteLimit", "maximumPauseSeconds", "count", "truncated", "pending",
        ];

        private static readonly string[] BreakpointPauseFields =
            ["requestNumber", "bodyBytes", "expiresInSeconds", "stage", "egress"];

        [Fact]
        public void BreakpointsShowEachCaptureWithoutWhatDecidesOrIdentifiesAPause()
        {
            _application.Run(_ =>
            {
                using var database = CaptureInvestigationTestData.WebDatabase();
                using var other = CaptureInvestigationTestData.WebDatabase();
                var model = new CaptureAppModel { ActiveDatabase = database };
                var context = new ScriptCaptureContext("breakpoint device");
                var imported = new ScriptCaptureContext("imported device", readOnly: true);
                var foreign = new ScriptCaptureContext("foreign device");
                var pc = new TestCaptureContext(
                    new WebServiceDeviceCaptureController("This PC", DeviceType.LocalPC, false, new ProxyPortPool()),
                    "This PC", readOnly: false, DeviceType.LocalPC);
                model.CaptureDeviceContexts.Add(context);
                model.CaptureDeviceContexts.Add(imported);
                model.CaptureDeviceContexts.Add(foreign);
                model.CaptureDeviceContexts.Add(pc);
                model.NotifyCaptureDataRebound(imported, database);
                var host = new AgentAccessHost(model, Dispatcher.CurrentDispatcher);
                var queue = new BreakpointCoordinator(BreakpointTarget.Create(BreakpointUrl, BreakpointStage.Request, "url"));
                var run = new BreakpointOperator(queue, Guid.NewGuid());
                var pauses = new List<Task<BreakpointWaitStatus>>();
                using var ending = new CancellationTokenSource();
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
                    var schema = Complete(client.ListToolsAsync().AsTask()).Single(item => item.Name == "xmat_get_breakpoints").ProtocolTool;
                    Assert.True(schema.Annotations.ReadOnlyHint);
                    Assert.False(schema.Annotations.OpenWorldHint);
                    Guid Id(ICaptureDeviceContext target) => model.CaptureCatalog.DescribeTarget(target).Id;
                    JsonElement Read(Guid sourceId, Guid captureId) => Payload(Complete(client.CallToolAsync("xmat_get_breakpoints",
                        new Dictionary<string, object> { ["sourceId"] = sourceId, ["captureId"] = captureId }).AsTask()));
                    static string Text(JsonElement state, string name) => state.GetProperty(name).GetString();
                    static int[] Shown(JsonElement state) => state.GetProperty("pending").EnumerateArray()
                        .Select(pause => pause.GetProperty("requestNumber").GetInt32()).ToArray();

                    // Only the summary grant of that very source reads it.
                    Assert.Equal("PermissionDenied", Text(Read(source, Id(context)), "error"));
                    Finish(host.Runtime.SetPermissionsAsync(owner,
                        [new AgentPermission(AgentCapability.SummaryRead, AgentScope.Application)]));
                    Assert.Equal("PermissionDenied", Text(Read(source, Id(context)), "error"));
                    var unknown = Guid.NewGuid();
                    Finish(host.Runtime.SetPermissionsAsync(owner,
                        [summary, new AgentPermission(AgentCapability.SummaryRead, AgentScope.Source(unknown))]));
                    Assert.Equal("SourceChanged", Text(Read(unknown, Id(context)), "error"));
                    Assert.Equal("OperationNotFound", Text(Read(source, Guid.NewGuid()), "error"));

                    // A capture that now belongs to another source is not found through this one.
                    Assert.Equal("NotConfigured", Text(Read(source, Id(foreign)), "availability"));
                    model.NotifyCaptureDataRebound(foreign, other);
                    Assert.Equal("OperationNotFound", Text(Read(source, Id(foreign)), "error"));

                    var state = Read(source, Id(imported));
                    Assert.Equal("Unsupported", Text(state, "availability"));
                    Assert.Equal("ReadOnlyCapture", Text(state, "reason"));
                    state = Read(source, Id(pc));
                    Assert.Equal("Unsupported", Text(state, "availability"));
                    Assert.Equal("UnsupportedDevice", Text(state, "reason"));
                    string[] unset =
                        ["stage", "stages", "listeningEndpoint", "capacity", "byteLimit", "maximumPauseSeconds"];
                    foreach (var field in unset)
                        Assert.Equal(JsonValueKind.Null, state.GetProperty(field).ValueKind);

                    state = Read(source, Id(context));
                    Assert.Equal(BreakpointStateFields, state.EnumerateObject().Select(field => field.Name));
                    Assert.Equal(source, state.GetProperty("sourceId").GetGuid());
                    Assert.Equal(Id(context), state.GetProperty("captureId").GetGuid());
                    Assert.Equal(model.CaptureCatalog.DescribeTarget(context).CaptureEpoch, state.GetProperty("captureEpoch").GetInt64());
                    Assert.Equal("NotConfigured", Text(state, "availability"));
                    Assert.Equal(JsonValueKind.Null, state.GetProperty("reason").ValueKind);
                    Assert.Equal(JsonValueKind.Null, state.GetProperty("stages").ValueKind);
                    Assert.False(state.GetProperty("localTestCapture").GetBoolean());
                    Assert.Equal(0, state.GetProperty("count").GetInt32());
                    Assert.False(state.GetProperty("truncated").GetBoolean());
                    Assert.Empty(Shown(state));

                    // Configured: the limits that an armed start uses, and the loopback listener while it runs unarmed.
                    context.Controller.ApplyBreakpointConfiguration(new(true, true, queue.Target));
                    state = Read(source, Id(context));
                    Assert.Equal("Configured", Text(state, "availability"));
                    Assert.True(state.GetProperty("localTestCapture").GetBoolean());
                    Assert.Equal("Request", Text(state, "stage"));
                    Assert.Equal(["Request"], BreakpointStages(state));
                    Assert.Equal(BreakpointCoordinator.MaximumQueueCapacity, state.GetProperty("capacity").GetInt32());
                    Assert.Equal(BreakpointCoordinator.MaximumRetainedBytes, state.GetProperty("byteLimit").GetInt64());
                    Assert.Equal(30, state.GetProperty("maximumPauseSeconds").GetInt32());
                    Assert.Equal(JsonValueKind.Null, state.GetProperty("listeningEndpoint").ValueKind);
                    context.Controller.IsRunning = true;
                    Assert.Equal($"127.0.0.1:{context.Controller.Port}", Text(Read(source, Id(context)), "listeningEndpoint"));
                    context.Controller.IsRunning = false;

                    // Armed: pauses in admission order, without deciding IDs; a standalone queue stands in for the run.
                    context.Controller.Breakpoints.BeginRun(run, "127.0.0.1:8123");
                    var url = new Uri(BreakpointUrl);
                    foreach (var (number, body) in new[] { (12, 3), (7, 0), (9, 5) })
                    {
                        pauses.Add(queue.PauseAsync(
                            new ClientRequest { RequestNumber = number, Method = "GET", BodyBytes = new byte[body] }, url, ending.Token));
                    }
                    state = Read(source, Id(context));
                    Assert.Equal(BreakpointStateFields, state.EnumerateObject().Select(field => field.Name));
                    Assert.Equal("Armed", Text(state, "availability"));
                    Assert.Equal("Request", Text(state, "stage"));
                    Assert.Equal(["Request"], BreakpointStages(state));
                    Assert.Equal("127.0.0.1:8123", Text(state, "listeningEndpoint"));
                    Assert.Equal(3, state.GetProperty("count").GetInt32());
                    Assert.False(state.GetProperty("truncated").GetBoolean());
                    Assert.Equal([12, 7, 9], Shown(state));
                    var pending = state.GetProperty("pending").EnumerateArray().ToArray();
                    Assert.Equal([3, 0, 5], pending.Select(pause => pause.GetProperty("bodyBytes").GetInt32()));
                    Assert.All(pending, pause =>
                    {
                        Assert.Equal(BreakpointPauseFields, pause.EnumerateObject().Select(field => field.Name));
                        Assert.InRange(pause.GetProperty("expiresInSeconds").GetInt32(), 1, 30);
                        Assert.Equal("Request", Text(pause, "stage"));
                        Assert.Equal("NotForwarded", Text(pause, "egress"));
                    });
                    var raw = state.GetRawText();
                    Assert.DoesNotContain("breakpoint-canary", raw);
                    Assert.DoesNotContain("GET", raw);
                    Assert.All(run.Snapshot().Pending, pause => Assert.DoesNotContain(pause.Id.ToString(), raw, StringComparison.OrdinalIgnoreCase));

                    // The response's row and byte limits cut the pauses to a prefix and say so.
                    Finish(host.Runtime.SetPermissionsAsync(owner, [summary], new AgentLimits(responseRows: 2)));
                    state = Read(source, Id(context));
                    Assert.Equal(3, state.GetProperty("count").GetInt32());
                    Assert.True(state.GetProperty("truncated").GetBoolean());
                    Assert.Equal([12, 7], Shown(state));
                    for (var number = 13; pauses.Count < BreakpointCoordinator.MaximumQueueCapacity; number++)
                        pauses.Add(queue.PauseAsync(new ClientRequest { RequestNumber = number }, url, ending.Token));
                    Assert.Equal(BreakpointCoordinator.MaximumQueueCapacity, queue.ActiveCount);
                    const int Bound = 2048;
                    Finish(host.Runtime.SetPermissionsAsync(owner, [summary], new AgentLimits(responseBytes: Bound)));
                    var limited = Complete(ToolRequest(client, "xmat_get_breakpoints",
                        BreakpointArguments(source, Id(context)), new RequestId("limited")));
                    state = Payload(ToolResult(limited));
                    var shown = Shown(state);
                    Assert.Equal(BreakpointCoordinator.MaximumQueueCapacity, state.GetProperty("count").GetInt32());
                    Assert.True(state.GetProperty("truncated").GetBoolean());
                    Assert.InRange(shown.Length, 1, BreakpointCoordinator.MaximumQueueCapacity - 1);
                    int[] admitted = [12, 7, 9, .. Enumerable.Range(13, BreakpointCoordinator.MaximumQueueCapacity - 3)];
                    Assert.Equal(admitted.Take(shown.Length), shown);
                    // The written reply fits and so does the image that sized it; one more pause would not have fit.
                    Assert.True(WrittenBytes(limited) <= Bound);
                    Assert.True(BreakpointReplyBytes(host.Runtime, state) <= Bound);
                    Assert.True(
                        BreakpointReplyBytes(host.Runtime, WithOneMorePause(state, admitted[shown.Length])) > Bound);
                    Finish(host.Runtime.SetPermissionsAsync(owner, [summary], new AgentLimits(responseBytes: 256)));
                    Assert.Equal("LimitExceeded", Text(Read(source, Id(context)), "error"));

                    // Revoked: nobody can decide the run's pauses any more, so none is shown.
                    Finish(host.Runtime.SetPermissionsAsync(owner, [summary], new AgentLimits()));
                    context.Controller.Breakpoints.MarkRevoked(run.Generation);
                    state = Read(source, Id(context));
                    Assert.Equal("Revoked", Text(state, "availability"));
                    Assert.Equal(["Request"], BreakpointStages(state));
                    Assert.Equal("127.0.0.1:8123", Text(state, "listeningEndpoint"));
                    Assert.Equal(0, state.GetProperty("count").GetInt32());
                    Assert.False(state.GetProperty("truncated").GetBoolean());
                    Assert.Empty(Shown(state));
                }
                finally
                {
                    context.Controller.Breakpoints.EndRun(run.Generation);
                    ending.Cancel();
                    Finish(Task.WhenAll(pauses));
                    Finish(run.DisposeAsync().AsTask());
                    Finish(queue.DisposeAsync().AsTask());
                    if (client != null)
                        Finish(client.DisposeAsync().AsTask());
                    Finish(host.DisposeAsync().AsTask());
                }
            });
        }

        [Fact]
        public void BreakpointsOfAGatewayCaptureNeedAnAuthorizedPlanAndShowEachPausesStageAndEgress()
        {
            _application.Run(_ =>
            {
                using var database = CaptureInvestigationTestData.WebDatabase();
                var model = new CaptureAppModel { ActiveDatabase = database };
                var stale = new ScriptCaptureContext("stale gateway device");
                var authorized = new ScriptCaptureContext("authorized gateway device");
                model.CaptureDeviceContexts.Add(stale);
                model.CaptureDeviceContexts.Add(authorized);
                UpstreamGatewayConfiguration gateway = BreakpointObserverTestData.Gateway();
                stale.Controller.ApplyBreakpointConfiguration(
                    new(true, true, BreakpointTarget.Create(BreakpointUrl, BreakpointStage.Request, "url")));
                stale.Controller.SetGatewayConfiguration(gateway);
                authorized.Controller.SetGatewayConfiguration(gateway);
                BreakpointConfiguration pausing = BreakpointObserverTestData.Pausing(
                    BreakpointCheckpointFlags.Request | BreakpointCheckpointFlags.ForwardedResponse,
                    BreakpointTargetScope.AnyHttpOrigin);
                authorized.Controller.ApplyBreakpointConfiguration(pausing);
                var host = new AgentAccessHost(model, Dispatcher.CurrentDispatcher);
                var queue = new BreakpointCoordinator(pausing.Plan);
                var run = new BreakpointOperator(queue, Guid.NewGuid());
                var pauses = new List<Task<BreakpointWaitStatus>>();
                using var ending = new CancellationTokenSource();
                McpClient client = null;
                try
                {
                    host.MarkReady();
                    host.Enable();
                    client = Complete(Connect(host));
                    Complete(client.CallToolAsync("xmat_get_session").AsTask());
                    var owner = host.FindSession(host.Runtime.GetSessions().Single().Id);
                    var source = Complete(host.GetSourcesAsync()).Single().Id;
                    Finish(host.Runtime.SetPermissionsAsync(owner,
                        [new AgentPermission(AgentCapability.SummaryRead, AgentScope.Source(source))]));
                    JsonElement Read(ICaptureDeviceContext target) => Payload(Complete(client.CallToolAsync(
                        "xmat_get_breakpoints",
                        new Dictionary<string, object>
                        {
                            ["sourceId"] = source,
                            ["captureId"] = model.CaptureCatalog.DescribeTarget(target).Id,
                        }).AsTask()));

                    // A gateway capture whose setup is not an AnyHttpOrigin plan cannot pause, whatever it targets.
                    var state = Read(stale);
                    Assert.Equal(BreakpointStateFields, state.EnumerateObject().Select(field => field.Name));
                    Assert.Equal("Unsupported", state.GetProperty("availability").GetString());
                    Assert.Equal("GatewayRequiresAuthorizedPlan", state.GetProperty("reason").GetString());
                    Assert.True(state.GetProperty("localTestCapture").GetBoolean());
                    Assert.Equal(JsonValueKind.Null, state.GetProperty("stage").ValueKind);
                    Assert.Equal(JsonValueKind.Null, state.GetProperty("stages").ValueKind);
                    Assert.Equal(0, state.GetProperty("count").GetInt32());

                    // Configured with more than one stage: every stage is listed and none stands alone as the stage.
                    state = Read(authorized);
                    Assert.Equal("Configured", state.GetProperty("availability").GetString());
                    Assert.Equal(JsonValueKind.Null, state.GetProperty("reason").ValueKind);
                    Assert.Equal(JsonValueKind.Null, state.GetProperty("stage").ValueKind);
                    Assert.Equal(["Request", "OriginResponse"], BreakpointStages(state));

                    // Each pause says where it stopped and whether its request went out, and through which route.
                    authorized.Controller.Breakpoints.BeginRun(run, "127.0.0.1:8125");
                    var uri = new Uri(BreakpointObserverTestData.OriginUrl);
                    pauses.Add(queue.PauseAsync(queue.BeginFlight("GET", uri), BreakpointStage.Request,
                        new ClientRequest { RequestNumber = 3, Method = "GET" }, uri, ending.Token));
                    pauses.Add(queue.PauseAsync(queue.BeginFlight("GET", uri), BreakpointStage.OriginResponse,
                        new ClientRequest { RequestNumber = 4, Method = "GET" }, uri, ending.Token,
                        new ServerResponse { Status = "200" }, EgressProvenance.Upstream));
                    state = Read(authorized);
                    Assert.Equal(BreakpointStateFields, state.EnumerateObject().Select(field => field.Name));
                    Assert.Equal("Armed", state.GetProperty("availability").GetString());
                    Assert.Equal(JsonValueKind.Null, state.GetProperty("stage").ValueKind);
                    Assert.Equal(["Request", "OriginResponse"], BreakpointStages(state));
                    var rows = state.GetProperty("pending").EnumerateArray().ToArray();
                    Assert.All(rows,
                        row => Assert.Equal(BreakpointPauseFields, row.EnumerateObject().Select(field => field.Name)));
                    Assert.Equal([3, 4], rows.Select(row => row.GetProperty("requestNumber").GetInt32()));
                    Assert.Equal(["Request", "OriginResponse"],
                        rows.Select(row => row.GetProperty("stage").GetString()));
                    Assert.Equal(["NotForwarded", "Upstream"],
                        rows.Select(row => row.GetProperty("egress").GetString()));
                    var raw = state.GetRawText();
                    foreach (var hidden in
                        new[] { "api.example.test", "plan-canary", "AnyHttpOrigin", "LoopbackOnly", "GET" })
                        Assert.DoesNotContain(hidden, raw);
                    Assert.All(run.Snapshot().Pending,
                        pause => Assert.DoesNotContain(pause.Id.ToString(), raw, StringComparison.OrdinalIgnoreCase));
                }
                finally
                {
                    authorized.Controller.Breakpoints.EndRun(run.Generation);
                    ending.Cancel();
                    Finish(Task.WhenAll(pauses));
                    Finish(run.DisposeAsync().AsTask());
                    Finish(queue.DisposeAsync().AsTask());
                    if (client != null)
                        Finish(client.DisposeAsync().AsTask());
                    Finish(host.DisposeAsync().AsTask());
                }
            });
        }

        [Fact]
        public void BreakpointsUnderAGlobalPolicyShowAsManyPausesAsTheWholeReplyCanCarry()
        {
            const int Bound = 4096;
            _application.Run(_ =>
            {
                using var directory = new CliTestDirectory();
                using var database = CaptureInvestigationTestData.WebDatabase();
                var model = new CaptureAppModel { ActiveDatabase = database };
                var context = new ScriptCaptureContext("policy breakpoint device");
                model.CaptureDeviceContexts.Add(context);
                var target = BreakpointTarget.Create(BreakpointUrl, BreakpointStage.Request, "url");
                context.Controller.ApplyBreakpointConfiguration(new(true, true, target));
                var policy = new AgentAccessPolicyService(new(Path.Join(directory.Root, "policy.json")));
                model.ConfigureAgentPolicy(policy, headless: false);
                var host = new AgentAccessHost(model, Dispatcher.CurrentDispatcher, policy: policy,
                    initialLimits: new AgentLimits(responseBytes: Bound));
                var queue = new BreakpointCoordinator(target);
                var run = new BreakpointOperator(queue, Guid.NewGuid());
                var pauses = new List<Task<BreakpointWaitStatus>>();
                using var ending = new CancellationTokenSource();
                McpClient client = null;
                try
                {
                    Complete(policy.SaveAsync(new()
                    {
                        Enabled = true,
                        Actions = AgentActionAccess.InspectAndExport,
                        DataSharing = AgentDataSharing.Complete,
                    }, 0));
                    host.MarkReady();
                    Finish(host.SynchronizePolicyAsync());
                    client = Complete(Connect(host, "policy breakpoints"));
                    var source = Complete(host.GetSourcesAsync()).Single().Id;
                    var capture = model.CaptureCatalog.DescribeTarget(context).Id;
                    context.Controller.Breakpoints.BeginRun(run, "127.0.0.1:8126");
                    var url = new Uri(BreakpointUrl);
                    for (var number = 1; pauses.Count < BreakpointCoordinator.MaximumQueueCapacity; number++)
                        pauses.Add(queue.PauseAsync(new ClientRequest { RequestNumber = number }, url, ending.Token));

                    var written = Complete(ToolRequest(client, "xmat_get_breakpoints",
                        BreakpointArguments(source, capture), new RequestId("policy")));
                    var reply = ToolResult(written);
                    var state = Payload(reply);
                    var shown = state.GetProperty("pending").EnumerateArray()
                        .Select(pause => pause.GetProperty("requestNumber").GetInt32()).ToArray();
                    Assert.Equal("Armed", state.GetProperty("availability").GetString());
                    Assert.Equal(BreakpointCoordinator.MaximumQueueCapacity, state.GetProperty("count").GetInt32());
                    Assert.True(state.GetProperty("truncated").GetBoolean());
                    Assert.InRange(shown.Length, 1, BreakpointCoordinator.MaximumQueueCapacity - 1);
                    Assert.Equal(Enumerable.Range(1, shown.Length), shown);
                    // This host repeats the reply as its text block; all of it fits, and one more pause would not.
                    var text = Assert.IsType<TextContentBlock>(Assert.Single(reply.Content));
                    Assert.Equal(state.GetRawText(), text.Text);
                    Assert.True(WrittenBytes(written) <= Bound);
                    Assert.True(BreakpointReplyBytes(host.Runtime, state) <= Bound);
                    Assert.True(BreakpointReplyBytes(host.Runtime, WithOneMorePause(state, shown.Length + 1)) > Bound);
                }
                finally
                {
                    context.Controller.Breakpoints.EndRun(run.Generation);
                    ending.Cancel();
                    Finish(Task.WhenAll(pauses));
                    Finish(run.DisposeAsync().AsTask());
                    Finish(queue.DisposeAsync().AsTask());
                    if (client != null)
                        Finish(client.DisposeAsync().AsTask());
                    Finish(host.DisposeAsync().AsTask());
                    Finish(policy.DisposeAsync().AsTask());
                }
            });
        }

        [Fact]
        public void BreakpointsOfAHeadlessHostAreUnsupportedForWantOfAnOperator()
        {
            _application.Run(_ =>
            {
                using var directory = new CliTestDirectory();
                using var database = CaptureInvestigationTestData.WebDatabase();
                var model = new CaptureAppModel { ActiveDatabase = database };
                var context = new ScriptCaptureContext("headless device");
                model.CaptureDeviceContexts.Add(context);
                context.Controller.ApplyBreakpointConfiguration(
                    new(true, true, BreakpointTarget.Create(BreakpointUrl, BreakpointStage.Request, "url")));
                var policy = new AgentAccessPolicyService(new(Path.Join(directory.Root, "policy.json")));
                model.ConfigureAgentPolicy(policy, headless: true);
                var host = model.AgentAccess;
                McpClient client = null;
                try
                {
                    Complete(policy.SaveAsync(new()
                    {
                        Enabled = true,
                        Actions = AgentActionAccess.InspectAndExport,
                        DataSharing = AgentDataSharing.Redacted,
                    }, 0));
                    host.MarkReady();
                    Finish(host.SynchronizePolicyAsync());
                    client = Complete(Connect(host));
                    Complete(client.CallToolAsync("xmat_get_session").AsTask());
                    var source = Complete(host.GetSourcesAsync()).Single().Id;
                    var state = Payload(Complete(client.CallToolAsync("xmat_get_breakpoints", new Dictionary<string, object>
                    {
                        ["sourceId"] = source,
                        ["captureId"] = model.CaptureCatalog.DescribeTarget(context).Id
                    }).AsTask()));
                    Assert.Equal("Unsupported", state.GetProperty("availability").GetString());
                    Assert.Equal("NoOperator", state.GetProperty("reason").GetString());
                    Assert.True(state.GetProperty("localTestCapture").GetBoolean());
                    Assert.Equal(JsonValueKind.Null, state.GetProperty("stage").ValueKind);
                    Assert.Equal(JsonValueKind.Null, state.GetProperty("stages").ValueKind);
                    Assert.Equal(0, state.GetProperty("count").GetInt32());
                }
                finally
                {
                    if (client != null)
                        Finish(client.DisposeAsync().AsTask());
                    Finish(host.DisposeAsync().AsTask());
                }
            });
        }

        [Fact]
        public void ProxyOptionsOfALocalTestCaptureOfferOnlyItsLoopbackListener()
        {
            _application.Run(_ =>
            {
                using var setup = new CaptureDeviceTestData();
                var added = setup.Add(new(CaptureDeviceKind.GenericProxyDevice, CaptureType.WebProxy));
                var host = new AgentAccessHost(setup.Model, Dispatcher.CurrentDispatcher,
                    proxyOperations: CaptureProxyOperationsTests.Operations(setup));
                McpClient client = null;
                try
                {
                    host.MarkReady();
                    host.Enable();
                    client = Complete(Connect(host));
                    Complete(client.CallToolAsync("xmat_get_session").AsTask());
                    var session = host.FindSession(host.Runtime.GetSessions().Single().Id);
                    Finish(host.Runtime.SetPermissionsAsync(session,
                        [new AgentPermission(AgentCapability.SummaryRead, AgentScope.Application)]));
                    JsonElement Options() => Payload(Complete(client.CallToolAsync("xmat_get_proxy_options",
                        new Dictionary<string, object> { ["captureId"] = added.CaptureId }).AsTask()));

                    var options = Options();
                    Assert.False(options.GetProperty("localTestCapture").GetBoolean());
                    Assert.Equal("192.0.2.10", Assert.Single(options.GetProperty("sourceAddresses").EnumerateArray()).GetString());
                    setup.Created.Single().Proxy.ApplyBreakpointConfiguration(new(true, false, null));
                    options = Options();
                    Assert.True(options.GetProperty("localTestCapture").GetBoolean());
                    Assert.True(options.GetProperty("manualSetup").GetBoolean());
                    Assert.Equal("127.0.0.1", Assert.Single(options.GetProperty("sourceAddresses").EnumerateArray()).GetString());
                }
                finally
                {
                    if (client != null)
                        Finish(client.DisposeAsync().AsTask());
                    Finish(host.DisposeAsync().AsTask());
                }
            });
        }

        private static Dictionary<string, JsonElement> BreakpointArguments(Guid sourceId, Guid captureId) =>
            new() { ["sourceId"] = Json(sourceId), ["captureId"] = Json(captureId) };

        private static string[] BreakpointStages(JsonElement state) =>
            state.GetProperty("stages").EnumerateArray().Select(stage => stage.GetString()).ToArray();

        // The reply as the tool sizes it on every host: projected for data sharing as a policy host sends it, then
        // repeated as the text block, with the envelope, reserved request ID and server metadata.
        private static long BreakpointReplyBytes(AgentRuntime runtime, JsonElement state) =>
            AgentReplyLimit.WireBytes(
                AgentReplyLimit.Reply(new AgentResponseProjection(runtime.DataPolicy, CancellationToken.None)
                    .Project(state, "xmat_get_breakpoints")),
                AgentReplyLimit.ReserveId,
                AgentReplyLimit.ReserveServerInfo);

        // The same reply with the next admitted pause appended, sized like the last one shown.
        private static JsonElement WithOneMorePause(JsonElement state, int requestNumber)
        {
            JsonObject longer = JsonNode.Parse(state.GetRawText()).AsObject();
            JsonArray pending = longer["pending"].AsArray();
            JsonNode next = pending[pending.Count - 1].DeepClone();
            next["requestNumber"] = requestNumber;
            pending.Add(next);
            return JsonSerializer.SerializeToElement(longer);
        }
    }
}
