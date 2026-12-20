// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using XMAT.DataAbstractionLayer;
using XMAT.Operations;
using XMAT.Operations.Captures;
using XMAT.Operations.Matching;
using XMAT.Operations.Replay;
using XMAT.Scripting;
using XMAT.SharedInterfaces;
using XMAT.Tests.Cli;
using XMAT.Tests.Operations.Analysis;
using XMAT.Tests.Replay;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Proxy
{
    [Collection(IsolatedProxyTests.Name)]
    public sealed class BreakpointEditCaptureTests
    {
        private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

        [Fact]
        public async Task RequestEditDoesNotRerunScriptAndRecordsOriginalAndEffectiveEvidence()
        {
            using var directory = new CliTestDirectory();
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync();
            await using LoopbackOrigin editedOrigin = await LoopbackOrigin.StartAsync();
            string url = origin.Url("/edit-request");
            string editedUrl = editedOrigin.Url("/edited-request");
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            BreakpointPlan plan = Plan(url, "POST", BreakpointCheckpointFlags.Request);
            capture.Controller.ApplyBreakpointConfiguration(new(true, true, null, plan));
            ScriptModel script = capture.Controller.Scripts[WebServiceCaptureScriptableEventType.WebRequest];
            script.Script =
                "if (Params.Request.Method != \"CONNECT\") { " +
                "Params.Request.Headers.Add(\"X-Script-Run\", \"one\"); }";
            Assert.Equal(
                ScriptActivationResult.Enabled,
                await script.EnableScriptAsync<WebServiceCaptureScriptParams>());
            await capture.StartBreakpointProxyAsync();
            using HttpClient client = capture.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new ByteArrayContent("original"u8.ToArray()),
            };
            Task<HttpResponseMessage> sending = client.SendAsync(request);
            try
            {
                BreakpointOperatorView view = await ViewAsync(
                    capture.Controller,
                    current => current.Pending.Count == 1);
                BreakpointPause pause = Assert.Single(view.Pending);
                CaptureRowKey rowKey = pause.Row;
                BreakpointEditTarget target = capture.EditTarget;
                BreakpointPauseIdentity identity = Identity(target, pause);
                var patch = new BreakpointPatch(Request: new(
                    Method: "PUT",
                    Target: editedUrl,
                    Headers: new([], [new(
                        "X-Edited",
                        System.Collections.Immutable.ImmutableArray.Create("yes"))]),
                    Body: new(
                        "changed"u8.ToArray(),
                        BreakpointBodyRepresentation.Identity,
                        "text/plain")));

                OperationResult<BreakpointEditDecisionResult> edited =
                    await new BreakpointEditDecisionOperation().ExecuteAsync(
                        new(
                            target,
                            identity,
                            patch,
                            BreakpointEditConsent.MethodChange |
                                BreakpointEditConsent.OriginChange,
                            BreakpointEditActor.Desktop),
                        OperationContext.None,
                        CancellationToken.None);

                Assert.True(edited.Succeeded);
                Assert.Equal(BreakpointWaitStatus.Resumed, await pause.Ended.WaitAsync(Wait));
                using HttpResponseMessage response = await sending.WaitAsync(Wait);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                ObservedRequest observed = Assert.Single(editedOrigin.Requests);
                Assert.Equal("PUT", observed.Method);
                Assert.Equal("/edited-request", observed.Path);
                Assert.Equal("changed", Encoding.UTF8.GetString(observed.Body));
                Assert.Equal("one", observed.Headers["X-Script-Run"]);
                Assert.Equal("yes", observed.Headers["X-Edited"]);
                Assert.Empty(origin.Requests);
                await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
                IDataRecord row = capture.RowFor(rowKey);
                Assert.Equal("PUT", row.Str(WebServiceCaptureMethod.FieldKey_RequestMethod));
                Assert.Equal("/edited-request", row.Str(WebServiceCaptureMethod.FieldKey_RequestPath));
                Assert.Contains(
                    "X-Edited: yes",
                    row.Str(WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders),
                    StringComparison.Ordinal);
                Assert.Equal(
                    Convert.ToBase64String("changed"u8),
                    row.Str(WebServiceCaptureMethod.FieldKey_RequestBody));
                Assert.Equal(
                    Convert.ToBase64String("original"u8),
                    row.Str(BreakpointEditEvidenceFields.OriginalRequestBody));
                Assert.Equal(
                    Convert.ToBase64String("changed"u8),
                    row.Str(BreakpointEditEvidenceFields.EffectiveRequestBody));
                Assert.Equal("POST", row.Str(BreakpointEditEvidenceFields.OriginalRequestMethod));
                Assert.Equal("PUT", row.Str(BreakpointEditEvidenceFields.EffectiveRequestMethod));
                Assert.Equal(url, row.Str(BreakpointEditEvidenceFields.OriginalRequestTarget));
                Assert.Equal(
                    editedUrl,
                    row.Str(BreakpointEditEvidenceFields.EffectiveRequestTarget));
                Assert.Contains(
                    "X-Edited: yes",
                    row.Str(BreakpointEditEvidenceFields.EffectiveRequestHeaders),
                    StringComparison.Ordinal);
                Assert.Equal("not-forwarded", row.Str(BreakpointEditEvidenceFields.Provenance));
                Assert.Equal("Request", row.Str(BreakpointEditEvidenceFields.Stage));
                Assert.Equal("Desktop", row.Str(BreakpointEditEvidenceFields.Actor));
                Assert.Equal(
                    ResponseIntervention.BreakpointEdited,
                    WebProxyCaptureSchema.ReadResponseIntervention(row));
                string authority = new Uri(editedUrl).Authority;
                Assert.Contains(
                    $"Host: {authority}",
                    row.Str(WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders),
                    StringComparison.OrdinalIgnoreCase);
                string saz = Path.Join(directory.Root, "edited.saz");
                FiddlerSazHandler.CreateSazFile(
                    saz,
                    [new ProxyConnectionModel(row)]);
                string sazRequest = Encoding.Latin1.GetString(
                    ProcessCaptures.Entries(saz)["raw/1_c.txt"]);
                Assert.Contains(
                    $"Host: {authority}",
                    sazRequest,
                    StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                await StopAndObserveAsync(capture, sending);
            }
        }

        [Fact]
        public async Task ChainedResponseEditKeepsTheTrueOriginalRequestEvidence()
        {
            await using var origin = new LoopbackHttpServer(
                _ => new LoopbackResponse(
                    Status: 200,
                    Reason: "Original",
                    Headers: "X-Origin: yes\r\n",
                    Body: "original-response"u8.ToArray()));
            string originalUrl = origin.Origin + "/double-edit";
            string editedUrl = origin.Origin + "/double-edited-request";
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            capture.Controller.ApplyBreakpointConfiguration(new(
                true,
                true,
                null,
                Plan(
                    originalUrl,
                    "POST",
                    BreakpointCheckpointFlags.Request |
                        BreakpointCheckpointFlags.ForwardedResponse)));
            await capture.StartBreakpointProxyAsync();
            using HttpClient client = capture.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, originalUrl)
            {
                Content = new ByteArrayContent("original-request"u8.ToArray()),
            };
            request.Headers.Add("X-Original", "yes");
            Task<HttpResponseMessage> sending = client.SendAsync(request);
            try
            {
                BreakpointPause requestPause = Assert.Single((await ViewAsync(
                    capture.Controller,
                    current => current.Pending.Count == 1 &&
                        current.Pending[0].Stage == BreakpointStage.Request)).Pending);
                CaptureRowKey rowKey = requestPause.Row;
                BreakpointEditTarget target = capture.EditTarget;
                var requestPatch = new BreakpointPatch(Request: new(
                    Method: "PUT",
                    Target: editedUrl,
                    Headers: new([], [new(
                        "X-Request-Edited",
                        System.Collections.Immutable.ImmutableArray.Create("yes"))]),
                    Body: new(
                        "edited-request"u8.ToArray(),
                        BreakpointBodyRepresentation.Identity,
                        "text/plain")));

                OperationResult<BreakpointEditDecisionResult> requestEdit =
                    await new BreakpointEditDecisionOperation().ExecuteAsync(
                        new(
                            target,
                            Identity(target, requestPause),
                            requestPatch,
                            BreakpointEditConsent.MethodChange,
                            BreakpointEditActor.Desktop),
                        OperationContext.None,
                        CancellationToken.None);
                Assert.True(requestEdit.Succeeded);
                Assert.Equal(
                    BreakpointWaitStatus.Resumed,
                    await requestPause.Ended.WaitAsync(Wait));

                BreakpointPause responsePause = Assert.Single((await ViewAsync(
                    capture.Controller,
                    current => current.Pending.Count == 1 &&
                        current.Pending[0].Stage == BreakpointStage.OriginResponse)).Pending);
                var responsePatch = new BreakpointPatch(Response: new(
                    StatusCode: 201,
                    Reason: "Edited",
                    Headers: new([], [new(
                        "X-Response-Edited",
                        System.Collections.Immutable.ImmutableArray.Create("yes"))]),
                    Body: new(
                        "edited-response"u8.ToArray(),
                        BreakpointBodyRepresentation.Identity,
                        "text/plain")));

                OperationResult<BreakpointEditDecisionResult> responseEdit =
                    await new BreakpointEditDecisionOperation().ExecuteAsync(
                        new(
                            target,
                            Identity(target, responsePause),
                            responsePatch,
                            BreakpointEditConsent.None,
                            BreakpointEditActor.Desktop),
                        OperationContext.None,
                        CancellationToken.None);

                Assert.True(responseEdit.Succeeded);
                Assert.Equal("PUT", responseEdit.Value.Original.Request.Method);
                Assert.Equal("POST", responseEdit.Value.Evidence.Original.Request.Method);
                using HttpResponseMessage response = await sending.WaitAsync(Wait);
                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
                Assert.Equal("Edited", response.ReasonPhrase);
                Assert.Equal("edited-response", await response.Content.ReadAsStringAsync());
                LoopbackRequest observed = Assert.Single(origin.Requests);
                Assert.Equal("PUT", observed.Method);
                Assert.Equal("/double-edited-request", observed.Target);
                Assert.Equal("edited-request", Encoding.UTF8.GetString(observed.Body));
                await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
                IDataRecord row = capture.RowFor(rowKey);
                Assert.Equal("POST", row.Str(BreakpointEditEvidenceFields.OriginalRequestMethod));
                Assert.Equal("PUT", row.Str(BreakpointEditEvidenceFields.EffectiveRequestMethod));
                Assert.Equal(
                    originalUrl,
                    row.Str(BreakpointEditEvidenceFields.OriginalRequestTarget));
                Assert.Equal(
                    editedUrl,
                    row.Str(BreakpointEditEvidenceFields.EffectiveRequestTarget));
                Assert.DoesNotContain(
                    "X-Request-Edited",
                    row.Str(BreakpointEditEvidenceFields.OriginalRequestHeaders),
                    StringComparison.Ordinal);
                Assert.Contains(
                    "X-Request-Edited: yes",
                    row.Str(BreakpointEditEvidenceFields.EffectiveRequestHeaders),
                    StringComparison.Ordinal);
                Assert.Equal(
                    Convert.ToBase64String("original-request"u8),
                    row.Str(BreakpointEditEvidenceFields.OriginalRequestBody));
                Assert.Equal(
                    Convert.ToBase64String("edited-request"u8),
                    row.Str(BreakpointEditEvidenceFields.EffectiveRequestBody));
                Assert.Equal("200", row.Str(BreakpointEditEvidenceFields.OriginalResponseStatus));
                Assert.Equal("201", row.Str(BreakpointEditEvidenceFields.EffectiveResponseStatus));
                Assert.Equal(
                    "Original",
                    row.Str(BreakpointEditEvidenceFields.OriginalResponseReason));
                Assert.Equal(
                    "Edited",
                    row.Str(BreakpointEditEvidenceFields.EffectiveResponseReason));
                Assert.Contains(
                    "X-Origin: yes",
                    row.Str(BreakpointEditEvidenceFields.OriginalResponseHeaders),
                    StringComparison.Ordinal);
                Assert.Contains(
                    "X-Response-Edited: yes",
                    row.Str(BreakpointEditEvidenceFields.EffectiveResponseHeaders),
                    StringComparison.Ordinal);
                Assert.Equal(
                    Convert.ToBase64String("original-response"u8),
                    row.Str(BreakpointEditEvidenceFields.OriginalResponseBody));
                Assert.Equal(
                    Convert.ToBase64String("edited-response"u8),
                    row.Str(BreakpointEditEvidenceFields.EffectiveResponseBody));
                Assert.Equal(
                    ResponseIntervention.BreakpointEdited,
                    WebProxyCaptureSchema.ReadResponseIntervention(row));
                Assert.Equal("OriginResponse", row.Str(BreakpointEditEvidenceFields.Stage));
            }
            finally
            {
                await StopAndObserveAsync(capture, sending);
            }
        }

        [Fact]
        public async Task RequestEditThenAutoResponderMockKeepsTheMockIntervention()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync();
            string url = origin.Url("/edit-before-mock");
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            capture.Controller.ApplyBreakpointConfiguration(new(
                true,
                true,
                null,
                Plan(url, "POST", BreakpointCheckpointFlags.Request)));
            var rule = new AutoResponderRule(url, "POST", 201, "", "mocked", 0);
            capture.Controller.AutoResponder.Add(rule);
            await capture.StartBreakpointProxyAsync();
            using HttpClient client = capture.CreateClient();
            Task<HttpResponseMessage> sending =
                client.PostAsync(url, new ByteArrayContent(Array.Empty<byte>()));
            try
            {
                BreakpointPause pause = Assert.Single((await ViewAsync(
                    capture.Controller,
                    current => current.Pending.Count == 1)).Pending);
                BreakpointEditTarget target = capture.EditTarget;
                var patch = new BreakpointPatch(Request: new(
                    Headers: new([], [new(
                        "X-Edited",
                        System.Collections.Immutable.ImmutableArray.Create("yes"))])));

                OperationResult<BreakpointEditDecisionResult> edited =
                    await new BreakpointEditDecisionOperation().ExecuteAsync(
                        new(
                            target,
                            Identity(target, pause),
                            patch,
                            BreakpointEditConsent.None,
                            BreakpointEditActor.Desktop),
                        OperationContext.None,
                        CancellationToken.None);

                Assert.True(edited.Succeeded);
                using HttpResponseMessage response = await sending.WaitAsync(Wait);
                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
                Assert.Equal("mocked", await response.Content.ReadAsStringAsync());
                await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
                IDataRecord row = capture.RowFor(pause.Row);
                Assert.Equal(
                    ResponseIntervention.ForAutoResponder(rule.Id),
                    WebProxyCaptureSchema.ReadResponseIntervention(row));
                Assert.Equal("Request", row.Str(BreakpointEditEvidenceFields.Stage));
                Assert.Empty(origin.Requests);
            }
            finally
            {
                await StopAndObserveAsync(capture, sending);
            }
        }

        [Fact]
        public async Task RequestEditThenChainedResponseAbortKeepsTheAbortIntervention()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync();
            string url = origin.Url("/edit-before-response-abort");
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            capture.Controller.ApplyBreakpointConfiguration(new(
                true,
                true,
                null,
                Plan(
                    url,
                    "GET",
                    BreakpointCheckpointFlags.Request |
                        BreakpointCheckpointFlags.ForwardedResponse)));
            await capture.StartBreakpointProxyAsync();
            using HttpClient client = capture.CreateClient();
            Task<HttpResponseMessage> sending = client.GetAsync(url);
            try
            {
                BreakpointPause requestPause = Assert.Single((await ViewAsync(
                    capture.Controller,
                    current => current.Pending.Count == 1 &&
                        current.Pending[0].Stage == BreakpointStage.Request)).Pending);
                BreakpointEditTarget target = capture.EditTarget;
                var patch = new BreakpointPatch(Request: new(
                    Headers: new([], [new(
                        "X-Edited",
                        System.Collections.Immutable.ImmutableArray.Create("yes"))])));

                OperationResult<BreakpointEditDecisionResult> edited =
                    await new BreakpointEditDecisionOperation().ExecuteAsync(
                        new(
                            target,
                            Identity(target, requestPause),
                            patch,
                            BreakpointEditConsent.None,
                            BreakpointEditActor.Desktop),
                        OperationContext.None,
                        CancellationToken.None);
                Assert.True(edited.Succeeded);
                Assert.Equal(
                    BreakpointWaitStatus.Resumed,
                    await requestPause.Ended.WaitAsync(Wait));

                BreakpointPause responsePause = Assert.Single((await ViewAsync(
                    capture.Controller,
                    current => current.Pending.Count == 1 &&
                        current.Pending[0].Stage == BreakpointStage.OriginResponse)).Pending);
                Assert.Equal(
                    BreakpointDecisionStatus.Accepted,
                    capture.Controller.Breakpoints.Operator.TryDecide(
                        capture.Controller.Breakpoints.Operator.Generation,
                        responsePause.Id,
                        resume: false));
                Assert.Equal(
                    BreakpointWaitStatus.Aborted,
                    await responsePause.Ended.WaitAsync(Wait));
                using HttpResponseMessage response = await sending.WaitAsync(Wait);
                Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
                await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
                IDataRecord row = capture.RowFor(requestPause.Row);
                Assert.Equal(
                    new ResponseIntervention(ResponseInterventionKind.BreakpointAborted),
                    WebProxyCaptureSchema.ReadResponseIntervention(row));
                Assert.Equal("Request", row.Str(BreakpointEditEvidenceFields.Stage));
                Assert.Single(origin.Requests);
            }
            finally
            {
                await StopAndObserveAsync(capture, sending);
            }
        }

        [Fact]
        public async Task RefusedEditLeavesTheStableSessionRowAndPauseUnchanged()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync();
            string url = origin.Url("/refused-edit");
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            capture.Controller.ApplyBreakpointConfiguration(new(
                true,
                true,
                null,
                Plan(url, "POST", BreakpointCheckpointFlags.Request)));
            await capture.StartBreakpointProxyAsync();
            using HttpClient client = capture.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new ByteArrayContent("original"u8.ToArray()),
            };
            request.Headers.Add("X-Original", "yes");
            Task<HttpResponseMessage> sending = client.SendAsync(request);
            try
            {
                BreakpointPause pause = Assert.Single((await ViewAsync(
                    capture.Controller,
                    current => current.Pending.Count == 1)).Pending);
                IDataRecord before = capture.RowFor(pause.Row);
                string[] originalColumns = MainColumns(before);
                BreakpointEditTarget target = capture.EditTarget;

                OperationResult<BreakpointEditDecisionResult> result =
                    await new BreakpointEditDecisionOperation().ExecuteAsync(
                        new(
                            target,
                            Identity(target, pause),
                            new BreakpointPatch(Request: new(
                                Headers: new([], [new(
                                    "Host",
                                    System.Collections.Immutable.ImmutableArray.Create("other.test"))]))),
                            BreakpointEditConsent.None,
                            BreakpointEditActor.Desktop),
                        OperationContext.None,
                        CancellationToken.None);

                Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
                Assert.Equal(BreakpointEditDecisionStatus.HeaderRefused, result.Value.Status);
                Assert.False(pause.Ended.IsCompleted);
                Assert.False(sending.IsCompleted);
                Assert.Equal(originalColumns, MainColumns(capture.RowFor(pause.Row)));
                Assert.Empty(origin.Requests);
            }
            finally
            {
                await StopAndObserveAsync(capture, sending);
            }
        }

        [Fact]
        public async Task Http11ForwardedResponseEditChangesClientAndRecordsBothVersions()
        {
            await using var origin = new LoopbackHttpServer(
                _ => new LoopbackResponse(Body: "original"u8.ToArray(), Chunked: true));
            string url = origin.Origin + "/edit-response";
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            BreakpointPlan plan = Plan(url, "GET", BreakpointCheckpointFlags.ForwardedResponse);
            capture.Controller.ApplyBreakpointConfiguration(new(true, true, null, plan));
            await capture.EnableResponseScriptAsync(
                "if (Params.Request.Method != \"CONNECT\") { " +
                "Params.Response.Headers.Add(\"X-Script-Run\", \"one\"); }");
            await capture.StartBreakpointProxyAsync();
            using HttpClient client = capture.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, url)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Task<HttpResponseMessage> sending = client.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead);
            try
            {
                BreakpointOperatorView view = await ViewAsync(
                    capture.Controller,
                    current => current.Pending.Count == 1 &&
                        current.Pending[0].Stage == BreakpointStage.OriginResponse);
                BreakpointPause pause = Assert.Single(view.Pending);
                CaptureRowKey rowKey = pause.Row;
                BreakpointEditTarget target = capture.EditTarget;
                BreakpointPauseIdentity identity = Identity(target, pause);
                var patch = new BreakpointPatch(Response: new(
                    StatusCode: 201,
                    Reason: "Edited",
                    Headers: new([], [new(
                        "X-Edited",
                        System.Collections.Immutable.ImmutableArray.Create("yes"))]),
                    Trailers: new([], [new(
                        "X-Finished",
                        System.Collections.Immutable.ImmutableArray.Create("yes"))]),
                    Body: new(
                        "changed"u8.ToArray(),
                        BreakpointBodyRepresentation.Identity,
                        "text/plain")));

                OperationResult<BreakpointEditDecisionResult> edited =
                    await new BreakpointEditDecisionOperation().ExecuteAsync(
                        new(target, identity, patch, BreakpointEditConsent.None, BreakpointEditActor.Desktop),
                        OperationContext.None,
                        CancellationToken.None);

                Assert.True(edited.Succeeded);
                Assert.Equal(BreakpointWaitStatus.Resumed, await pause.Ended.WaitAsync(Wait));
                using HttpResponseMessage response = await sending.WaitAsync(Wait);
                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
                Assert.Equal("Edited", response.ReasonPhrase);
                Assert.Equal("one", Assert.Single(response.Headers.GetValues("X-Script-Run")));
                Assert.Equal("yes", Assert.Single(response.Headers.GetValues("X-Edited")));
                Assert.True(response.Headers.TransferEncodingChunked == true);
                Assert.Null(response.Content.Headers.ContentLength);
                Assert.Equal("changed", await response.Content.ReadAsStringAsync());
                Assert.Equal("yes", Assert.Single(response.TrailingHeaders.GetValues("X-Finished")));
                await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
                IDataRecord row = capture.RowFor(rowKey);
                Assert.Equal("201", row.Str(WebServiceCaptureMethod.FieldKey_RequestStatus));
                Assert.Contains(
                    "201 Edited",
                    row.Str(WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders),
                    StringComparison.Ordinal);
                Assert.Contains(
                    "X-Edited: yes",
                    row.Str(WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders),
                    StringComparison.Ordinal);
                Assert.Contains(
                    "X-Finished: yes",
                    row.Str(WebProxyCaptureSchema.ResponseTrailers),
                    StringComparison.Ordinal);
                Assert.Equal(
                    Convert.ToBase64String("changed"u8),
                    row.Str(WebServiceCaptureMethod.FieldKey_ResponseBody));
                Assert.Equal(
                    Convert.ToBase64String("original"u8),
                    row.Str(BreakpointEditEvidenceFields.OriginalResponseBody));
                Assert.Equal(
                    Convert.ToBase64String("changed"u8),
                    row.Str(BreakpointEditEvidenceFields.EffectiveResponseBody));
                Assert.Equal("200", row.Str(BreakpointEditEvidenceFields.OriginalResponseStatus));
                Assert.Equal("201", row.Str(BreakpointEditEvidenceFields.EffectiveResponseStatus));
                Assert.Equal("OK", row.Str(BreakpointEditEvidenceFields.OriginalResponseReason));
                Assert.Equal("Edited", row.Str(BreakpointEditEvidenceFields.EffectiveResponseReason));
                Assert.Contains(
                    "X-Edited: yes",
                    row.Str(BreakpointEditEvidenceFields.EffectiveResponseHeaders),
                    StringComparison.Ordinal);
                Assert.Contains(
                    "X-Finished: yes",
                    row.Str(BreakpointEditEvidenceFields.EffectiveResponseTrailers),
                    StringComparison.Ordinal);
                Assert.Equal("direct", row.Str(BreakpointEditEvidenceFields.Provenance));
                Assert.Equal("OriginResponse", row.Str(BreakpointEditEvidenceFields.Stage));
                Assert.Equal(
                    ResponseIntervention.BreakpointEdited,
                    WebProxyCaptureSchema.ReadResponseIntervention(row));
            }
            finally
            {
                await StopAndObserveAsync(capture, sending);
            }
        }

        [Fact]
        public async Task FailedResponseEditWriteDoesNotPromoteInterventionOrEvidence()
        {
            await using var origin = new LoopbackHttpServer(
                _ => LoopbackResponse.Ok("original"));
            string url = origin.Origin + "/failed-edit-write";
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            capture.Controller.ApplyBreakpointConfiguration(new(
                true,
                true,
                null,
                Plan(url, "GET", BreakpointCheckpointFlags.ForwardedResponse)));
            await capture.StartBreakpointProxyAsync();
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, capture.Port);
            using NetworkStream stream = client.GetStream();
            var targetUri = new Uri(url);
            byte[] request = Encoding.ASCII.GetBytes(
                $"GET {url} HTTP/1.1\r\n" +
                $"Host: {targetUri.Authority}\r\n" +
                "Connection: close\r\n\r\n");
            await stream.WriteAsync(request);
            await stream.FlushAsync();
            int writeStarted = 0;
            capture.Proxy.BufferedResponseWriteStarting = () =>
            {
                if (System.Threading.Interlocked.Exchange(ref writeStarted, 1) != 0)
                {
                    return;
                }
                client.Client.LingerState = new LingerOption(true, 0);
                client.Close();
                throw new System.IO.IOException(
                    "Synthetic client abort before the response write.");
            };
            try
            {
                BreakpointPause pause = Assert.Single((await ViewAsync(
                    capture.Controller,
                    current => current.Pending.Count == 1 &&
                        current.Pending[0].Stage == BreakpointStage.OriginResponse)).Pending);
                BreakpointEditTarget target = capture.EditTarget;

                OperationResult<BreakpointEditDecisionResult> edited =
                    await new BreakpointEditDecisionOperation().ExecuteAsync(
                        new(
                            target,
                            Identity(target, pause),
                            new BreakpointPatch(Response: new(
                                StatusCode: 201,
                                Body: new(
                                    "changed"u8.ToArray(),
                                    BreakpointBodyRepresentation.Identity,
                                    "text/plain"))),
                            BreakpointEditConsent.None,
                            BreakpointEditActor.Desktop),
                        OperationContext.None,
                        CancellationToken.None);

                Assert.True(edited.Succeeded);
                Assert.Equal(
                    BreakpointWaitStatus.Resumed,
                    await pause.Ended.WaitAsync(Wait));
                await GateCapture.UntilAsync(
                    () => System.Threading.Volatile.Read(ref writeStarted) != 0);
                await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
                IDataRecord row = capture.RowFor(pause.Row);
                Assert.NotEqual(
                    ResponseIntervention.BreakpointEdited,
                    WebProxyCaptureSchema.ReadResponseIntervention(row));
                Assert.True(string.IsNullOrEmpty(
                    row.Str(BreakpointEditEvidenceFields.Stage)));
                Assert.True(string.IsNullOrEmpty(
                    row.Str(BreakpointEditEvidenceFields.OriginalResponseBody)));
                Assert.True(string.IsNullOrEmpty(
                    row.Str(BreakpointEditEvidenceFields.EffectiveResponseBody)));
                Assert.Single(origin.Requests);
            }
            finally
            {
                capture.Proxy.BufferedResponseWriteStarting = null;
                client.Dispose();
                if (capture.Controller.IsRunning)
                {
                    await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
                }
            }
        }

        [Fact]
        public async Task HttpsHttp11ReasonPhraseEditReachesTheClient()
        {
            using X509Certificate2 originCertificate = ProxyTestHarness.CreateCertificate();
            await using var origin = new LoopbackHttpServer(
                _ => LoopbackResponse.Ok("original"),
                new LoopbackTls(originCertificate));
            string url = origin.Origin + "/https-http11-reason";
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            capture.Controller.ApplyBreakpointConfiguration(new(
                true,
                true,
                null,
                Plan(url, "GET", BreakpointCheckpointFlags.ForwardedResponse)));
            await capture.StartBreakpointProxyAsync();
            using HttpClient client = capture.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, url)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Task<HttpResponseMessage> sending = client.SendAsync(request);
            try
            {
                BreakpointPause pause = Assert.Single((await ViewAsync(
                    capture.Controller,
                    current => current.Pending.Count == 1 &&
                        current.Pending[0].Stage == BreakpointStage.OriginResponse)).Pending);
                BreakpointEditTarget target = capture.EditTarget;

                OperationResult<BreakpointEditDecisionResult> result =
                    await new BreakpointEditDecisionOperation().ExecuteAsync(
                        new(
                            target,
                            Identity(target, pause),
                            new BreakpointPatch(Response: new(Reason: "Edited")),
                            BreakpointEditConsent.None,
                            BreakpointEditActor.Desktop),
                        OperationContext.None,
                        CancellationToken.None);

                Assert.True(result.Succeeded);
                using HttpResponseMessage response = await sending.WaitAsync(Wait);
                Assert.Equal(HttpVersion.Version11, response.Version);
                Assert.Equal("Edited", response.ReasonPhrase);
                Assert.Equal("original", await response.Content.ReadAsStringAsync());
            }
            finally
            {
                await StopAndObserveAsync(capture, sending);
            }
        }

        [Fact]
        public async Task Http2ReasonPhraseEditIsProhibitedAndLeavesThePausePending()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync(
                context => context.Response.Body.WriteAsync("original"u8.ToArray()).AsTask(),
                useTls: true);
            string url = origin.Url("/http2-reason");
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            capture.Controller.ApplyBreakpointConfiguration(new(
                true,
                true,
                null,
                Plan(url, "GET", BreakpointCheckpointFlags.ForwardedResponse)));
            await capture.StartBreakpointProxyAsync();
            using HttpClient client = capture.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, url)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Task<HttpResponseMessage> sending = client.SendAsync(request);
            try
            {
                BreakpointPause pause = Assert.Single((await ViewAsync(
                    capture.Controller,
                    current => current.Pending.Count == 1 &&
                        current.Pending[0].Stage == BreakpointStage.OriginResponse)).Pending);
                BreakpointEditTarget target = capture.EditTarget;

                OperationResult<BreakpointEditDecisionResult> result =
                    await new BreakpointEditDecisionOperation().ExecuteAsync(
                        new(
                            target,
                            Identity(target, pause),
                            new BreakpointPatch(Response: new(
                                StatusCode: 201,
                                Reason: "Edited",
                                Headers: new([], [new(
                                    "X-Edited",
                                    System.Collections.Immutable.ImmutableArray.Create("yes"))]),
                                Body: new(
                                    "changed"u8.ToArray(),
                                    BreakpointBodyRepresentation.Identity,
                                    "text/plain"))),
                            BreakpointEditConsent.None,
                            BreakpointEditActor.Desktop),
                        OperationContext.None,
                        CancellationToken.None);

                Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
                Assert.Equal(BreakpointEditDecisionStatus.Prohibited, result.Value.Status);
                Assert.False(pause.Ended.IsCompleted);
                Assert.False(sending.IsCompleted);
                Assert.Single(origin.Requests);
            }
            finally
            {
                await StopAndObserveAsync(capture, sending);
            }
        }

        [Fact]
        public async Task Http2ForwardedResponseStatusHeadersAndBodyRemainEligible()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync(
                context => context.Response.Body.WriteAsync("original"u8.ToArray()).AsTask(),
                useTls: true);
            string url = origin.Url("/http2-response");
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            capture.Controller.ApplyBreakpointConfiguration(new(
                true,
                true,
                null,
                Plan(url, "GET", BreakpointCheckpointFlags.ForwardedResponse)));
            await capture.StartBreakpointProxyAsync();
            using HttpClient client = capture.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Get, url)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            Task<HttpResponseMessage> sending = client.SendAsync(request);
            try
            {
                BreakpointPause pause = Assert.Single((await ViewAsync(
                    capture.Controller,
                    current => current.Pending.Count == 1 &&
                        current.Pending[0].Stage == BreakpointStage.OriginResponse)).Pending);
                BreakpointEditTarget target = capture.EditTarget;
                var patch = new BreakpointPatch(Response: new(
                    StatusCode: 201,
                    Headers: new([], [new(
                        "X-Edited",
                        System.Collections.Immutable.ImmutableArray.Create("yes"))]),
                    Body: new(
                        "changed"u8.ToArray(),
                        BreakpointBodyRepresentation.Identity,
                        "text/plain")));

                OperationResult<BreakpointEditDecisionResult> result =
                    await new BreakpointEditDecisionOperation().ExecuteAsync(
                        new(
                            target,
                            Identity(target, pause),
                            patch,
                            BreakpointEditConsent.None,
                            BreakpointEditActor.Desktop),
                        OperationContext.None,
                        CancellationToken.None);

                Assert.True(result.Succeeded);
                using HttpResponseMessage response = await sending.WaitAsync(Wait);
                Assert.Equal(HttpVersion.Version20, response.Version);
                Assert.Equal(HttpStatusCode.Created, response.StatusCode);
                Assert.Equal("yes", Assert.Single(response.Headers.GetValues("X-Edited")));
                Assert.Equal("changed", await response.Content.ReadAsStringAsync());
            }
            finally
            {
                await StopAndObserveAsync(capture, sending);
            }
        }

        [Fact]
        public async Task Http2RequestEditReachesTheOrigin()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync(useTls: true);
            string url = origin.Url("/http2-request");
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            capture.Controller.ApplyBreakpointConfiguration(new(
                true,
                true,
                null,
                Plan(url, "POST", BreakpointCheckpointFlags.Request)));
            await capture.StartBreakpointProxyAsync();
            using HttpClient client = capture.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new ByteArrayContent("original"u8.ToArray()),
            };
            Task<HttpResponseMessage> sending = client.SendAsync(request);
            try
            {
                BreakpointPause pause = Assert.Single((await ViewAsync(
                    capture.Controller,
                    current => current.Pending.Count == 1)).Pending);
                BreakpointEditTarget target = capture.EditTarget;
                var patch = new BreakpointPatch(Request: new(
                    Method: "PUT",
                    Target: origin.Url("/http2-edited"),
                    Headers: new([], [new(
                        "X-Edited",
                        System.Collections.Immutable.ImmutableArray.Create("yes"))]),
                    Body: new(
                        "changed"u8.ToArray(),
                        BreakpointBodyRepresentation.Identity,
                        "text/plain")));

                OperationResult<BreakpointEditDecisionResult> result =
                    await new BreakpointEditDecisionOperation().ExecuteAsync(
                        new(
                            target,
                            Identity(target, pause),
                            patch,
                            BreakpointEditConsent.MethodChange,
                            BreakpointEditActor.Desktop),
                        OperationContext.None,
                        CancellationToken.None);

                Assert.True(result.Succeeded);
                using HttpResponseMessage response = await sending.WaitAsync(Wait);
                Assert.Equal(HttpVersion.Version20, response.Version);
                ObservedRequest observed = Assert.Single(origin.Requests);
                Assert.Equal("PUT", observed.Method);
                Assert.Equal("/http2-edited", observed.Path);
                Assert.Equal("yes", observed.Headers["X-Edited"]);
                Assert.Equal("changed", Encoding.UTF8.GetString(observed.Body));
            }
            finally
            {
                await StopAndObserveAsync(capture, sending);
            }
        }

        [Fact]
        public async Task Http2MockEditReachesTheClient()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync(useTls: true);
            string url = origin.Url("/http2-mock");
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            capture.Controller.ApplyBreakpointConfiguration(new(
                true,
                true,
                null,
                Plan(url, "POST", BreakpointCheckpointFlags.MockResponse)));
            capture.Controller.AutoResponder.Add(new AutoResponderRule(url, "POST", 200, "", "old", 0));
            await capture.StartBreakpointProxyAsync();
            using HttpClient client = capture.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Version = HttpVersion.Version20,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                Content = new ByteArrayContent(Array.Empty<byte>()),
            };
            Task<HttpResponseMessage> sending = client.SendAsync(request);
            try
            {
                BreakpointPause pause = Assert.Single((await ViewAsync(
                    capture.Controller,
                    current => current.Pending.Count == 1 &&
                        current.Pending[0].Stage == BreakpointStage.MockResponse)).Pending);
                BreakpointEditTarget target = capture.EditTarget;
                var patch = new BreakpointPatch(Response: new(
                    StatusCode: 202,
                    Headers: new([], [new(
                        "X-Edited",
                        System.Collections.Immutable.ImmutableArray.Create("yes"))]),
                    Body: new(
                        "replacement"u8.ToArray(),
                        BreakpointBodyRepresentation.Identity,
                        "text/plain")));

                OperationResult<BreakpointEditDecisionResult> result =
                    await new BreakpointEditDecisionOperation().ExecuteAsync(
                        new(
                            target,
                            Identity(target, pause),
                            patch,
                            BreakpointEditConsent.None,
                            BreakpointEditActor.Desktop),
                        OperationContext.None,
                        CancellationToken.None);

                Assert.True(result.Succeeded);
                using HttpResponseMessage response = await sending.WaitAsync(Wait);
                Assert.Equal(HttpVersion.Version20, response.Version);
                Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
                Assert.Equal("yes", Assert.Single(response.Headers.GetValues("X-Edited")));
                Assert.Equal("replacement", await response.Content.ReadAsStringAsync());
                Assert.Empty(origin.Requests);
            }
            finally
            {
                await StopAndObserveAsync(capture, sending);
            }
        }

        [Fact]
        public async Task EditedMockResponseUsesCentralFraming()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync();
            string url = origin.Url("/edit-mock");
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            BreakpointPlan plan = Plan(url, "POST", BreakpointCheckpointFlags.MockResponse);
            capture.Controller.ApplyBreakpointConfiguration(new(true, true, null, plan));
            capture.Controller.AutoResponder.Add(new AutoResponderRule(url, "POST", 200, "", "old", 0));
            await capture.StartBreakpointProxyAsync();
            using HttpClient client = capture.CreateClient();
            Task<HttpResponseMessage> sending =
                client.PostAsync(url, new ByteArrayContent(Array.Empty<byte>()));
            try
            {
                BreakpointOperatorView view = await ViewAsync(
                    capture.Controller,
                    current => current.Pending.Count == 1 &&
                        current.Pending[0].Stage == BreakpointStage.MockResponse);
                BreakpointPause pause = Assert.Single(view.Pending);
                CaptureRowKey rowKey = pause.Row;
                BreakpointEditTarget target = capture.EditTarget;
                BreakpointPauseIdentity identity = Identity(target, pause);
                var patch = new BreakpointPatch(Response: new(
                    StatusCode: 202,
                    Reason: "Edited",
                    Headers: new([], [new(
                        "Content-Type",
                        System.Collections.Immutable.ImmutableArray.Create("text/plain"))]),
                    Body: new(
                        "replacement"u8.ToArray(),
                        BreakpointBodyRepresentation.Identity,
                        "text/plain")));

                OperationResult<BreakpointEditDecisionResult> edited =
                    await new BreakpointEditDecisionOperation().ExecuteAsync(
                        new(target, identity, patch, BreakpointEditConsent.None, BreakpointEditActor.Desktop),
                        OperationContext.None,
                        CancellationToken.None);

                Assert.True(edited.Succeeded);
                Assert.Equal(BreakpointWaitStatus.Resumed, await pause.Ended.WaitAsync(Wait));
                using HttpResponseMessage response = await sending.WaitAsync(Wait);
                Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
                Assert.Equal("Edited", response.ReasonPhrase);
                Assert.Equal("replacement", await response.Content.ReadAsStringAsync());
                Assert.Equal((long)"replacement".Length, response.Content.Headers.ContentLength);
                Assert.NotEqual(true, response.Headers.TransferEncodingChunked);
                Assert.Empty(origin.Requests);
                await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
                IDataRecord row = capture.RowFor(rowKey);
                Assert.Equal(
                    ResponseIntervention.BreakpointEdited,
                    WebProxyCaptureSchema.ReadResponseIntervention(row));
                Assert.Equal("MockResponse", row.Str(BreakpointEditEvidenceFields.Stage));
                Assert.Equal(
                    Convert.ToBase64String("old"u8),
                    row.Str(BreakpointEditEvidenceFields.OriginalResponseBody));
                Assert.Equal(
                    Convert.ToBase64String("replacement"u8),
                    row.Str(BreakpointEditEvidenceFields.EffectiveResponseBody));
            }
            finally
            {
                await StopAndObserveAsync(capture, sending);
            }
        }

        [Fact]
        public async Task EditedHeadMockKeepsRepresentationLengthWithoutBody()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync();
            string url = origin.Url("/edit-head-mock");
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            capture.Controller.ApplyBreakpointConfiguration(new(
                true,
                true,
                null,
                Plan(url, "HEAD", BreakpointCheckpointFlags.MockResponse)));
            capture.Controller.AutoResponder.Add(new AutoResponderRule(url, "HEAD", 200, "", "hello", 0));
            await capture.StartBreakpointProxyAsync();
            using HttpClient client = capture.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Head, url);
            Task<HttpResponseMessage> sending = client.SendAsync(request);
            try
            {
                BreakpointPause pause = Assert.Single((await ViewAsync(
                    capture.Controller,
                    current => current.Pending.Count == 1 &&
                        current.Pending[0].Stage == BreakpointStage.MockResponse)).Pending);
                BreakpointEditTarget target = capture.EditTarget;
                OperationResult<BreakpointEditDecisionResult> edited =
                    await new BreakpointEditDecisionOperation().ExecuteAsync(
                        new(
                            target,
                            Identity(target, pause),
                            new(Response: new(Headers: new([], [new(
                                "X-Edited",
                                System.Collections.Immutable.ImmutableArray.Create("yes"))]))),
                            BreakpointEditConsent.None,
                            BreakpointEditActor.Desktop),
                        OperationContext.None,
                        CancellationToken.None);

                Assert.True(edited.Succeeded);
                using HttpResponseMessage response = await sending.WaitAsync(Wait);
                Assert.Equal(5, response.Content.Headers.ContentLength);
                Assert.Equal("yes", Assert.Single(response.Headers.GetValues("X-Edited")));
                Assert.Empty(await response.Content.ReadAsByteArrayAsync());
                Assert.Empty(origin.Requests);
            }
            finally
            {
                await StopAndObserveAsync(capture, sending);
            }
        }

        [Fact]
        public async Task RestartedProxyRunRejectsPreviousPauseIdentity()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync();
            string url = origin.Url("/stale-run");
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            capture.Controller.ApplyBreakpointConfiguration(new(
                true,
                true,
                null,
                Plan(url, "GET", BreakpointCheckpointFlags.Request)));
            using HttpClient client = capture.CreateClient();

            await capture.StartBreakpointProxyAsync();
            Task<HttpResponseMessage> firstSend = client.GetAsync(url);
            BreakpointOperator firstRun = capture.Controller.Breakpoints.Operator;
            BreakpointOperatorView firstView = await ViewAsync(
                capture.Controller,
                current => current.Pending.Count == 1);
            BreakpointPause oldPause = Assert.Single(firstView.Pending);
            Assert.Equal(capture.Proxy.RunId, firstRun.RunId);
            BreakpointEditTarget firstTarget = capture.EditTarget;
            Guid firstRunId = firstRun.RunId;
            Assert.False(oldPause.Ended.IsCompleted);
            await StopAndObserveAsync(capture, firstSend);

            await capture.StartBreakpointProxyAsync();
            Task<HttpResponseMessage> secondSend = client.GetAsync(url);
            try
            {
                BreakpointOperator currentRun = capture.Controller.Breakpoints.Operator;
                BreakpointPause currentPause = Assert.Single((await ViewAsync(
                    capture.Controller,
                    current => current.Pending.Count == 1)).Pending);
                BreakpointEditTarget currentTarget = capture.EditTarget;
                Assert.Equal(capture.Proxy.RunId, currentRun.RunId);
                Assert.Equal(firstTarget.CaptureId, currentTarget.CaptureId);
                Assert.True(currentTarget.CaptureEpoch > firstTarget.CaptureEpoch);
                var staleRunIdentity = new BreakpointPauseIdentity(
                    currentTarget.CaptureId,
                    currentTarget.CaptureEpoch,
                    firstRunId,
                    currentRun.Generation,
                    currentPause.Id,
                    currentPause.Revision);
                var patch = new BreakpointPatch(Request: new(Body: new(
                    "changed"u8.ToArray(),
                    BreakpointBodyRepresentation.Identity,
                    "text/plain")));

                OperationResult<BreakpointEditDecisionResult> result =
                    await new BreakpointEditDecisionOperation().ExecuteAsync(
                        new(
                            currentTarget,
                            staleRunIdentity,
                            patch,
                            BreakpointEditConsent.None,
                            BreakpointEditActor.Desktop),
                        OperationContext.None,
                        CancellationToken.None);

                Assert.Equal(OperationOutcome.Conflict, result.Outcome);
                Assert.Equal(BreakpointEditDecisionStatus.StaleIdentity, result.Value.Status);
                Assert.NotEqual(firstRun.Generation, currentRun.Generation);
                Assert.NotEqual(firstRunId, currentRun.RunId);
                Assert.False(currentPause.Ended.IsCompleted);
            }
            finally
            {
                await StopAndObserveAsync(capture, secondSend);
            }
        }

        [Theory]
        [InlineData("stop")]
        [InlineData("revoke")]
        public async Task RunEndOrRevocationWinsHeldEdit(string ending)
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync();
            string url = origin.Url("/held-edit");
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            capture.Controller.ApplyBreakpointConfiguration(new(
                true,
                true,
                null,
                Plan(url, "POST", BreakpointCheckpointFlags.Request)));
            await capture.StartBreakpointProxyAsync();
            using HttpClient client = capture.CreateClient();
            Task<HttpResponseMessage> sending =
                client.PostAsync(url, new ByteArrayContent("original"u8.ToArray()));
            using var reached = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            BreakpointOperator run = capture.Controller.Breakpoints.Operator;
            BreakpointOperatorView view = await ViewAsync(
                capture.Controller,
                current => current.Pending.Count == 1);
            BreakpointPause pause = Assert.Single(view.Pending);
            BreakpointEditTarget target = capture.EditTarget;
            BreakpointPauseIdentity identity = Identity(target, pause);
            var operation = new BreakpointEditDecisionOperation
            {
                BeforeCommit = phase =>
                {
                    Assert.Equal(BreakpointEditCommitPhase.ValidatedBeforeCoordinatorLock, phase);
                    reached.Set();
                    if (!release.Wait(Wait))
                    {
                        throw new TimeoutException();
                    }
                },
            };
            Task<OperationResult<BreakpointEditDecisionResult>> editing = Task.Run(() =>
                operation.ExecuteAsync(
                    new(
                        target,
                        identity,
                        new BreakpointPatch(Request: new(Body: new(
                            "changed"u8.ToArray(),
                            BreakpointBodyRepresentation.Identity,
                            "text/plain"))),
                        BreakpointEditConsent.None,
                        BreakpointEditActor.Desktop),
                    OperationContext.None,
                    CancellationToken.None));
            Assert.True(reached.Wait(Wait));
            try
            {
                if (ending == "stop")
                {
                    await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
                }
                else
                {
                    capture.Controller.LoseBreakpointView(
                        run.Generation,
                        new InvalidOperationException("Synthetic view loss."));
                    Assert.Equal(BreakpointWaitStatus.Revoked, await pause.Ended.WaitAsync(Wait));
                }
                release.Set();
                OperationResult<BreakpointEditDecisionResult> result =
                    await editing.WaitAsync(Wait);

                Assert.Equal(OperationOutcome.PrerequisiteMissing, result.Outcome);
                Assert.Equal(BreakpointEditDecisionStatus.RunEnded, result.Value.Status);
                Assert.Equal("original", Encoding.UTF8.GetString(
                    result.Value.Original.Request.Body.AsSpan()));
            }
            finally
            {
                release.Set();
                await StopAndObserveAsync(capture, sending);
            }
        }

        [Theory]
        [InlineData("127.0.0.1")]
        [InlineData("localhost")]
        [InlineData("[::1]")]
        [InlineData("0.0.0.0")]
        [InlineData("[::]")]
        public async Task EditedTargetRefusesEveryOwnListenerAlias(string alias)
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync();
            string url = origin.Url("/listener-alias");
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            capture.Controller.ApplyBreakpointConfiguration(new(
                true,
                true,
                null,
                Plan(url, "GET", BreakpointCheckpointFlags.Request)));
            await capture.StartBreakpointProxyAsync();
            using HttpClient client = capture.CreateClient();
            Task<HttpResponseMessage> sending = client.GetAsync(url);
            try
            {
                BreakpointPause pause = Assert.Single((await ViewAsync(
                    capture.Controller,
                    current => current.Pending.Count == 1)).Pending);
                BreakpointEditTarget target = capture.EditTarget;
                BreakpointPauseIdentity identity = Identity(target, pause);
                string changed = $"http://{alias}:{capture.Port}/loop";

                OperationResult<BreakpointEditDecisionResult> result =
                    await new BreakpointEditDecisionOperation().ExecuteAsync(
                        new(
                            target,
                            identity,
                            new BreakpointPatch(Request: new(Target: changed)),
                            BreakpointEditConsent.OriginChange,
                            BreakpointEditActor.Desktop),
                        OperationContext.None,
                        CancellationToken.None);

                Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
                Assert.Equal(BreakpointEditDecisionStatus.TargetRefused, result.Value.Status);
                Assert.False(sending.IsCompleted);
            }
            finally
            {
                await StopAndObserveAsync(capture, sending);
            }
        }

        [Fact]
        public async Task EditedTargetRemainsInsideThePlansLoopbackOnlyScope()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync();
            string url = origin.Url("/loopback-scope");
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            capture.Controller.ApplyBreakpointConfiguration(new(
                true,
                true,
                null,
                Plan(url, "GET", BreakpointCheckpointFlags.Request)));
            await capture.StartBreakpointProxyAsync();
            using HttpClient client = capture.CreateClient();
            Task<HttpResponseMessage> sending = client.GetAsync(url);
            try
            {
                BreakpointPause pause = Assert.Single((await ViewAsync(
                    capture.Controller,
                    current => current.Pending.Count == 1)).Pending);
                BreakpointEditTarget target = capture.EditTarget;

                OperationResult<BreakpointEditDecisionResult> result =
                    await new BreakpointEditDecisionOperation().ExecuteAsync(
                        new(
                            target,
                            Identity(target, pause),
                            new BreakpointPatch(Request: new(
                                Target: "http://outside.example/changed")),
                            BreakpointEditConsent.OriginChange,
                            BreakpointEditActor.Desktop),
                        OperationContext.None,
                        CancellationToken.None);

                Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
                Assert.Equal(BreakpointEditDecisionStatus.TargetRefused, result.Value.Status);
                Assert.False(pause.Ended.IsCompleted);
                Assert.Empty(origin.Requests);
            }
            finally
            {
                await StopAndObserveAsync(capture, sending);
            }
        }

        [Fact]
        public async Task EditedTargetRevalidatesBlockRouting()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync();
            string url = origin.Url("/route-edit");
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            Assert.True(capture.Controller.BlockList.Add("127.0.0.1/changed*"));
            capture.Controller.ApplyBreakpointConfiguration(new(
                true,
                true,
                null,
                Plan(url, "GET", BreakpointCheckpointFlags.Request)));
            await capture.StartBreakpointProxyAsync();
            using HttpClient client = capture.CreateClient();
            Task<HttpResponseMessage> sending = client.GetAsync(url);
            try
            {
                BreakpointPause pause = Assert.Single((await ViewAsync(
                    capture.Controller,
                    current => current.Pending.Count == 1)).Pending);
                BreakpointEditTarget target = capture.EditTarget;
                BreakpointPauseIdentity identity = Identity(target, pause);

                OperationResult<BreakpointEditDecisionResult> result =
                    await new BreakpointEditDecisionOperation().ExecuteAsync(
                        new(
                            target,
                            identity,
                            new BreakpointPatch(Request: new(Target: origin.Url("/changed"))),
                            BreakpointEditConsent.None,
                            BreakpointEditActor.Desktop),
                        OperationContext.None,
                        CancellationToken.None);

                Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
                Assert.Equal(BreakpointEditDecisionStatus.TargetRefused, result.Value.Status);
                Assert.False(sending.IsCompleted);
                Assert.Empty(origin.Requests);
            }
            finally
            {
                await StopAndObserveAsync(capture, sending);
            }
        }

        [Fact]
        public async Task EditedTargetRevalidatesBypassRouting()
        {
            await using LoopbackOrigin origin = await LoopbackOrigin.StartAsync(useTls: true);
            string url = origin.Url("/bypass-edit");
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            Assert.True(capture.Controller.BypassList.Add("localhost"));
            capture.Controller.ApplyBreakpointConfiguration(new(
                true,
                true,
                null,
                Plan(url, "GET", BreakpointCheckpointFlags.Request)));
            await capture.StartBreakpointProxyAsync();
            using HttpClient client = capture.CreateClient();
            Task<HttpResponseMessage> sending = client.GetAsync(url);
            try
            {
                BreakpointPause pause = Assert.Single((await ViewAsync(
                    capture.Controller,
                    current => current.Pending.Count == 1)).Pending);
                BreakpointEditTarget target = capture.EditTarget;
                string changed = $"https://localhost:{origin.Port}/changed";

                OperationResult<BreakpointEditDecisionResult> result =
                    await new BreakpointEditDecisionOperation().ExecuteAsync(
                        new(
                            target,
                            Identity(target, pause),
                            new BreakpointPatch(Request: new(Target: changed)),
                            BreakpointEditConsent.OriginChange,
                            BreakpointEditActor.Desktop),
                        OperationContext.None,
                        CancellationToken.None);

                Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
                Assert.Equal(BreakpointEditDecisionStatus.TargetRefused, result.Value.Status);
                Assert.False(pause.Ended.IsCompleted);
                Assert.Empty(origin.Requests);
            }
            finally
            {
                await StopAndObserveAsync(capture, sending);
            }
        }

        [Fact]
        public async Task GatewayAnyHttpOriginEditKeepsUpstreamEgress()
        {
            const string original = "http://origin.invalid/edit";
            const string changed = "http://changed.invalid/edited";
            await using var gateway = new LoopbackProxy(_ =>
                new ProxyAnswer.Respond(new(Status: 200, Reason: "OK", Body: "gateway"u8.ToArray())));
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using LiveProxyCapture capture = LiveProxyCapture.Create(certificate);
            Assert.True(UpstreamGatewayConfiguration.TryCreate(
                gateway.Url,
                GatewayAuthenticationKind.None,
                null,
                UpstreamGatewayConfiguration.DefaultConnectTimeoutSeconds,
                out UpstreamGatewayConfiguration upstream,
                out _));
            capture.Controller.SetGatewayConfiguration(upstream);
            capture.Controller.ApplyBreakpointConfiguration(new(
                true,
                true,
                null,
                Plan(
                    original,
                    "POST",
                    BreakpointCheckpointFlags.Request,
                    BreakpointTargetScope.AnyHttpOrigin)));
            await capture.StartBreakpointProxyAsync();
            using HttpClient client = capture.CreateClient();
            Task<HttpResponseMessage> sending =
                client.PostAsync(original, new ByteArrayContent("original"u8.ToArray()));
            try
            {
                BreakpointPause pause = Assert.Single((await ViewAsync(
                    capture.Controller,
                    current => current.Pending.Count == 1)).Pending);
                BreakpointEditTarget target = capture.EditTarget;
                BreakpointPauseIdentity identity = Identity(target, pause);

                OperationResult<BreakpointEditDecisionResult> result =
                    await new BreakpointEditDecisionOperation().ExecuteAsync(
                        new(
                            target,
                            identity,
                            new BreakpointPatch(Request: new(Target: changed)),
                            BreakpointEditConsent.OriginChange,
                            BreakpointEditActor.Desktop),
                        OperationContext.None,
                        CancellationToken.None);

                Assert.True(result.Succeeded);
                using HttpResponseMessage response = await sending.WaitAsync(Wait);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Equal(changed, Assert.Single(gateway.Requests).Target);
                Assert.Equal(EgressProvenance.NotForwarded, result.Value.Effective.Provenance);
            }
            finally
            {
                await StopAndObserveAsync(capture, sending);
            }
        }

        [Theory]
        [InlineData("origin")]
        [InlineData("method")]
        public async Task ManagedReplayPauseRefusesOriginOrMethodEdit(string change)
        {
            var origin = GateOrigin.Answering();
            var senders = new GateSenders();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            string url = GateCapture.OriginUrl + "/managed-edit";
            BreakpointPlan plan = Plan(
                url,
                "GET",
                BreakpointCheckpointFlags.Request);
            await using LiveProxyCapture capture = await AcceptanceCapture.StartPausingAsync(
                certificate,
                origin.Handler,
                plan);
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();
            Task<OperationResult<ReplayResult>> running =
                AcceptanceCapture.StartRun(senders.Operation(), lease, GateCapture.Draft("/managed-edit"));
            try
            {
                BreakpointOperatorView view = await AcceptanceCapture.PausesAsync(
                    capture,
                    shown => shown.Pending.Count == 1);
                BreakpointPause pause = Assert.Single(view.Pending);
                BreakpointEditTarget target = capture.EditTarget;
                BreakpointPauseIdentity identity = Identity(target, pause);
                BreakpointRequestPatch requestPatch;
                BreakpointEditConsent consent;
                if (change == "origin")
                {
                    int originalPort = new Uri(GateCapture.OriginUrl).Port;
                    int changedPort;
                    do
                    {
                        changedPort = ProxyTestHarness.GetAvailableProxyPort();
                    }
                    while (changedPort == originalPort);
                    var changed = new UriBuilder(GateCapture.OriginUrl)
                    {
                        Port = changedPort,
                        Path = "/changed",
                    };
                    requestPatch = new(Target: changed.Uri.AbsoluteUri);
                    consent = BreakpointEditConsent.OriginChange;
                }
                else
                {
                    requestPatch = new(Method: "POST");
                    consent = BreakpointEditConsent.MethodChange;
                }

                OperationResult<BreakpointEditDecisionResult> result =
                    await new BreakpointEditDecisionOperation().ExecuteAsync(
                        new(
                            target,
                            identity,
                            new BreakpointPatch(Request: requestPatch),
                            consent,
                            BreakpointEditActor.Desktop),
                        OperationContext.None,
                        CancellationToken.None);

                Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
                Assert.Equal(BreakpointEditDecisionStatus.ManagedReplayRefused, result.Value.Status);
                Assert.False(pause.Ended.IsCompleted);
                Assert.Equal(0, origin.Requests);
            }
            finally
            {
                await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
                _ = await running.WaitAsync(GateCapture.Wait);
            }
        }

        [Fact]
        public async Task ManagedReplayPauseAcceptsSameOriginPathEdit()
        {
            var origin = GateOrigin.Answering();
            var senders = new GateSenders();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            string url = GateCapture.OriginUrl + "/managed-edit";
            BreakpointPlan plan = Plan(
                url,
                "GET",
                BreakpointCheckpointFlags.Request);
            await using LiveProxyCapture capture = await AcceptanceCapture.StartPausingAsync(
                certificate,
                origin.Handler,
                plan);
            using ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute();
            Task<OperationResult<ReplayResult>> running =
                AcceptanceCapture.StartRun(senders.Operation(), lease, GateCapture.Draft("/managed-edit"));
            try
            {
                BreakpointPause pause = Assert.Single((await AcceptanceCapture.PausesAsync(
                    capture,
                    shown => shown.Pending.Count == 1)).Pending);
                BreakpointEditTarget target = capture.EditTarget;

                OperationResult<BreakpointEditDecisionResult> result =
                    await new BreakpointEditDecisionOperation().ExecuteAsync(
                        new(
                            target,
                            Identity(target, pause),
                            new BreakpointPatch(Request: new(
                                Target: GateCapture.OriginUrl + "/changed")),
                            BreakpointEditConsent.None,
                            BreakpointEditActor.Desktop),
                        OperationContext.None,
                        CancellationToken.None);

                Assert.True(result.Succeeded);
                Assert.Equal(
                    BreakpointWaitStatus.Resumed,
                    await pause.Ended.WaitAsync(GateCapture.Wait));
                Assert.True((await running.WaitAsync(GateCapture.Wait)).Succeeded);
                Assert.Equal("/changed", Assert.Single(origin.Arrivals).Url.AbsolutePath);
            }
            finally
            {
                await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
                _ = await running.WaitAsync(GateCapture.Wait);
            }
        }

        private static BreakpointPlan Plan(
            string url,
            string method,
            BreakpointCheckpointFlags stages,
            BreakpointTargetScope scope = BreakpointTargetScope.LoopbackOnly) =>
            CompileBreakpointPlanOperation.Compile(new(
                1,
                scope,
                new(
                    new(
                        url,
                        method,
                        HttpRequestMatchMode.Exact,
                        HttpRequestMatchComparison.Native),
                    stages)));

        private static BreakpointPauseIdentity Identity(
            BreakpointEditTarget target,
            BreakpointPause pause) =>
            new(
                target.CaptureId,
                target.CaptureEpoch,
                target.Operator.RunId,
                target.Operator.Generation,
                pause.Id,
                pause.Revision);

        private static string[] MainColumns(IDataRecord row) =>
        [
            row.Str(WebServiceCaptureMethod.FieldKey_RequestMethod),
            row.Str(WebServiceCaptureMethod.FieldKey_RequestScheme),
            row.Str(WebServiceCaptureMethod.FieldKey_RequestHost),
            row.Str(WebServiceCaptureMethod.FieldKey_RequestPort),
            row.Str(WebServiceCaptureMethod.FieldKey_RequestPath),
            row.Str(WebServiceCaptureMethod.FieldKey_RequestStatus),
            row.Str(WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders),
            row.Str(WebServiceCaptureMethod.FieldKey_RequestBody),
            row.Str(WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders),
            row.Str(WebProxyCaptureSchema.ResponseTrailers),
            row.Str(WebServiceCaptureMethod.FieldKey_ResponseBody),
            row.Str(WebProxyCaptureSchema.ResponseInterventionField),
            row.Str(BreakpointEditEvidenceFields.Stage),
            row.Str(BreakpointEditEvidenceFields.Actor),
            row.Str(BreakpointEditEvidenceFields.Provenance),
            row.Str(BreakpointEditEvidenceFields.OriginalRequestMethod),
            row.Str(BreakpointEditEvidenceFields.EffectiveRequestMethod),
            row.Str(BreakpointEditEvidenceFields.OriginalRequestTarget),
            row.Str(BreakpointEditEvidenceFields.EffectiveRequestTarget),
            row.Str(BreakpointEditEvidenceFields.OriginalRequestHeaders),
            row.Str(BreakpointEditEvidenceFields.EffectiveRequestHeaders),
            row.Str(BreakpointEditEvidenceFields.OriginalRequestBody),
            row.Str(BreakpointEditEvidenceFields.EffectiveRequestBody),
            row.Str(BreakpointEditEvidenceFields.OriginalResponseStatus),
            row.Str(BreakpointEditEvidenceFields.EffectiveResponseStatus),
            row.Str(BreakpointEditEvidenceFields.OriginalResponseReason),
            row.Str(BreakpointEditEvidenceFields.EffectiveResponseReason),
            row.Str(BreakpointEditEvidenceFields.OriginalResponseHeaders),
            row.Str(BreakpointEditEvidenceFields.EffectiveResponseHeaders),
            row.Str(BreakpointEditEvidenceFields.OriginalResponseTrailers),
            row.Str(BreakpointEditEvidenceFields.EffectiveResponseTrailers),
            row.Str(BreakpointEditEvidenceFields.OriginalResponseBody),
            row.Str(BreakpointEditEvidenceFields.EffectiveResponseBody),
        ];

        private static async Task<BreakpointOperatorView> ViewAsync(
            WebServiceDeviceCaptureController controller,
            Func<BreakpointOperatorView, bool> predicate)
        {
            BreakpointOperatorView current = controller.Breakpoints.View;
            if (current != null && predicate(current))
            {
                return current;
            }
            var ready = new TaskCompletionSource<BreakpointOperatorView>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            void Changed(object sender, System.ComponentModel.PropertyChangedEventArgs args)
            {
                BreakpointOperatorView view = controller.Breakpoints.View;
                if (view != null && predicate(view))
                {
                    ready.TrySetResult(view);
                }
            }
            controller.Breakpoints.PropertyChanged += Changed;
            try
            {
                current = controller.Breakpoints.View;
                if (current != null && predicate(current))
                {
                    return current;
                }
                return await ready.Task.WaitAsync(Wait);
            }
            finally
            {
                controller.Breakpoints.PropertyChanged -= Changed;
            }
        }

        private static async Task StopAndObserveAsync(
            LiveProxyCapture capture,
            Task<HttpResponseMessage> sending)
        {
            if (capture.Controller.IsRunning)
            {
                await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
            }
            try
            {
                using HttpResponseMessage ignored = await sending.WaitAsync(Wait);
            }
            catch (Exception exception) when (
                exception is HttpRequestException or
                    OperationCanceledException or
                    TimeoutException)
            {
            }
        }
    }
}
