// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.Windows.Controls;
using ModelContextProtocol.Client;
using XMAT.AgentAccess;
using XMAT.Cli;
using XMAT.Models;
using XMAT.Tests.Cli;
using XMAT.Tests.Proxy;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;

namespace XMAT.Tests
{
    public partial class AgentMcpIntegrationTests
    {
        // In order, skipping turned-off rules, then the unmatched policy, as if AutoResponder were on; nothing is sent.
        [Fact]
        public void AutoResponderTest_TheTabTheCommandLineAndTheAgentPreviewAgree()
        {
            _application.Run(window =>
            {
                using var directory = new CliTestDirectory();
                var model = new CaptureAppModel();
                var policy = new AgentAccessPolicyService(new(Path.Join(directory.Root, "policy.json")));
                model.ConfigureAgentPolicy(policy);
                AgentAccessHost host = model.AgentAccess;
                LoopbackOrigin origin = Complete(LoopbackOrigin.StartAsync());
                McpClient client = null;
                try
                {
                    (string Pattern, string Method, int Status, AutoResponderMatchMode Mode, bool Enabled, AutoResponderAction Action)[] drafts =
                    {
                        (origin.Url("/off"), "GET", 201, AutoResponderMatchMode.Exact, false, AutoResponderAction.Respond),
                        ("/off", "*", 0, AutoResponderMatchMode.Contains, true, AutoResponderAction.Drop),
                        (origin.Url("/api/*"), "POST", 429, AutoResponderMatchMode.LegacyGlob, true, AutoResponderAction.Respond),
                    };
                    var rules = new AutoResponderRules { LocalNotFound = true };
                    rules.AddRange(drafts.Select(draft => new AutoResponderRule(draft.Pattern, draft.Method, draft.Status, "", "", 0,
                        matchMode: draft.Mode, enabled: draft.Enabled, action: draft.Action)).ToArray());
                    rules.Enabled = false;
                    AgentPreviewRule[] previewRules = drafts
                        .Select(draft => new AgentPreviewRule(draft.Pattern, draft.Method, draft.Status, draft.Mode, draft.Enabled, draft.Action))
                        .ToArray();
                    string path = Path.Join(directory.Root, "rules.json");
                    File.WriteAllText(path, rules.Export(), new UTF8Encoding(false));
                    AutoResponderRuleSet published = rules.Published(out _);
                    var view = new AutoResponderView { Rules = rules };
                    WpfTestHost.Show(window, view);

                    Complete(policy.SaveAsync(new()
                    {
                        Enabled = true,
                        Actions = AgentActionAccess.InspectAndExport,
                        DataSharing = AgentDataSharing.Redacted,
                    }, 0));
                    host.MarkReady();
                    Finish(host.SynchronizePolicyAsync());
                    client = Complete(Connect(host));

                    foreach ((string method, string url, int? index, int? status, string action) in new (string, string, int?, int?, string)[]
                    {
                        ("GET", origin.Url("/off"), 2, null, "drop"),
                        ("POST", origin.Url("/api/items"), 3, 429, "respond"),
                        ("GET", origin.Url("/none"), null, 404, "local404"),
                    })
                    {
                        (int exitCode, string output) = Complete(RunCommandLine("autoresponder", "test", path, "--url", url, "--method", method));
                        Assert.Equal(CliExitCodes.Success, exitCode);
                        using JsonDocument json = JsonDocument.Parse(output);
                        Assert.Equal((index, status, action), MatchOf(json.RootElement.GetProperty("autoResponder")));

                        JsonElement preview = Payload(Complete(client.CallToolAsync("xmat_preview_autoresponder", new Dictionary<string, object>
                        {
                            ["rules"] = previewRules,
                            ["url"] = url,
                            ["method"] = method,
                            ["localNotFound"] = true,
                        }).AsTask()));
                        Assert.Equal(index == null ? "unmatched" : "matched", preview.GetProperty("verdict").GetString());
                        Assert.Equal((index, status, action), MatchOf(preview));

                        ((TextBox)view.FindName("TestMethodBox")).Text = method;
                        ((TextBox)view.FindName("TestUrlBox")).Text = url;
                        Finish(view.TestAsync());
                        string outcome = index is int number
                            ? $"Rule {number} answers: {AutoResponderRuleDescriptionConverter.Describe(published.Rules[number - 1])}."
                            : "No rule matches, so the request gets a local 404.";
                        Assert.Equal(
                            outcome + " AutoResponder rules are not enabled now, so no request is answered until you select Enable AutoResponder rules.",
                            ((TextBlock)view.FindName("TestResultText")).Text);
                    }

                    Assert.Empty(origin.Requests);
                    Assert.False(rules.Enabled);
                }
                finally
                {
                    if (client != null) Finish(client.DisposeAsync().AsTask());
                    Finish(origin.DisposeAsync().AsTask());
                    Finish(host.DisposeAsync().AsTask());
                    Finish(policy.DisposeAsync().AsTask());
                }
            });
        }

        private static (int? Index, int? Status, string Action) MatchOf(JsonElement report)
        {
            static int? Number(JsonElement value) => value.ValueKind == JsonValueKind.Null ? null : value.GetInt32();
            return (Number(report.GetProperty("matchedRuleIndex")), Number(report.GetProperty("responseStatus")),
                report.GetProperty("action").GetString());
        }

        private static async Task<(int ExitCode, string Output)> RunCommandLine(params string[] args)
        {
            using var output = new MemoryStream();
            using var error = new StringWriter();
            int exitCode = await CliApplication.RunAsync(args, new CliConsole(output, error));
            return (exitCode, Encoding.UTF8.GetString(output.ToArray()));
        }
    }
}
