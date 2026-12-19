// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using ModelContextProtocol.Client;
using XMAT.AgentAccess;
using XMAT.DataAbstractionLayer;
using XMAT.Models;
using XMAT.SharedInterfaces;
using XMAT.Tests.Fixtures;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using static XMAT.Tests.CaptureDeviceTestData;

namespace XMAT.Tests
{
    public partial class AgentMcpIntegrationTests
    {
        [Fact]
        public void HarImportHasSeparateAdmissionToolPermissionsApprovalAndPublication()
        {
            _application.Run(_ =>
            {
                using var setup = new CaptureDeviceTestData();
                setup.Add(new(CaptureDeviceKind.GenericProxyDevice, CaptureType.WebProxy));
                var human = setup.Created.Single();
                setup.Model.SelectedDeviceContext = human;
                using var directory = new CaptureFileExportTests.DirectoryFixture();
                JsonObject entry = SyntheticHar.Entry();
                entry["_rawSecret"] = SyntheticHar.Secret;
                string path = SyntheticHar.Write(
                    directory.Path,
                    "capture.har",
                    SyntheticHar.Document(entry));
                var host = new AgentAccessHost(setup.Model, Dispatcher.CurrentDispatcher);
                McpClient client = null;
                try
                {
                    InputFileDescriptor input = Complete(host.RegisterInputFileAsync(path));
                    host.MarkReady();
                    host.Enable();
                    client = Complete(Connect(host));
                    Complete(client.CallToolAsync("xmat_get_session").AsTask());
                    var tools = Complete(client.ListToolsAsync().AsTask());
                    Assert.Contains(tools, tool => tool.Name == "xmat_import_har");
                    Assert.Contains(tools, tool => tool.Name == "xmat_import_saz");
                    AgentSession session = host.FindSession(host.Runtime.GetSessions().Single().Id);
                    QuerySourceDescriptor source = Complete(host.GetSourcesAsync()).Single();
                    var import = new AgentPermission(AgentCapability.CaptureImport, AgentScope.Source(source.Id));
                    var file = new AgentPermission(AgentCapability.FileRead, AgentScope.InputFile(input.Id));
                    var arguments = new Dictionary<string, object>
                    {
                        ["inputId"] = input.Id,
                        ["sourceId"] = source.Id,
                        ["idempotencyKey"] = "har-import",
                    };
                    Finish(host.Runtime.SetPermissionsAsync(session, [import]));
                    Assert.Equal(
                        "PermissionDenied",
                        Payload(Complete(client.CallToolAsync("xmat_import_har", arguments).AsTask()))
                            .GetProperty("error").GetString());
                    Finish(host.Runtime.SetPermissionsAsync(session, [import, file]));
                    JsonElement inputs = Payload(Complete(client.CallToolAsync("xmat_list_input_files").AsTask()));
                    Assert.Equal(
                        "Har",
                        Assert.Single(inputs.GetProperty("inputs").EnumerateArray()).GetProperty("kind").GetString());
                    Assert.Equal(
                        "InvalidPath",
                        Payload(Complete(client.CallToolAsync("xmat_import_saz", arguments).AsTask()))
                            .GetProperty("error").GetString());

                    JsonElement pending = Payload(Complete(
                        client.CallToolAsync("xmat_import_har", arguments).AsTask()));
                    Guid operation = pending.GetProperty("id").GetGuid();
                    Assert.Equal("AwaitingApproval", pending.GetProperty("state").GetString());
                    string approval = host.Runtime.GetApprovalDetails(operation);
                    Assert.Contains(input.Sha256, approval, StringComparison.Ordinal);
                    Assert.Contains("HAR", approval, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains(source.Id.ToString(), approval, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain(
                        SyntheticHar.Secret,
                        JsonSerializer.Serialize(host.Runtime.GetOperation(session, operation)),
                        StringComparison.Ordinal);
                    Assert.True(host.Runtime.Approve(operation));
                    Finish(host.Runtime.WaitForCompletionAsync(session, operation));

                    JsonElement receipt = host.Runtime.GetResult(session, operation);
                    Assert.True(receipt.GetProperty("published").GetBoolean());
                    Assert.Equal(1, receipt.GetProperty("recordCount").GetInt32());
                    Assert.False(receipt.GetProperty("sourceGrantsAdded").GetBoolean());
                    Assert.False(receipt.GetProperty("selectedTabChanged").GetBoolean());
                    Assert.DoesNotContain(SyntheticHar.Secret, receipt.GetRawText(), StringComparison.Ordinal);
                    Assert.Same(human, setup.Model.SelectedDeviceContext);
                    Assert.Single(setup.Database.TableByName(WebServiceCaptureMethod.TableName).Dataset.DataRecords);
                }
                finally
                {
                    if (client != null)
                    {
                        Finish(client.DisposeAsync().AsTask());
                    }
                    Finish(host.DisposeAsync().AsTask());
                    Finish(setup.Model.CaptureHarImports.DisposeAsync().AsTask());
                    Finish(setup.Model.CaptureSazImports.DisposeAsync().AsTask());
                }
            });
        }

        [Fact]
        public void MalformedHarImportFailsAtomicallyWithoutPublishingRowsOrAReadOnlyContext()
        {
            _application.Run(_ =>
            {
                using var setup = new CaptureDeviceTestData();
                using var directory = new CaptureFileExportTests.DirectoryFixture();
                JsonObject malformedEntry = SyntheticHar.Entry();
                malformedEntry["request"].AsObject()["method"] = "MALFORMED_METHOD_SLOT";
                string valid = SyntheticHar.Document(
                    SyntheticHar.Entry(),
                    SyntheticHar.Entry(),
                    malformedEntry).ToJsonString();
                string duplicate = valid.Replace(
                    "\"method\":\"MALFORMED_METHOD_SLOT\"",
                    "\"method\":\"GET\",\"method\":\"POST\"",
                    StringComparison.Ordinal);
                Assert.NotEqual(valid, duplicate);
                string path = Path.Join(directory.Path, "malformed.har");
                File.WriteAllText(path, duplicate, new System.Text.UTF8Encoding(false, true));
                var host = new AgentAccessHost(setup.Model, Dispatcher.CurrentDispatcher);
                McpClient client = null;
                try
                {
                    InputFileDescriptor input = Complete(host.RegisterInputFileAsync(path));
                    host.MarkReady();
                    host.Enable();
                    client = Complete(Connect(host));
                    Complete(client.CallToolAsync("xmat_get_session").AsTask());
                    AgentSession session = host.FindSession(host.Runtime.GetSessions().Single().Id);
                    QuerySourceDescriptor source = Complete(host.GetSourcesAsync()).Single();
                    Finish(host.Runtime.SetPermissionsAsync(session,
                    [
                        new AgentPermission(AgentCapability.CaptureImport, AgentScope.Source(source.Id)),
                        new AgentPermission(AgentCapability.FileRead, AgentScope.InputFile(input.Id)),
                    ]));
                    JsonElement pending = Payload(Complete(client.CallToolAsync(
                        "xmat_import_har",
                        new Dictionary<string, object>
                        {
                            ["inputId"] = input.Id,
                            ["sourceId"] = source.Id,
                            ["idempotencyKey"] = "malformed-har",
                        }).AsTask()));
                    Guid operation = pending.GetProperty("id").GetGuid();

                    Assert.True(host.Runtime.Approve(operation));
                    Finish(host.Runtime.WaitForCompletionAsync(session, operation));

                    AgentOperationSnapshot failed = host.Runtime.GetOperation(session, operation);
                    Assert.Equal(AgentOperationState.Failed, failed.State);
                    Assert.Equal(AgentAccessError.InvalidCapture, failed.Error);
                    Assert.Empty(setup.Database.TableByName(WebServiceCaptureMethod.TableName).Dataset.DataRecords);
                    Assert.Empty(setup.Model.CaptureDeviceContexts);
                }
                finally
                {
                    if (client != null)
                    {
                        Finish(client.DisposeAsync().AsTask());
                    }
                    Finish(host.DisposeAsync().AsTask());
                    Finish(setup.Model.CaptureHarImports.DisposeAsync().AsTask());
                    Finish(setup.Model.CaptureSazImports.DisposeAsync().AsTask());
                }
            });
        }

        [Fact]
        public void RedactedRawQueryOmitsTheWholeHarSidecar()
        {
            _application.Run(_ =>
            {
                const string canary = "HAR-SIDECAR-PRIVATE-731924";
                string encodedCanary = Convert.ToBase64String(Encoding.UTF8.GetBytes(canary));
                using var directory = new CaptureFileExportTests.DirectoryFixture();
                using var database = new SqLtDatabase();
                database.Initialize();
                IDataTable table = database.CreateTable(
                    WebServiceCaptureMethod.TableName,
                    WebProxyCaptureSchema.CreateFields());
                var row = new ProxyConnectionModel(
                    1,
                    "200",
                    new DateTime(2026, 12, 18, 12, 0, 0, DateTimeKind.Utc),
                    TimeSpan.FromMilliseconds(10),
                    "https",
                    "example.test:443",
                    "GET",
                    "/",
                    "GET / HTTP/1.1\r\nHost: example.test\r\n\r\n",
                    Array.Empty<byte>(),
                    "HTTP/1.1 200 OK\r\n\r\n",
                    Array.Empty<byte>(),
                    "127.0.0.1");
                row.SetHarMetadata(
                    $"{{\"schema\":\"xmat-har/1\",\"claims\":{{\"headers\":\"{canary}\"," +
                    $"\"body\":\"{encodedCanary}\"");
                table.AddRow(row.ToDataTableValues("device"));
                var model = new CaptureAppModel { ActiveDatabase = database };
                var policy = new AgentAccessPolicyService(new(Path.Join(directory.Path, "policy.json")));
                var host = new AgentAccessHost(model, Dispatcher.CurrentDispatcher, policy: policy);
                McpClient client = null;
                try
                {
                    Complete(policy.SaveAsync(new()
                    {
                        Enabled = true,
                        Actions = AgentActionAccess.FullControl,
                        DataSharing = AgentDataSharing.Redacted,
                    }, 0));
                    host.MarkReady();
                    Finish(host.SynchronizePolicyAsync());
                    client = Complete(Connect(host, "HAR redaction"));
                    JsonElement sessionResult = Payload(Complete(client.CallToolAsync("xmat_get_session").AsTask()));
                    AgentSession owner = host.FindSession(
                        sessionResult.GetProperty("session").GetProperty("id").GetGuid());
                    Guid source = Complete(host.GetSourcesAsync()).Single().Id;
                    host.Runtime.Demand(
                        owner,
                        new AgentPermission(AgentCapability.RawDataRead, AgentScope.Source(source)));
                    JsonElement requested = Payload(Complete(client.CallToolAsync(
                        "xmat_run_query",
                        new Dictionary<string, object>
                        {
                            ["sourceId"] = source,
                            ["sql"] = "SELECT HarMetadata FROM WebProxyConnections",
                            ["idempotencyKey"] = "redacted-har-sidecar",
                        }).AsTask()));
                    Guid operation = requested.GetProperty("id").GetGuid();
                    Finish(host.Runtime.WaitForCompletionAsync(owner, operation));
                    JsonElement receipt = Payload(Complete(client.CallToolAsync(
                        "xmat_get_result",
                        new Dictionary<string, object> { ["operationId"] = operation }).AsTask()));
                    Guid resultId = receipt.GetProperty("resultId").GetGuid();
                    JsonElement page = Payload(Complete(client.CallToolAsync(
                        "xmat_get_query_page",
                        new Dictionary<string, object> { ["resultId"] = resultId }).AsTask()));

                    Assert.True(receipt.GetProperty("omittedValues").GetInt64() >= 1);
                    JsonElement value = page.GetProperty("rows")[0].GetProperty("cells")[0].GetProperty("value");
                    Assert.Equal(string.Empty, value.GetString());
                    string projected = receipt.GetRawText() + page.GetRawText();
                    Assert.DoesNotContain(canary, projected, StringComparison.Ordinal);
                    Assert.DoesNotContain(encodedCanary, projected, StringComparison.Ordinal);
                    Assert.DoesNotContain("xmat-har/1", page.GetRawText(), StringComparison.Ordinal);
                }
                finally
                {
                    if (client != null)
                    {
                        Finish(client.DisposeAsync().AsTask());
                    }
                    Finish(host.DisposeAsync().AsTask());
                    Finish(policy.DisposeAsync().AsTask());
                }
            });
        }

        [Theory]
        [InlineData("Har", "capture.har")]
        [InlineData("SanitizedHar", "sanitized.har")]
        public void HarSaveFormatsBindLossyTimingConsentToTheSourceAndApprovalHash(string format, string fileName)
        {
            _application.Run(_ =>
            {
                using var directory = new CaptureFileExportTests.DirectoryFixture();
                using var database = CaptureInvestigationTestData.WebDatabase();
                CaptureInvestigationTestData.AddWeb(database, 1, device: "first");
                var model = new CaptureAppModel { ActiveDatabase = database };
                var host = new AgentAccessHost(model, Dispatcher.CurrentDispatcher);
                McpClient client = null;
                try
                {
                    host.MarkReady();
                    host.Enable();
                    client = Complete(Connect(host));
                    Complete(client.CallToolAsync("xmat_get_session").AsTask());
                    AgentSession session = host.FindSession(host.Runtime.GetSessions().Single().Id);
                    QuerySourceDescriptor source = Complete(host.GetSourcesAsync()).Single();
                    ExportFolderDescriptor folder = Complete(host.RegisterExportFolderAsync(directory.Path));
                    Finish(host.Runtime.SetPermissionsAsync(session,
                    [
                        new AgentPermission(AgentCapability.RawDataRead, AgentScope.Source(source.Id)),
                        new AgentPermission(AgentCapability.CaptureExport, AgentScope.Source(source.Id)),
                        new AgentPermission(AgentCapability.FileWrite, AgentScope.ExportFolder(folder.Id)),
                    ]));
                    var arguments = new Dictionary<string, object>
                    {
                        ["sourceId"] = source.Id,
                        ["format"] = format,
                        ["folderId"] = folder.Id,
                        ["fileName"] = fileName,
                        ["idempotencyKey"] = "har-save",
                        ["allowLossyHarTimings"] = true,
                    };

                    JsonElement pending = Payload(Complete(
                        client.CallToolAsync("xmat_save_capture", arguments).AsTask()));
                    Guid operation = pending.GetProperty("id").GetGuid();
                    Assert.Equal("AwaitingApproval", pending.GetProperty("state").GetString());
                    string approval = host.Runtime.GetApprovalDetails(operation);
                    Assert.Contains(source.Id.ToString(), approval, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("zero", approval, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("timing", approval, StringComparison.OrdinalIgnoreCase);
                    arguments["allowLossyHarTimings"] = false;
                    JsonElement changed = Payload(Complete(
                        client.CallToolAsync("xmat_save_capture", arguments).AsTask()));
                    Assert.Equal("IdempotencyConflict", changed.GetProperty("error").GetString());
                    Assert.True(host.Runtime.Deny(operation));
                    Assert.Empty(Directory.GetFiles(directory.Path));
                }
                finally
                {
                    if (client != null)
                    {
                        Finish(client.DisposeAsync().AsTask());
                    }
                    Finish(host.DisposeAsync().AsTask());
                }
            });
        }

    }
}
