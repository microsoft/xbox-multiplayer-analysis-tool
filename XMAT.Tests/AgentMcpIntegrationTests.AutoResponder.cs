// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.Windows.Controls;
using System.Windows.Threading;
using System.Xml;
using ModelContextProtocol.Client;
using XMAT.AgentAccess;
using XMAT.Cli;
using XMAT.Models;
using XMAT.Operations.AutoResponder;
using XMAT.SharedInterfaces;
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

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void FarxPreviewAndExport_WorkThroughDesktopAndHeadlessPolicyHosts(bool headless)
        {
            _application.Run(_ =>
            {
                using var directory = new CliTestDirectory();
                string farxPath = Path.Join(directory.Root, "input.farx");
                CopyFarxFixture("fiddler-export.farx", farxPath);
                AutoResponderFarxImportResult imported =
                    AutoResponderFarxFileReader.Read(farxPath, CancellationToken.None).Value;
                string rulesPath = Path.Join(directory.Root, "rules.json");
                File.WriteAllText(rulesPath, AutoResponderRules.Serialize(imported.Rules), new UTF8Encoding(false));
                string rulesHash = CliAssert.Sha256(rulesPath);
                string output = Path.Join(directory.Root, "agent.farx");
                var model = new CaptureAppModel();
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
                        DataSharing = AgentDataSharing.Redacted,
                    }, 0));
                    host.MarkReady();
                    Finish(host.SynchronizePolicyAsync());
                    client = Complete(Connect(host, "FARX parity"));
                    AgentSession owner = host.FindSession(host.Runtime.GetSessions().Single().Id);
                    var exportTool = Complete(client.ListToolsAsync().AsTask())
                        .Single(tool => tool.Name == "xmat_export_autoresponder_farx").ProtocolTool;
                    Assert.False(exportTool.Annotations.ReadOnlyHint);
                    Assert.False(exportTool.Annotations.DestructiveHint);
                    Assert.True(exportTool.Annotations.IdempotentHint);
                    Assert.True(exportTool.Annotations.OpenWorldHint);

                    JsonElement preview = Payload(Complete(client.CallToolAsync(
                        "xmat_preview_autoresponder",
                        new Dictionary<string, object>
                        {
                            ["farxPath"] = farxPath,
                            ["url"] = "http://example.test/embedded-json",
                            ["method"] = "GET",
                        }).AsTask()));
                    Assert.Equal("indeterminate", preview.GetProperty("verdict").GetString());
                    Assert.Equal(20, preview.GetProperty("farx").GetProperty("entryCount").GetInt32());
                    Assert.Equal(12, preview.GetProperty("farx").GetProperty("unsupported").GetInt32());

                    string changedInput = Path.Join(directory.Root, "changed-rules.json");
                    string changedOutput = Path.Join(directory.Root, "changed.farx");
                    File.Copy(rulesPath, changedInput);
                    JsonElement changed = RequestConfirmation(
                        client, "xmat_export_autoresponder_farx", new()
                        {
                            ["inputPath"] = changedInput,
                            ["outputPath"] = changedOutput,
                            ["idempotencyKey"] = "farx-source-change",
                        });
                    File.AppendAllText(changedInput, " ");
                    ConfirmThroughClient(client, changed, accept: true);
                    Guid changedOperation = changed.GetProperty("id").GetGuid();
                    Finish(host.Runtime.WaitForCompletionAsync(owner, changedOperation));
                    Assert.Equal(AgentOperationState.SourceChanged,
                        host.Runtime.GetOperation(owner, changedOperation).State);
                    Assert.False(File.Exists(changedOutput));

                    var arguments = new Dictionary<string, object>
                    {
                        ["inputPath"] = rulesPath,
                        ["outputPath"] = output,
                        ["idempotencyKey"] = "farx-export",
                    };
                    JsonElement requested = RequestConfirmation(
                        client, "xmat_export_autoresponder_farx", arguments);
                    Guid operation = requested.GetProperty("id").GetGuid();
                    string details = host.Runtime.GetApprovalDetails(operation);
                    InputFileDescriptor admittedRules = Assert.Single(host.GetInputFiles(), item =>
                        item.Kind == CaptureInputKind.AutoResponderRules &&
                        item.FileName == "rules.json");
                    Assert.Contains(admittedRules.Id.ToString("D"), details, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains(admittedRules.Sha256, details, StringComparison.Ordinal);
                    Assert.Contains(rulesHash, details, StringComparison.OrdinalIgnoreCase);
                    Assert.False(File.Exists(output));
                    ConfirmThroughClient(client, requested, accept: true);
                    Finish(host.Runtime.WaitForCompletionAsync(owner, operation));
                    Assert.Equal(AgentOperationState.Succeeded, host.Runtime.GetOperation(owner, operation).State);
                    JsonElement receipt = host.Runtime.GetResult(owner, operation);
                    Assert.Equal(20, receipt.GetProperty("entryCount").GetInt32());
                    Assert.Equal(12, receipt.GetProperty("unsupported").GetInt32());
                    Assert.True(receipt.GetProperty("published").GetBoolean());
                    Assert.DoesNotContain("example.test", preview.GetRawText() + receipt.GetRawText() +
                        details, StringComparison.Ordinal);

                    var document = new XmlDocument();
                    document.Load(output);
                    Assert.Equal("false",
                        document.SelectSingleNode("/AutoResponder/State")?.Attributes?["Enabled"]?.Value);
                    Assert.Contains(host.GetInputFiles(), input =>
                        input.Kind == CaptureInputKind.AutoResponderFarx);
                    Assert.Contains(host.GetInputFiles(), input =>
                        input.Kind == CaptureInputKind.AutoResponderRules);
                    int admittedInputs = host.GetInputFiles().Count;
                    int admittedFolders = host.GetExportFolders().Count;
                    string otherInput = Path.Join(directory.Root, "other-rules.json");
                    File.Copy(rulesPath, otherInput);
                    var inputConflict = Payload(Complete(client.CallToolAsync(
                        "xmat_export_autoresponder_farx", new Dictionary<string, object>
                        {
                            ["inputPath"] = otherInput,
                            ["outputPath"] = output,
                            ["idempotencyKey"] = "farx-export",
                        }).AsTask()));
                    Assert.Equal("IdempotencyConflict", inputConflict.GetProperty("error").GetString());
                    Assert.Equal(admittedInputs, host.GetInputFiles().Count);

                    string otherFolder = Path.Join(directory.Root, "other");
                    Directory.CreateDirectory(otherFolder);
                    string otherOutput = Path.Join(otherFolder, "agent.farx");
                    var outputConflict = Payload(Complete(client.CallToolAsync(
                        "xmat_export_autoresponder_farx", new Dictionary<string, object>
                        {
                            ["inputPath"] = rulesPath,
                            ["outputPath"] = otherOutput,
                            ["idempotencyKey"] = "farx-export",
                        }).AsTask()));
                    Assert.Equal("IdempotencyConflict", outputConflict.GetProperty("error").GetString());
                    Assert.Equal(admittedInputs, host.GetInputFiles().Count);
                    Assert.Equal(admittedFolders, host.GetExportFolders().Count);
                    Assert.False(File.Exists(otherOutput));

                    File.Delete(rulesPath);
                    JsonElement replay = Payload(Complete(client.CallToolAsync(
                        "xmat_export_autoresponder_farx", arguments).AsTask()));
                    Assert.Equal(operation, replay.GetProperty("id").GetGuid());
                }
                finally
                {
                    if (client != null) Finish(client.DisposeAsync().AsTask());
                    Finish(host.DisposeAsync().AsTask());
                    Finish(policy.DisposeAsync().AsTask());
                }
            });
        }

        [Fact]
        public void FarxExport_DenialCancellationSourceChangeAndConflictPublishNothing()
        {
            _application.Run(_ =>
            {
                using var directory = new CliTestDirectory();
                var native = new AutoResponderRules();
                native.Add(new AutoResponderRule(
                    "http://example.test/", "GET", 200, "", "private", 0,
                    matchMode: AutoResponderMatchMode.Exact));
                string path = Path.Join(directory.Root, "rules.json");
                File.WriteAllText(path, native.Export(), new UTF8Encoding(false));
                string farxPath = Path.Join(directory.Root, "input.farx");
                CopyFarxFixture("fiddler-export.farx", farxPath);
                var host = new AgentAccessHost(new CaptureAppModel(), Dispatcher.CurrentDispatcher);
                McpClient client = null;
                try
                {
                    InputFileDescriptor input = Complete(host.RegisterAutoResponderRuleFileAsync(
                        path, CaptureInputKind.AutoResponderRules));
                    InputFileDescriptor farx = Complete(host.RegisterAutoResponderRuleFileAsync(
                        farxPath, CaptureInputKind.AutoResponderFarx));
                    ExportFolderDescriptor folder = Complete(host.RegisterExportFolderAsync(directory.Root));
                    host.MarkReady();
                    host.Enable();
                    client = Complete(Connect(host, "FARX failure paths"));
                    AgentSession owner = host.FindSession(host.Runtime.GetSessions().Single().Id);
                    var exportTool = Complete(client.ListToolsAsync().AsTask())
                        .Single(tool => tool.Name == "xmat_export_autoresponder_farx").ProtocolTool;
                    Assert.False(exportTool.Annotations.ReadOnlyHint);
                    Assert.False(exportTool.Annotations.DestructiveHint);
                    Assert.True(exportTool.Annotations.IdempotentHint);
                    Assert.True(exportTool.Annotations.OpenWorldHint);
                    Finish(host.Runtime.SetPermissionsAsync(owner,
                    [
                        new AgentPermission(AgentCapability.SummaryRead, AgentScope.Application),
                        new AgentPermission(AgentCapability.FileRead, AgentScope.InputFile(input.Id)),
                        new AgentPermission(AgentCapability.FileRead, AgentScope.InputFile(farx.Id)),
                        new AgentPermission(AgentCapability.FileWrite, AgentScope.ExportFolder(folder.Id)),
                    ]));
                    JsonElement preview = Payload(Complete(client.CallToolAsync(
                        "xmat_preview_autoresponder", new Dictionary<string, object>
                        {
                            ["farxInputId"] = farx.Id,
                            ["farxInputLength"] = farx.Length,
                            ["farxInputSha256"] = farx.Sha256,
                            ["url"] = "http://example.test/embedded-json",
                            ["method"] = "GET",
                        }).AsTask()));
                    Assert.Equal("indeterminate", preview.GetProperty("verdict").GetString());
                    Assert.Equal(20, preview.GetProperty("farx").GetProperty("entryCount").GetInt32());

                    Dictionary<string, object> Arguments(string name, string key) => new()
                    {
                        ["inputId"] = input.Id,
                        ["inputLength"] = input.Length,
                        ["inputSha256"] = input.Sha256,
                        ["folderId"] = folder.Id,
                        ["fileName"] = name,
                        ["idempotencyKey"] = key,
                    };

                    JsonElement RequestLocalApproval(string name, string key)
                    {
                        var response = Complete(client.CallToolAsync(
                            "xmat_export_autoresponder_farx", Arguments(name, key)).AsTask());
                        Assert.False(response.IsError ?? false, response.StructuredContent?.GetRawText());
                        JsonElement requested = Payload(response);
                        Assert.Equal("AwaitingApproval", requested.GetProperty("state").GetString());
                        Assert.False(requested.TryGetProperty("confirmation", out JsonElement ignored));
                        return requested;
                    }

                    JsonElement denied = RequestLocalApproval("denied.farx", "denied");
                    Assert.True(host.Runtime.Deny(denied.GetProperty("id").GetGuid()));
                    Assert.Equal(AgentOperationState.Denied,
                        host.Runtime.GetOperation(owner, denied.GetProperty("id").GetGuid()).State);
                    Assert.False(File.Exists(Path.Join(directory.Root, "denied.farx")));

                    JsonElement cancelled = RequestLocalApproval("cancelled.farx", "cancelled");
                    Assert.True(Complete(host.Runtime.CancelAsync(
                        owner, cancelled.GetProperty("id").GetGuid())));
                    Assert.Equal(AgentOperationState.Cancelled,
                        host.Runtime.GetOperation(owner, cancelled.GetProperty("id").GetGuid()).State);
                    Assert.False(File.Exists(Path.Join(directory.Root, "cancelled.farx")));

                    string conflictPath = Path.Join(directory.Root, "conflict.farx");
                    JsonElement conflict = RequestLocalApproval("conflict.farx", "conflict");
                    File.WriteAllText(conflictPath, "keep");
                    Guid conflictId = conflict.GetProperty("id").GetGuid();
                    Assert.True(host.Runtime.Approve(conflictId));
                    Finish(host.Runtime.WaitForCompletionAsync(owner, conflictId));
                    Assert.Equal(AgentOperationState.SourceChanged,
                        host.Runtime.GetOperation(owner, conflictId).State);
                    Assert.Equal("keep", File.ReadAllText(conflictPath));

                    JsonElement changed = RequestLocalApproval("changed.farx", "changed");
                    File.AppendAllText(path, " ");
                    Guid changedId = changed.GetProperty("id").GetGuid();
                    Assert.True(host.Runtime.Approve(changedId));
                    Finish(host.Runtime.WaitForCompletionAsync(owner, changedId));
                    Assert.Equal(AgentOperationState.SourceChanged,
                        host.Runtime.GetOperation(owner, changedId).State);
                    Assert.False(File.Exists(Path.Join(directory.Root, "changed.farx")));
                }
                finally
                {
                    if (client != null) Finish(client.DisposeAsync().AsTask());
                    Finish(host.DisposeAsync().AsTask());
                }
            });
        }

        [Fact]
        public void FarxExport_RevocationAtThePublishBoundaryPublishesNothing()
        {
            _application.Run(_ =>
            {
                using var directory = new CliTestDirectory();
                var rules = new AutoResponderRules();
                rules.Add(new AutoResponderRule(
                    "http://example.test/", "GET", 200, "", "private", 0,
                    matchMode: AutoResponderMatchMode.Exact));
                string path = Path.Join(directory.Root, "rules.json");
                File.WriteAllText(path, rules.Export(), new UTF8Encoding(false));
                var model = new CaptureAppModel();
                var inputs = new PublishGateInputs(model.CaptureFileInputs);
                var host = new AgentAccessHost(
                    model, Dispatcher.CurrentDispatcher, summaryInputs: inputs);
                McpClient client = null;
                try
                {
                    InputFileDescriptor input = Complete(host.RegisterAutoResponderRuleFileAsync(
                        path, CaptureInputKind.AutoResponderRules));
                    ExportFolderDescriptor folder = Complete(host.RegisterExportFolderAsync(directory.Root));
                    host.MarkReady();
                    host.Enable();
                    client = Complete(Connect(host, "FARX revocation"));
                    AgentSession owner = host.FindSession(host.Runtime.GetSessions().Single().Id);
                    Finish(host.Runtime.SetPermissionsAsync(owner,
                    [
                        new AgentPermission(AgentCapability.FileRead, AgentScope.InputFile(input.Id)),
                        new AgentPermission(AgentCapability.FileWrite, AgentScope.ExportFolder(folder.Id)),
                    ]));
                    var response = Complete(client.CallToolAsync(
                        "xmat_export_autoresponder_farx", new Dictionary<string, object>
                        {
                            ["inputId"] = input.Id,
                            ["inputLength"] = input.Length,
                            ["inputSha256"] = input.Sha256,
                            ["folderId"] = folder.Id,
                            ["fileName"] = "revoked.farx",
                            ["idempotencyKey"] = "revoked",
                        }).AsTask());
                    JsonElement requested = Payload(response);
                    Guid operation = requested.GetProperty("id").GetGuid();
                    Assert.True(host.Runtime.Approve(operation));
                    Finish(inputs.PublishBoundary);

                    Finish(host.RevokeAsync(owner.Id));

                    Assert.Equal(AgentOperationState.Cancelled,
                        host.Runtime.GetOperations().Single(item => item.Id == operation).State);
                    Assert.False(File.Exists(Path.Join(directory.Root, "revoked.farx")));
                }
                finally
                {
                    if (client != null) Finish(client.DisposeAsync().AsTask());
                    Finish(host.DisposeAsync().AsTask());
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

        private static void CopyFarxFixture(string name, string destination)
        {
            using Stream source = typeof(AgentMcpIntegrationTests).Assembly.GetManifestResourceStream(
                $"XMAT.Tests.Fixtures.Farx.{name}") ?? throw new InvalidOperationException(name);
            using FileStream output = File.Create(destination);
            source.CopyTo(output);
        }

        private sealed class PublishGateInputs(ICaptureFileInputs inner) : ICaptureFileInputs
        {
            private readonly TaskCompletionSource _publishBoundary =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            private int _validations;

            internal Task PublishBoundary => _publishBoundary.Task;

            public Task<InputFileDescriptor> RegisterAsync(
                string path, long maximumBytes, CancellationToken cancellationToken = default) =>
                inner.RegisterAsync(path, maximumBytes, cancellationToken);

            public Task<InputFileDescriptor> RegisterAutoResponderRuleFileAsync(
                string path, CaptureInputKind expectedKind, long maximumBytes,
                CancellationToken cancellationToken = default) =>
                inner.RegisterAutoResponderRuleFileAsync(path, expectedKind, maximumBytes, cancellationToken);

            public IReadOnlyList<InputFileDescriptor> GetInputs() => inner.GetInputs();

            public string GetOriginalPath(Guid inputId) => inner.GetOriginalPath(inputId);

            public async Task ValidateAsync(
                Guid inputId, long maximumBytes, CancellationToken cancellationToken = default)
            {
                if (Interlocked.Increment(ref _validations) == 2)
                {
                    _publishBoundary.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                await inner.ValidateAsync(inputId, maximumBytes, cancellationToken);
            }

            public Task<ScriptFileInput> ReadScriptAsync(
                Guid inputId, long maximumBytes, CancellationToken cancellationToken = default) =>
                inner.ReadScriptAsync(inputId, maximumBytes, cancellationToken);

            public Task<InputFileDescriptor> CopyCaptureAsync(
                Guid inputId, Stream destination, long maximumBytes,
                CancellationToken cancellationToken = default) =>
                inner.CopyCaptureAsync(inputId, destination, maximumBytes, cancellationToken);

            public Task<InputFileDescriptor> CopySazAsync(
                Guid inputId, Stream destination, long maximumBytes,
                CancellationToken cancellationToken = default) =>
                inner.CopySazAsync(inputId, destination, maximumBytes, cancellationToken);

            public Task<InputFileDescriptor> CopyEtlAsync(
                Guid inputId, Stream destination, long maximumBytes,
                CancellationToken cancellationToken = default) =>
                inner.CopyEtlAsync(inputId, destination, maximumBytes, cancellationToken);

            public Task<T> ReadReplaySummaryAsync<T>(
                Guid inputId, long maximumBytes,
                Func<InputFileDescriptor, Stream, CancellationToken, Task<T>> read,
                CancellationToken cancellationToken = default) =>
                inner.ReadReplaySummaryAsync(inputId, maximumBytes, read, cancellationToken);

            public Task<T> ReadAutoResponderRuleFileAsync<T>(
                Guid inputId, CaptureInputKind expectedKind, long maximumBytes,
                Func<InputFileDescriptor, Stream, CancellationToken, Task<T>> read,
                CancellationToken cancellationToken = default) =>
                inner.ReadAutoResponderRuleFileAsync(
                    inputId, expectedKind, maximumBytes, read, cancellationToken);
        }
    }
}
