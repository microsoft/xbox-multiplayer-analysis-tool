// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using XMAT.AgentAccess;
using XMAT.DataAbstractionLayer;
using XMAT.Models;
using XMAT.Operations;
using XMAT.Operations.Processes;
using XMAT.Operations.Replay;
using XMAT.SharedInterfaces;
using XMAT.Tests.Cli;
using XMAT.Tests.Proxy;
using XMAT.Tests.Replay;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;

namespace XMAT.Tests
{
    public partial class AgentMcpIntegrationTests
    {
        private const string InterchangeSecret = "XmatInterchangeSecretCanary";

        // Short enough that both malformed control values pass their stored length bounds and reach their parsers.
        private const string InterchangeMetadata = "XmatInterchangeMetadataCanary";
        private const string InterchangeMockPath = "/mocked";
        private const string InterchangeRedirectPath = "/redirect-from";
        private const string InterchangeTargetPath = "/redirect-to";
        private const string InterchangeControlPath = "/xmat-test-control/malformed-metadata";
        private const long InterchangeControlNumber = 900001;
        private const int InterchangeMockStatus = 203;
        private const string InterchangeMockBody = "mocked";

        // Mocked and managed-redirect traffic survives a native save, sanitized SAZ export and reopening on both hosts.
        // The labelled control row is not traffic: its malformed metadata reads as unknown or absent and is never echoed.
        [Fact]
        public async Task ProducedReplayProvenanceSurvivesInterchangeAndBothPolicyHosts()
        {
            using var directory = new CliTestDirectory();
            string native = Path.Join(directory.Root, "produced.xmatcap");
            string sanitized = Path.Join(directory.Root, "produced-sanitized.saz");
            string[] canaries = [InterchangeSecret, InterchangeMetadata];
            Guid ruleId;
            Guid sendId;
            InterchangeRow[] expected;

            var origin = new GateOrigin((arrival, _) =>
            {
                if (arrival.Url.AbsolutePath != InterchangeRedirectPath)
                {
                    return Task.FromResult(GateOrigin.Response(HttpStatusCode.OK, "managed"));
                }

                HttpResponseMessage redirect = GateOrigin.Response(HttpStatusCode.Found, string.Empty);
                redirect.Headers.Location = new Uri(InterchangeTargetPath, UriKind.Relative);
                return Task.FromResult(redirect);
            });
            var senders = new GateSenders();
            using X509Certificate2 certificate = ProxyTestHarness.CreateCertificate();
            await using (LiveProxyCapture capture = await GateCapture.StartAsync(certificate, origin.Handler))
            {
                var rule = new AutoResponderRule(
                    GateCapture.OriginUrl + InterchangeMockPath, "GET", InterchangeMockStatus, string.Empty,
                    InterchangeMockBody, 0, matchMode: AutoResponderMatchMode.Exact);
                capture.Controller.AutoResponder.Add(rule);
                ruleId = rule.Id;
                using (HttpClient device = capture.CreateClient())
                using (var request = new HttpRequestMessage(HttpMethod.Get, GateCapture.OriginUrl + InterchangeMockPath)
                {
                    Version = HttpVersion.Version11,
                    VersionPolicy = HttpVersionPolicy.RequestVersionExact,
                })
                {
                    Assert.True(request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + InterchangeSecret));
                    using HttpResponseMessage mocked = await device.SendAsync(request).WaitAsync(GateCapture.Wait);
                    string body = await mocked.Content.ReadAsStringAsync().WaitAsync(GateCapture.Wait);
                    Assert.Equal(
                        ((HttpStatusCode)InterchangeMockStatus, HttpVersion.Version11, InterchangeMockBody),
                        (mocked.StatusCode, mocked.Version, body));
                }

                OperationResult<ReplayResult> run;
                using (ManagedReplayRouteLease lease = capture.Controller.AcquireManagedReplayRoute())
                {
                    RequestReplayDraft draft = GateCapture.Draft(InterchangeRedirectPath);
                    draft.HeadersText = "Authorization: Bearer " + InterchangeSecret;
                    run = await senders.Operation().ExecuteAsync(
                        GateCapture.Managed(ReplaySource.FromDraft(draft), lease, new ReplayOptions(MaxRedirects: 1)),
                        OperationContext.None,
                        CancellationToken.None).WaitAsync(GateCapture.Wait);

                    // Stopping waits until the capture has recorded every response that it sent.
                    await capture.Controller.StopProxyAsync().WaitAsync(LiveProxyCapture.StopBudget);
                    Assert.False(lease.IsCurrent);
                }

                Assert.Equal((false, 0), (capture.Controller.IsRunning, capture.Proxy.ManagedConnections.ActiveCount));
                Assert.Empty(capture.Warnings);
                Assert.True(run.Succeeded, run.Diagnostics.FirstOrDefault()?.Code);
                ReplayItemResult item = Assert.Single(run.Value.Items);
                Assert.Equal(
                    (ReplayOutcome.Completed, 200, 1, ReplayTransportOptions.ManagedName, (string)null),
                    (item.Outcome, item.StatusCode, item.Redirects, item.Transport, item.ManagedRefusal));
                Assert.NotNull(item.ManagedSendId);
                sendId = item.ManagedSendId.Value;
                Assert.Equal(
                    new[] { InterchangeRedirectPath, InterchangeTargetPath },
                    origin.Arrivals.Select(arrival => arrival.Url.AbsolutePath));
                Assert.Equal((2, 0), (origin.Requests, senders.Direct));

                ProxyConnectionModel[] recorded =
                [
                    new ProxyConnectionModel(capture.RowFor(InterchangeMockPath)),
                    new ProxyConnectionModel(capture.RowFor(InterchangeRedirectPath)),
                    new ProxyConnectionModel(capture.RowFor(InterchangeTargetPath)),
                ];
                Assert.Equal(recorded.Length, capture.RowsFor(string.Empty).Count);
                Assert.Equal(
                    new (string, string, ResponseIntervention, ManagedReplayProvenance?, HeaderProvenance)[]
                    {
                        ("GET", InterchangeMockStatus.ToString(CultureInfo.InvariantCulture),
                            ResponseIntervention.ForAutoResponder(ruleId), null, HeaderProvenance.NoKnownLoss),
                        ("GET", "302", ResponseIntervention.None, new ManagedReplayProvenance(sendId, 0),
                            HeaderProvenance.NoKnownLoss),
                        ("GET", "200", ResponseIntervention.None, new ManagedReplayProvenance(sendId, 1),
                            HeaderProvenance.NoKnownLoss),
                    },
                    recorded.Select(row =>
                        (row.Method, row.Status, row.ResponseIntervention, row.ManagedReplay, row.HeaderProvenance)));
                // The capture keeps what it was sent; only the copies that leave it are sanitized.
                Assert.All(recorded.Take(2), row =>
                    Assert.Contains(InterchangeSecret, row.RequestLineAndHeaders, StringComparison.Ordinal));
                string send = sendId.ToString("N");
                expected = InterchangeOrder(
                [
                    new InterchangeRow(recorded[0].RequestNumber, "GET", InterchangeMockStatus, "AutoResponder", null, null),
                    new InterchangeRow(recorded[1].RequestNumber, "GET", 302, "None", send, 0),
                    new InterchangeRow(recorded[2].RequestNumber, "GET", 200, "None", send, 1),
                    new InterchangeRow(InterchangeControlNumber, "GET", 200, "Unknown", null, null),
                ]);

                // Not traffic: a labelled control row with a malformed intervention and hop; its header history is unknown.
                capture.Database.TableByName(WebServiceCaptureMethod.TableName).AddRow(WebProxyCaptureSchema.Project(
                    new Dictionary<string, object>
                    {
                        [WebServiceCaptureMethod.FieldKey_DeviceName] = capture.Controller.DeviceName,
                        [WebServiceCaptureMethod.FieldKey_RequestNumber] = InterchangeControlNumber,
                        [WebServiceCaptureMethod.FieldKey_RequestTimestamp] = "2026-01-01T00:00:00.0000000Z",
                        [WebServiceCaptureMethod.FieldKey_ResponseTimestamp] = "2026-01-01T00:00:00.0010000Z",
                        [WebServiceCaptureMethod.FieldKey_RequestScheme] = "http",
                        [WebServiceCaptureMethod.FieldKey_RequestHost] = "127.0.0.1",
                        [WebServiceCaptureMethod.FieldKey_RequestPort] = "9",
                        [WebServiceCaptureMethod.FieldKey_RequestMethod] = "GET",
                        [WebServiceCaptureMethod.FieldKey_RequestPath] = InterchangeControlPath,
                        [WebServiceCaptureMethod.FieldKey_RequestStatus] = "200",
                        [WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders] =
                            $"GET {InterchangeControlPath} HTTP/1.1\r\nHost: 127.0.0.1:9\r\n" +
                            "X-Xmat-Test-Control: malformed-metadata\r\n\r\n",
                        [WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders] =
                            "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n",
                        [WebProxyCaptureSchema.ResponseInterventionField] = "auto-responder:" + InterchangeMetadata,
                        [WebProxyCaptureSchema.ManagedReplay] = "send:" + InterchangeMetadata + ";hop:1",
                        [WebProxyCaptureSchema.HeadersUninspectable] = (long)HeaderProvenance.Unknown,
                    },
                    ClientProcessInfo.NotRecorded));

                // A native capture needs the device registry that CaptureAppModel.AddDeviceContext adds; this one has none.
                ApplicationServices.CaptureDatabaseSchema.CreateDevices(capture.Database).AddRow(
                    (long)DeviceType.GenericProxyDevice, capture.Controller.DeviceName, (long)CaptureType.WebProxy,
                    string.Empty);
                capture.Database.SaveToFile(native);
            }

