// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Windows.Threading;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using XMAT.AgentAccess;
using XMAT.DataAbstractionLayer;
using XMAT.Models;
using XMAT.SharedInterfaces;
using XMAT.Tests.Cli;

namespace XMAT.Tests
{
    public partial class AgentMcpIntegrationTests
    {
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, false)]
        [InlineData(false, true)]
        [InlineData(true, true)]
        public void AnalysisInterpretationIsTheSameBoundedSummaryAndMetricsOnBothPolicyHosts(bool headless, bool openSaz)
        {
            _application.Run(_ =>
            {
                using var directory = new CliTestDirectory();
                using SqLtDatabase database = openSaz ? null : AnalysisInterpretationTestData.CreateDatabase();
                var model = new CaptureAppModel();
                if (!openSaz)
                    model.ActiveDatabase = database;
                model.CaptureAnalyzers.Add(CaptureInvestigationTestData.Analyzer());
                var policy = new AgentAccessPolicyService(new(Path.Join(directory.Root, "policy.json")));
                model.ConfigureAgentPolicy(policy, headless);
                var host = new AgentAccessHost(model, Dispatcher.CurrentDispatcher, policy: policy);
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
                    client = Complete(Connect(host, "analysis interpretation"));
                    var owner = host.FindSession(host.Runtime.GetSessions().Single().Id);
                    Guid source = openSaz
                        ? RunWithoutConfirmation(client, host, owner, "xmat_open_capture", new()
                        {
                            ["path"] = AnalysisInterpretationTestData.WriteSaz(directory.Root, "interpretation.saz"),
                            ["idempotencyKey"] = "open-interpretation",
                        }).GetProperty("sourceId").GetGuid()
                        : Complete(host.GetSourcesAsync()).Single().Id;
                    JsonElement requested = Payload(Complete(client.CallToolAsync(
                        "xmat_run_analysis",
                        new Dictionary<string, object>
                        {
                            ["sourceId"] = source,
                            ["kind"] = "WebProxy",
                            ["idempotencyKey"] = "interpretation",
                        }).AsTask()));
                    Guid operation = requested.GetProperty("id").GetGuid();
                    Finish(host.Runtime.WaitForCompletionAsync(owner, operation));
                    Assert.Equal(AgentOperationState.Succeeded, host.Runtime.GetOperation(owner, operation).State);
                    CallToolResult completed = Complete(client.CallToolAsync(
                        "xmat_get_result", new Dictionary<string, object> { ["operationId"] = operation }).AsTask());
                    JsonElement receipt = Payload(completed);
                    Assert.Equal(5, receipt.GetProperty("eligibleServiceCalls").GetInt64());
                    JsonElement interpretation = receipt.GetProperty("analysisInterpretation");
                    Assert.Equal(
                        JsonSerializer.Serialize(AnalysisInterpretationTestData.ExpectedAll, AgentJson.Options),
                        interpretation.GetRawText());
                    string returned = receipt.GetRawText() +
                        string.Concat(completed.Content.OfType<TextContentBlock>().Select(block => block.Text));
                    Assert.DoesNotContain(AnalysisInterpretationTestData.Secret, returned, StringComparison.Ordinal);
                    Assert.DoesNotContain(
                        AnalysisInterpretationTestData.RuleId.ToString("D"),
                        returned,
                        StringComparison.OrdinalIgnoreCase);

                    Guid result = receipt.GetProperty("resultId").GetGuid();
                    JsonElement metrics = DataPage(client, result, "Metrics");
                    Assert.Equal(
                        6,
                        Metric(metrics, "analysis.sessions.selected", null).GetProperty("count").GetInt64());
                    Assert.Equal(
                        3,
                        Metric(metrics, "analysis.sessions.intervention", "None").GetProperty("count").GetInt64());
                    Assert.Equal(
                        5,
                        Metric(metrics, "analysis.duration.captured-elapsed.samples", null)
                            .GetProperty("count").GetInt64());
                    Assert.Equal(
                        1,
                        Metric(metrics, "analysis.duration.missing-or-invalid.samples", null)
                            .GetProperty("count").GetInt64());
                    Assert.Equal(
                        1,
                        Metric(metrics, "analysis.managed-observation.distinct-sends", null)
                            .GetProperty("count").GetInt64());
                    JsonElement durationMean = Metric(metrics, "http.duration.mean", null);
                    Assert.Equal((5L, 36D),
                        (durationMean.GetProperty("count").GetInt64(), durationMean.GetProperty("value").GetDouble()));
                    Assert.Equal(
                        60D,
                        Metric(metrics, "http.duration.p95", null).GetProperty("value").GetDouble());
                    Assert.Equal(
                        0,
                        Metric(metrics, "analysis.intervention-excluded", "none").GetProperty("count").GetInt64());
                    Assert.DoesNotContain(
                        AnalysisInterpretationTestData.Secret, metrics.GetRawText(), StringComparison.Ordinal);
                    Assert.DoesNotContain(
                        AnalysisInterpretationTestData.RuleId.ToString("D"),
                        metrics.GetRawText(),
                        StringComparison.OrdinalIgnoreCase);
                    Assert.False(Complete(client.CallToolAsync(
                        "xmat_release_data_result",
                        new Dictionary<string, object> { ["resultId"] = result }).AsTask()).IsError ?? false);
                    Assert.Empty(host.Runtime.GetOwnedResources());
                }
                finally
                {
                    if (client != null)
                        Finish(client.DisposeAsync().AsTask());
                    Finish(host.DisposeAsync().AsTask());
                    Finish(policy.DisposeAsync().AsTask());
                    Finish(model.CaptureReadonlySources.DisposeAsync().AsTask());
                    Finish(model.CaptureFileLoads.DisposeAsync().AsTask());
                }
            });
        }

        private static JsonElement Metric(JsonElement page, string id, string group) =>
            page.GetProperty("rows").EnumerateArray().Single(metric =>
                metric.GetProperty("id").GetString() == id &&
                (group == null
                    ? metric.GetProperty("group").ValueKind == JsonValueKind.Null
                    : metric.GetProperty("group").GetString() == group));
    }
}