            string nativeSha256 = CliAssert.Sha256(native);
            // The native file is the unsanitized original: it still holds what no copy that leaves it may show.
            string stored = Encoding.Latin1.GetString(File.ReadAllBytes(native));
            Assert.All(canaries, canary => Assert.Contains(canary, stored, StringComparison.Ordinal));

            XmatRun export = await XmatProcess.RunAsync(
                directory.Root, "export", Path.GetFileName(native), "--format", "sanitized-saz",
                "--out", Path.GetFileName(sanitized));
            CliAssert.ExitCode(0, export);
            CliAssert.NoLeaks(export, directory);
            Assert.All(canaries, canary =>
                Assert.DoesNotContain(canary, export.Stdout + export.Stderr, StringComparison.OrdinalIgnoreCase));
            JsonElement report = export.Json();
            JsonElement exported = report.GetProperty("export");
            Assert.Equal(
                ("succeeded", (long)expected.Length, 1L),
                (report.GetProperty("status").GetString(),
                    exported.GetProperty("counts").GetProperty("exported").GetInt64(),
                    exported.GetProperty("sanitization").GetProperty("unknownHeaderProvenanceSessions").GetInt64()));
            Assert.Single(
                report.GetProperty("warnings").EnumerateArray(),
                warning => warning.GetProperty("code").GetString() == "export.sanitization.header-provenance-unknown");

            string archived = InterchangeArchiveText(sanitized);
            Assert.All(canaries, canary => Assert.DoesNotContain(canary, archived, StringComparison.OrdinalIgnoreCase));
            Assert.All(
                new[]
                {
                    ResponseIntervention.ForAutoResponder(ruleId).ToStoredValue(),
                    new ManagedReplayProvenance(sendId, 0).ToStoredValue(),
                    new ManagedReplayProvenance(sendId, 1).ToStoredValue(),
                    InterchangeControlPath,
                },
                kept => Assert.Contains(kept, archived, StringComparison.Ordinal));

            string[] hidden = [.. canaries, ruleId.ToString("D")];
            InspectReopenedCaptures(
                false, Path.Join(directory.Root, "desktop-policy.json"), native, sanitized, expected, hidden);
            InspectReopenedCaptures(
                true, Path.Join(directory.Root, "headless-policy.json"), native, sanitized, expected, hidden);
            Assert.Equal(nativeSha256, CliAssert.Sha256(native));
        }

        // Through the real bridge; every reply, structured and text, is checked for what must never leave XMAT.
        private void InspectReopenedCaptures(
            bool headless, string policyPath, string native, string sanitized, InterchangeRow[] expected, string[] hidden)
        {
            _application.Run(_ =>
            {
                var model = new CaptureAppModel();
                var policy = new AgentAccessPolicyService(new(policyPath));
                model.ConfigureAgentPolicy(policy, headless);
                var host = new AgentAccessHost(model, Dispatcher.CurrentDispatcher, policy: policy);
                McpClient client = null;
                AgentSession owner = null;

                JsonElement Call(string tool, Dictionary<string, object> arguments = null)
                {
                    CallToolResult response = Complete(client.CallToolAsync(tool, arguments).AsTask());
                    JsonElement payload = Payload(response);
                    Assert.False(response.IsError ?? false, payload.GetRawText());
                    string replied = payload.GetRawText() +
                        string.Concat(response.Content.OfType<TextContentBlock>().Select(block => block.Text));
                    Assert.All(hidden, value => Assert.DoesNotContain(value, replied, StringComparison.OrdinalIgnoreCase));
                    return payload;
                }

                JsonElement Operate(string tool, Dictionary<string, object> arguments)
                {
                    JsonElement requested = Call(tool, arguments);
                    Assert.False(requested.TryGetProperty("confirmation", out var _), requested.GetRawText());
                    Guid operation = requested.GetProperty("id").GetGuid();
                    Finish(host.Runtime.WaitForCompletionAsync(owner, operation));
                    Assert.Equal(AgentOperationState.Succeeded, host.Runtime.GetOperation(owner, operation).State);
                    return Call("xmat_get_result", new() { ["operationId"] = operation });
                }

                void Inspect(Guid source, string key, int openedCaptures)
                {
                    Guid result = Operate(
                        "xmat_search_captures",
                        new() { ["sourceId"] = source, ["kind"] = "WebProxy", ["idempotencyKey"] = key })
                        .GetProperty("resultId").GetGuid();
                    JsonElement page = Call("xmat_get_data_page", new() { ["resultId"] = result, ["section"] = "Records" });
                    JsonElement[] rows = page.GetProperty("rows").EnumerateArray().ToArray();
                    Assert.Equal(expected.Length, page.GetProperty("totalCount").GetInt64());
                    Assert.Equal(expected, InterchangeOrder(rows.Select(row => new InterchangeRow(
                        row.GetProperty("requestNumber").GetInt64(),
                        row.GetProperty("method").GetString(),
                        row.GetProperty("statusCode").GetInt32(),
                        row.GetProperty("responseIntervention").GetString(),
                        row.TryGetProperty("managedSendId", out JsonElement send) ? send.GetString() : null,
                        row.TryGetProperty("managedHop", out JsonElement hop) ? hop.GetInt32() : (int?)null))));
                    // Physical provenance only: no reopened row claims a replay's live result.
                    Assert.All(rows, row => Assert.False(row.TryGetProperty("replay", out var _), row.GetRawText()));
                    Call("xmat_release_data_result", new() { ["resultId"] = result });
                    Assert.Empty(host.Runtime.GetOwnedResources());

                    JsonElement[] captures = Call("xmat_list_captures").GetProperty("captures").EnumerateArray().ToArray();
                    Assert.Equal(openedCaptures, captures.Length);
                    Assert.All(captures, capture => Assert.Equal(
                        (true, false, 0),
                        (capture.GetProperty("isReadOnly").GetBoolean(), capture.GetProperty("isRunning").GetBoolean(),
                            capture.GetProperty("activeScripts").GetInt32())));
                    Assert.Empty(model.ManagedReplayRoutes.GetRoutes());
                    Assert.All(model.CaptureDeviceContexts, context =>
                    {
                        var controller = (WebServiceDeviceCaptureController)context.CaptureController;
                        Assert.Equal(
                            (true, false, 0, false),
                            (context.IsReadOnly, controller.IsRunning, controller.AutoResponder.ActiveRuleCount,
                                controller.TryGetManagedReplayRoute(out var _)));
                    });
                }

                try
                {
                    Complete(policy.SaveAsync(new()
                    {
                        Enabled = true,
                        Actions = headless ? AgentActionAccess.InspectAndExport : AgentActionAccess.FullControl,
                        DataSharing = headless ? AgentDataSharing.Redacted : AgentDataSharing.Complete,
                    }, 0));
                    host.MarkReady();
                    Finish(host.SynchronizePolicyAsync());
                    client = Complete(Connect(host, "replay interchange reader"));
                    Assert.Equal(
                        headless ? "headless" : "desktop", Call("xmat_get_session").GetProperty("hostMode").GetString());
                    owner = host.FindSession(host.Runtime.GetSessions().Single().Id);

                    JsonElement receipt = Operate(
                        "xmat_open_capture", new() { ["path"] = native, ["idempotencyKey"] = "open-native" });
                    Guid nativeSource = receipt.GetProperty("sourceId").GetGuid();
                    Assert.Equal(
                        (1, true),
                        (receipt.GetProperty("addedContexts").GetInt32(), receipt.GetProperty("published").GetBoolean()));
                    Inspect(nativeSource, "search-native", 1);

                    // The archive replaces the native file as the loaded source, so its open names the source it replaces.
                    receipt = Operate("xmat_open_capture", new()
                    {
                        ["path"] = sanitized,
                        ["idempotencyKey"] = "open-sanitized",
                        ["expectedLoadedSourceId"] = nativeSource,
                    });
                    Guid archiveSource = receipt.GetProperty("sourceId").GetGuid();
                    Assert.NotEqual(nativeSource, archiveSource);
                    Assert.Equal(
                        (1, true),
                        (receipt.GetProperty("addedContexts").GetInt32(), receipt.GetProperty("published").GetBoolean()));
                    Inspect(archiveSource, "search-sanitized", 2);
                }
                finally
                {
                    if (client != null)
                    {
                        Finish(client.DisposeAsync().AsTask());
                    }

                    Finish(host.DisposeAsync().AsTask());
                    Finish(policy.DisposeAsync().AsTask());
                    Finish(model.CaptureReadonlySources.DisposeAsync().AsTask());
                    Finish(model.CaptureFileLoads.DisposeAsync().AsTask());
                }
            });
        }

        private static string InterchangeArchiveText(string path)
        {
            var text = new StringBuilder();
            using ZipArchive archive = ZipFile.OpenRead(path);
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                using var reader = new StreamReader(entry.Open(), Encoding.Latin1);
                text.Append(entry.FullName).Append('\n').Append(reader.ReadToEnd()).Append('\n');
            }

            return text.ToString();
        }

        private static InterchangeRow[] InterchangeOrder(IEnumerable<InterchangeRow> rows) =>
            rows.OrderBy(row => row.RequestNumber).ThenBy(row => row.Hop ?? -1).ToArray();

        // The identity that the file kept, never the record ID that each reopen assigns anew.
        private sealed record InterchangeRow(
            long RequestNumber, string Method, int StatusCode, string Intervention, string SendId, int? Hop);
    }
}
