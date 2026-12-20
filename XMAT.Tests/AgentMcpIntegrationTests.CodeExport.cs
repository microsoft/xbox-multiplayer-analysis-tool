// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using XMAT.AgentAccess;
using XMAT.Models;
using XMAT.Operations.Replay;
using XMAT.SharedInterfaces;
using XMAT.Tests.Cli;
using XMAT.Tests.Proxy;
using XMAT.Tests.Replay;
using Web = XMAT.WebServiceCapture.WebServiceCaptureMethod;

namespace XMAT.Tests
{
    public partial class AgentMcpIntegrationTests
    {
        private const string CodeTool = "xmat_export_request_code";
        private const string CodeCanary = "xmatcodecanary";
        private const string LaterCanary = "XMATLATERCANARY";

        private static readonly string[] CodeReceiptMembers =
        [
            "bodyBytes", "fileName", "folderId", "httpVersion", "language", "length", "minimumVersion", "published",
            "runtime",
        ];

        [Fact]
        public void LegacyHostsHaveNoCodeExportTool()
        {
            _application.Run(_ =>
            {
                var host = new AgentAccessHost(new CaptureAppModel(), Dispatcher.CurrentDispatcher);
                McpClient client = null;
                try
                {
                    host.MarkReady();
                    host.Enable();
                    client = Complete(Connect(host));
                    Assert.DoesNotContain(Complete(client.ListToolsAsync().AsTask()), item => item.Name == CodeTool);
                }
                finally
                {
                    if (client != null)
                        Finish(client.DisposeAsync().AsTask());
                    Finish(host.DisposeAsync().AsTask());
                }
            });
        }

        [Theory]
        [InlineData(false, "powershell", ".ps1", "PowerShell", "7.4")]
        [InlineData(true, "csharp", ".cs", ".NET SDK", "10.0")]
        [InlineData(true, "python", ".py", "Python", "3.10")]
        public void ACandidate_BecomesCode_OnlyOnceApproved_AndNothingRunsIt(
            bool headless, string language, string extension, string runtime, string version)
        {
            WithPreviewHost(headless, false, false, fixture =>
            {
                var client = fixture.Client;
                var runtimeHost = fixture.Host.Runtime;
                var origin = Complete(LoopbackOrigin.StartAsync());
                try
                {
                    var tools = Complete(client.ListToolsAsync().AsTask());
                    var tool = tools.Single(item => item.Name == CodeTool).ProtocolTool;
                    Assert.False(tool.Annotations.ReadOnlyHint);
                    Assert.False(tool.Annotations.DestructiveHint);
                    Assert.True(tool.Annotations.IdempotentHint);
                    Assert.True(tool.Annotations.OpenWorldHint);

                    string output = Path.Join(fixture.Directory, "request" + extension);
                    object[] headers = [new { name = "Authorization", value = "Bearer " + CodeCanary }];
                    string url = origin.Url("/items?token=" + CodeCanary);
                    var arguments = CodeArguments(
                        new { candidate = ParsedCandidate("POST", url, headers, body: CodeCanary) },
                        language,
                        output,
                        "code-" + language);
                    JsonElement requested = RequestConfirmation(client, CodeTool, arguments);
                    Guid operation = requested.GetProperty("id").GetGuid();
                    string details = runtimeHost.GetApprovalDetails(operation);
                    Assert.Contains(output, details, StringComparison.Ordinal);
                    Assert.False(File.Exists(output));

                    ConfirmThroughClient(client, requested, accept: true);
                    Finish(runtimeHost.WaitForCompletionAsync(fixture.Owner, operation));

                    var operationState = runtimeHost.GetOperation(fixture.Owner, operation).State;
                    Assert.Equal(AgentOperationState.Succeeded, operationState);
                    JsonElement receipt = runtimeHost.GetResult(fixture.Owner, operation);
                    byte[] written = File.ReadAllBytes(output);
                    Assert.Equal(
                        CodeReceiptMembers,
                        receipt.EnumerateObject().Select(member => member.Name).Order(StringComparer.Ordinal));
                    Assert.Equal(
                        (language, "request" + extension, (long)written.Length, (long)CodeCanary.Length, "auto"),
                        (receipt.GetProperty("language").GetString(), receipt.GetProperty("fileName").GetString(),
                            receipt.GetProperty("length").GetInt64(), receipt.GetProperty("bodyBytes").GetInt64(),
                            receipt.GetProperty("httpVersion").GetString()));
                    Assert.Equal(
                        (runtime, version, true),
                        (receipt.GetProperty("runtime").GetString(), receipt.GetProperty("minimumVersion").GetString(),
                            receipt.GetProperty("published").GetBoolean()));
                    string code = Encoding.UTF8.GetString(written);
                    Assert.Contains("Bearer " + CodeCanary, code, StringComparison.Ordinal);
                    Assert.DoesNotContain("curl", code, StringComparison.OrdinalIgnoreCase);
                    string replies = requested.GetRawText() + receipt.GetRawText() + details;
                    Assert.DoesNotContain(CodeCanary, replies, StringComparison.OrdinalIgnoreCase);
                    string authority = "127.0.0.1:" + origin.Port.ToString(CultureInfo.InvariantCulture);
                    Assert.DoesNotContain(authority, replies, StringComparison.Ordinal);
                    JsonElement again = Payload(Complete(client.CallToolAsync(CodeTool, arguments).AsTask()));
                    Assert.Equal(operation, again.GetProperty("id").GetGuid());
                    Assert.Empty(origin.Requests);
                }
                finally
                {
                    Finish(origin.DisposeAsync().AsTask());
                }
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ADeclinedOrRevokedCodeExport_WritesNothing(bool headless)
        {
            WithPreviewHost(headless, false, false, fixture =>
            {
                var client = fixture.Client;
                var runtime = fixture.Host.Runtime;
                object request = new { candidate = ParsedCandidate("GET", "http://127.0.0.1:9/declined") };
                string declinedOutput = Path.Join(fixture.Directory, "declined.py");
                string revokedOutput = Path.Join(fixture.Directory, "revoked.py");

                JsonElement declined = RequestConfirmation(
                    client, CodeTool, CodeArguments(request, "python", declinedOutput, "declined"));
                Guid declinedId = declined.GetProperty("id").GetGuid();
                ConfirmThroughClient(client, declined, accept: false);
                Finish(runtime.WaitForCompletionAsync(fixture.Owner, declinedId));
                Assert.Equal(AgentOperationState.Denied, runtime.GetOperation(fixture.Owner, declinedId).State);

                JsonElement revoked = RequestConfirmation(
                    client, CodeTool, CodeArguments(request, "python", revokedOutput, "revoked"));
                Guid revokedId = revoked.GetProperty("id").GetGuid();
                Finish(fixture.Host.RevokeAsync(fixture.Owner.Id));

                AgentOperationSnapshot cancelled = runtime.GetOperations().Single(item => item.Id == revokedId);
                Assert.Equal(AgentOperationState.Cancelled, cancelled.State);
                Assert.False(File.Exists(declinedOutput));
                Assert.False(File.Exists(revokedOutput));
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void CodeExportRefusals_AreFixed_AndWriteNothing(bool headless)
        {
            WithPreviewHost(headless, false, false, fixture =>
            {
                var client = fixture.Client;
                string Output(string name) => Path.Join(fixture.Directory, name);
                CallToolResult Call(object request, string language, string name) => Complete(client.CallToolAsync(
                    CodeTool, CodeArguments(request, language, Output(name), "refused-" + name)).AsTask());
                object Candidate(string method, string url, string body = "") =>
                    new { candidate = ParsedCandidate(method, url, null, "base64", body), httpVersion = "auto" };
                string Base64(int length) => Convert.ToBase64String(new byte[length]);
                string http = "http://127.0.0.1:9/" + CodeCanary;
                string https = "https://127.0.0.1:9/" + CodeCanary;
                string raw = "GET /" + CodeCanary + " HTTP/1.1\r\nHost: 127.0.0.1:9\r\n\r\n";

                AssertCodeRefusal(
                    Call(Candidate("POST", http, Base64(64 * 1024 + 1)), "python", "large.py"), "LimitExceeded");
                AssertCodeRefusal(
                    Call(new { candidate = ParsedCandidate("GET", https), httpVersion = "2" }, "python", "h2.py"),
                    "InvalidRequest", CodeExportCodes.Unsupported, "http2Exact");
                AssertCodeRefusal(
                    Call(new { candidate = ParsedCandidate("GET", https) }, "python", "auto.py"),
                    "InvalidRequest", CodeExportCodes.Unsupported, "http2Negotiated");
                AssertCodeRefusal(
                    Call(new { candidate = RawCandidate("http://127.0.0.1:9", raw) }, "powershell", "raw.ps1"),
                    "InvalidRequest", CodeExportCodes.Unsupported, "raw");
                AssertCodeRefusal(
                    Call(Candidate("HEAD", http, Base64(1)), "csharp", "head.cs"),
                    "InvalidRequest", CodeExportCodes.HeadBody);
                AssertCodeRefusal(Call(Candidate("GET", https), "ruby", "ruby.rb"), "InvalidRequest");
                AssertCodeRefusal(Call(Candidate("GET", https), "csharp", "wrong.py"), "InvalidPath");
                object routed = new { candidate = ParsedCandidate("GET", https), route = new { kind = "direct" } };
                AssertCodeRefusal(Call(routed, "csharp", "route.cs"), "InvalidRequest");
                string[] refused =
                    ["large.py", "h2.py", "auto.py", "raw.ps1", "head.cs", "ruby.rb", "wrong.py", "route.cs"];
                foreach (string name in refused)
                {
                    Assert.False(File.Exists(Output(name)), name);
                }

                string exact = Output("exact.ps1");
                object largest = Candidate("POST", "http://127.0.0.1:9/exact", Base64(64 * 1024));
                JsonElement accepted = RequestConfirmation(
                    client, CodeTool, CodeArguments(largest, "powershell", exact, "exact"));
                ConfirmThroughClient(client, accepted, accept: false);
                Assert.False(File.Exists(exact));
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void CodeExportOutputPaths_ThatAreNoPlainNewFile_AreRefused_AndWriteNothing(bool headless)
        {
            WithPreviewHost(headless, false, false, fixture =>
            {
                var client = fixture.Client;
                string root = fixture.Directory;
                string real = Path.Join(root, "real");
                string link = Path.Join(root, "link");
                string existing = Path.Join(root, "existing.py");
                Directory.CreateDirectory(real);
                Links.Junction(link, real);
                File.WriteAllText(existing, "keep");
                object request = new { candidate = ParsedCandidate("GET", "http://127.0.0.1:9/" + CodeCanary) };
                (string Path, string Error)[] refusals =
                [
                    ("relative.py", "InvalidPath"),
                    (Path.Join(root, "sub", "..", "dots.py"), "InvalidPath"),
                    (@"\\192.0.2.1\share\network.py", "InvalidPath"),
                    (@"\\.\" + Path.Join(root, "device.py"), "InvalidPath"),
                    (@"\\?\" + Path.Join(root, "verbatim.py"), "InvalidPath"),
                    (Path.Join(root, "NUL.py"), "InvalidPath"),
                    (Path.Join(root, "CON.py"), "InvalidPath"),
                    (Path.Join(root, "line\r\nbreak.py"), "InvalidPath"),
                    (Path.Join(root, "nul\0name.py"), "InvalidPath"),
                    (Path.Join(link, "linked.py"), "InvalidPath"),
                    (existing, "DestinationExists"),
                ];
                string[] before = Directory.GetFileSystemEntries(root).Order(StringComparer.Ordinal).ToArray();
                try
                {
                    int index = 0;
                    foreach ((string path, string error) in refusals)
                    {
                        CallToolResult reply = Complete(client.CallToolAsync(
                            CodeTool, CodeArguments(request, "python", path, "path-" + index++)).AsTask());

                        AssertCodeRefusal(reply, error);
                    }

                    Assert.DoesNotContain(
                        fixture.Host.Runtime.GetOperations(),
                        operation => operation.Action == AgentDataApplication.ExportRequestCodeKind);
                    Assert.Equal(before, Directory.GetFileSystemEntries(root).Order(StringComparer.Ordinal));
                    Assert.Empty(Directory.GetFileSystemEntries(real));
                    Assert.Equal("keep", File.ReadAllText(existing));
                }
                finally
                {
                    Links.Remove(link);
                }
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ACodeFileThatAppearsBeforePublication_IsNeverReplaced(bool headless)
        {
            WithPreviewHost(headless, false, false, fixture =>
            {
                var client = fixture.Client;
                var runtime = fixture.Host.Runtime;
                string output = Path.Join(fixture.Directory, "late.cs");
                object request = new { candidate = ParsedCandidate("GET", "http://127.0.0.1:9/late") };

                JsonElement requested = RequestConfirmation(
                    client, CodeTool, CodeArguments(request, "csharp", output, "late"));
                Guid operation = requested.GetProperty("id").GetGuid();
                File.WriteAllText(output, "human file");
                ConfirmThroughClient(client, requested, accept: true);
                Finish(runtime.WaitForCompletionAsync(fixture.Owner, operation));

                Assert.Equal(AgentOperationState.SourceChanged, runtime.GetOperation(fixture.Owner, operation).State);
                Assert.Equal("human file", File.ReadAllText(output));
                Assert.DoesNotContain(
                    Directory.GetFileSystemEntries(fixture.Directory),
                    entry => Path.GetFileName(entry).StartsWith(".xmat-", StringComparison.Ordinal));
            });
        }

        [Theory]
        [InlineData(false, "junction", false)]
        [InlineData(true, "junction", false)]
        [InlineData(false, "junction", true)]
        [InlineData(true, "junction", true)]
        [InlineData(false, "folder", false)]
        [InlineData(true, "folder", false)]
        [InlineData(false, "folder", true)]
        [InlineData(true, "folder", true)]
        public void ADestinationReplacedBeforePublication_IsNeverWrittenTo(
            bool headless, string replacement, bool approved)
        {
            WithPreviewHost(headless, false, false, fixture =>
            {
                var client = fixture.Client;
                var runtime = fixture.Host.Runtime;
                string folder = Path.Join(fixture.Directory, "approved");
                string moved = Path.Join(fixture.Directory, "moved");
                string elsewhere = Path.Join(fixture.Directory, "elsewhere");
                Directory.CreateDirectory(folder);
                Directory.CreateDirectory(elsewhere);
                string output = Path.Join(folder, "swapped.py");
                object request = new { candidate = ParsedCandidate("GET", "http://127.0.0.1:9/swapped") };
                string replaced = null;
                void Replace(string destination)
                {
                    Directory.Move(folder, moved);
                    if (replacement == "junction")
                    {
                        Links.Junction(folder, elsewhere);
                    }
                    else
                    {
                        Directory.CreateDirectory(folder);
                    }

                    replaced = destination;
                }

                JsonElement requested = RequestConfirmation(client, CodeTool, CodeArguments(
                    request, "python", output, "swapped-" + replacement + (approved ? "-approved" : "-pending")));
                Guid operation = requested.GetProperty("id").GetGuid();
                Assert.Contains(output, runtime.GetApprovalDetails(operation), StringComparison.Ordinal);
                if (approved)
                {
                    CodeExports(fixture.Host).BeforeCodePublication = Replace;
                }
                else
                {
                    Replace(output);
                }

                try
                {
                    ConfirmThroughClient(client, requested, accept: true);
                    Finish(runtime.WaitForCompletionAsync(fixture.Owner, operation));

                    Assert.Equal(output, replaced);
                    Assert.Equal(
                        AgentOperationState.SourceChanged, runtime.GetOperation(fixture.Owner, operation).State);
                    Assert.Empty(Directory.GetFileSystemEntries(moved));
                    Assert.Empty(Directory.GetFileSystemEntries(elsewhere));
                    Assert.Empty(Directory.GetFileSystemEntries(folder));
                }
                finally
                {
                    if (Directory.Exists(folder) && File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
                    {
                        Links.Remove(folder);
                    }
                }
            });
        }

        [Theory]
        [InlineData(false, "change")]
        [InlineData(true, "change")]
        [InlineData(false, "replace")]
        [InlineData(true, "replace")]
        public void ARecordsCode_ComesFromItsSnapshot_NotFromTheLiveRecord(bool headless, string later)
        {
            WithPreviewHost(headless, false, true, fixture =>
            {
                var client = fixture.Client;
                var runtime = fixture.Host.Runtime;
                var resultId = RunData(
                    client, fixture.Host, fixture.Owner, fixture.Source, "WebProxy", false, "code-snapshot");
                var snapshotId = DataPage(client, resultId).GetProperty("snapshotId").GetGuid();
                object record = new
                {
                    projectedRecord = new
                    {
                        resultId, rowOffset = 0, expectedSourceId = fixture.Source, expectedSnapshotId = snapshotId,
                    },
                };
                string exported = Path.Join(fixture.Directory, "snapshot-" + later + ".ps1");
                IDatabase original = fixture.Model.ActiveDatabase;
                using var replacement = CaptureInvestigationTestData.WebDatabase();
                IDataTable live = later == "change"
                    ? original.TableByName(Web.TableName)
                    : replacement.TableByName(Web.TableName);
                long updated = 0;
                live.RowUpdated += (_, rows) => updated += rows;

                JsonElement requested = RequestConfirmation(
                    client, CodeTool, CodeArguments(record, "powershell", exported, "snapshot-" + later));
                Guid operation = requested.GetProperty("id").GetGuid();
                if (later == "replace")
                {
                    CaptureInvestigationTestData.AddWeb(replacement, 1, host: "127.0.0.1");
                }

                live.UpdateRow(1, LaterRecord());
                Assert.Equal(1L, updated);
                try
                {
                    if (later == "replace")
                    {
                        fixture.Model.ActiveDatabase = replacement;
                    }

                    ConfirmThroughClient(client, requested, accept: true);
                    Finish(runtime.WaitForCompletionAsync(fixture.Owner, operation));

                    Assert.Equal(AgentOperationState.Succeeded, runtime.GetOperation(fixture.Owner, operation).State);
                    string code = File.ReadAllText(exported);
                    string secret = CaptureInvestigationTestData.Secret;
                    Assert.Contains("Authorization", code, StringComparison.Ordinal);
                    Assert.Contains(secret, code, StringComparison.Ordinal);
                    Assert.Contains(
                        Convert.ToBase64String(Encoding.UTF8.GetBytes(secret)), code, StringComparison.Ordinal);
                    Assert.DoesNotContain(LaterCanary, code, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain(
                        Convert.ToBase64String(Encoding.UTF8.GetBytes(LaterCanary)), code, StringComparison.Ordinal);
                }
                finally
                {
                    fixture.Model.ActiveDatabase = original;
                }
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ARecordWithoutRawExportAuthority_IsRefusedBeforeAnyApproval(bool headless)
        {
            WithPreviewHost(headless, false, false, fixture =>
            {
                var client = fixture.Client;
                var resultId = RunData(
                    client, fixture.Host, fixture.Owner, fixture.Source, "WebProxy", false, "code-redacted");
                var snapshotId = DataPage(client, resultId).GetProperty("snapshotId").GetGuid();
                object record = new
                {
                    projectedRecord = new
                    {
                        resultId, rowOffset = 0, expectedSourceId = fixture.Source, expectedSnapshotId = snapshotId,
                    },
                };
                string output = Path.Join(fixture.Directory, "redacted.ps1");

                CallToolResult refused = Complete(client.CallToolAsync(
                    CodeTool, CodeArguments(record, "powershell", output, "redacted")).AsTask());

                AssertCodeRefusal(refused, "PermissionDenied");
                Assert.DoesNotContain(
                    fixture.Host.Runtime.GetOperations(),
                    operation => operation.Action == AgentDataApplication.ExportRequestCodeKind);
                Assert.False(File.Exists(output));
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ARecordThatIsNotTheOneExpected_IsRefusedBeforeAnyApproval(bool headless)
        {
            WithPreviewHost(headless, false, true, fixture =>
            {
                var client = fixture.Client;
                var resultId = RunData(
                    client, fixture.Host, fixture.Owner, fixture.Source, "WebProxy", false, "code-expected");
                var snapshotId = DataPage(client, resultId).GetProperty("snapshotId").GetGuid();
                object Record(Guid snapshot, int row) => new
                {
                    projectedRecord = new
                    {
                        resultId, rowOffset = row, expectedSourceId = fixture.Source, expectedSnapshotId = snapshot,
                    },
                };
                object withText = new
                {
                    projectedRecord = new
                    {
                        resultId, rowOffset = 0, expectedSourceId = fixture.Source, expectedSnapshotId = snapshotId,
                        headers = new[] { new { name = "Authorization", value = CodeCanary } },
                    },
                };
                object withCandidate = new
                {
                    candidate = ParsedCandidate("GET", "http://127.0.0.1:9/" + CodeCanary),
                    projectedRecord = new
                    {
                        resultId, rowOffset = 0, expectedSourceId = fixture.Source, expectedSnapshotId = snapshotId,
                    },
                };
                (object Request, string Error)[] refusals =
                [
                    (Record(Guid.NewGuid(), 0), "SourceChanged"),
                    (Record(snapshotId, 99), "OperationNotFound"),
                    (withText, "InvalidRequest"),
                    (withCandidate, "InvalidRequest"),
                ];

                int index = 0;
                foreach ((object request, string error) in refusals)
                {
                    string output = Path.Join(fixture.Directory, "record-" + index + ".py");
                    CallToolResult refused = Complete(client.CallToolAsync(
                        CodeTool, CodeArguments(request, "python", output, "record-" + index++)).AsTask());

                    AssertCodeRefusal(refused, error);
                    Assert.False(File.Exists(output));
                }

                Assert.DoesNotContain(
                    fixture.Host.Runtime.GetOperations(),
                    operation => operation.Action == AgentDataApplication.ExportRequestCodeKind);
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ARecordBecomesCode_OnlyWithRawExportAuthority_AndRevocationWritesNothing(bool headless)
        {
            WithPreviewHost(headless, false, true, fixture =>
            {
                var client = fixture.Client;
                var runtime = fixture.Host.Runtime;
                var resultId = RunData(
                    client, fixture.Host, fixture.Owner, fixture.Source, "WebProxy", false, "code-record");
                var snapshotId = DataPage(client, resultId).GetProperty("snapshotId").GetGuid();
                object record = new
                {
                    projectedRecord = new
                    {
                        resultId, rowOffset = 0, expectedSourceId = fixture.Source, expectedSnapshotId = snapshotId,
                    },
                };
                string exported = Path.Join(fixture.Directory, "record.ps1");
                string revoked = Path.Join(fixture.Directory, "revoked.ps1");
                string denied = Path.Join(fixture.Directory, "denied.ps1");

                JsonElement requested = RequestConfirmation(
                    client, CodeTool, CodeArguments(record, "powershell", exported, "record"));
                Guid operation = requested.GetProperty("id").GetGuid();
                string details = runtime.GetApprovalDetails(operation);
                ConfirmThroughClient(client, requested, accept: true);
                Finish(runtime.WaitForCompletionAsync(fixture.Owner, operation));

                Assert.Equal(AgentOperationState.Succeeded, runtime.GetOperation(fixture.Owner, operation).State);
                JsonElement receipt = runtime.GetResult(fixture.Owner, operation);
                string secret = CaptureInvestigationTestData.Secret;
                Assert.Contains(secret, File.ReadAllText(exported), StringComparison.Ordinal);
                Assert.DoesNotContain(
                    secret, requested.GetRawText() + receipt.GetRawText() + details, StringComparison.Ordinal);

                JsonElement pending = RequestConfirmation(
                    client, CodeTool, CodeArguments(record, "powershell", revoked, "revoked"));
                Guid pendingId = pending.GetProperty("id").GetGuid();
                var redacted = fixture.Policy.Current.Settings with { DataSharing = AgentDataSharing.Redacted };
                Complete(fixture.Policy.SaveAsync(redacted, redacted.Revision));
                Finish(fixture.Host.SynchronizePolicyAsync());
                _ = runtime.Approve(pendingId);
                Finish(runtime.WaitForCompletionAsync(fixture.Owner, pendingId));

                Assert.NotEqual(AgentOperationState.Succeeded, runtime.GetOperation(fixture.Owner, pendingId).State);
                Assert.False(File.Exists(revoked));
                CallToolResult refused = Complete(client.CallToolAsync(
                    CodeTool, CodeArguments(record, "powershell", denied, "denied")).AsTask());
                AssertCodeRefusal(refused, "PermissionDenied");
                Assert.False(File.Exists(denied));
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AnIncludeTemplate_BecomesCodeOfItsResolvedBytes(bool headless)
        {
            WithPreviewHost(headless, false, false, fixture =>
            {
                var client = fixture.Client;
                string held = Path.Join(fixture.Directory, "xmat-code-include.bin");
                byte[] part = [0, 1, 2, 0xFF];
                object request = new
                {
                    candidate = new
                    {
                        parsed = new
                        {
                            method = "POST",
                            url = "http://127.0.0.1:9/upload",
                            headers = Array.Empty<object>(),
                            body = new
                            {
                                encoding = "includeTemplate",
                                value = "a" + IncludeTestSupport.Token(held) + "b",
                                includes = new[] { IncludeEntry(held, part) },
                            },
                        },
                    },
                };
                string output = Path.Join(fixture.Directory, "include.py");

                JsonElement requested = RequestConfirmation(
                    client, CodeTool, CodeArguments(request, "python", output, "include"));
                ConfirmThroughClient(client, requested, accept: true);
                Guid operation = requested.GetProperty("id").GetGuid();
                Finish(fixture.Host.Runtime.WaitForCompletionAsync(fixture.Owner, operation));

                string code = File.ReadAllText(output);
                byte[] resolved = IncludeTestSupport.Concat("a"u8.ToArray(), part, "b"u8.ToArray());
                Assert.Contains(Convert.ToBase64String(resolved), code, StringComparison.Ordinal);
                Assert.DoesNotContain("INCLUDE", code, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("xmat-code-include", code, StringComparison.OrdinalIgnoreCase);
                Assert.False(File.Exists(held));
            });
        }

        private static Dictionary<string, object> CodeArguments(
            object request, string language, string outputPath, string key) =>
            new()
            {
                ["request"] = request,
                ["language"] = language,
                ["outputPath"] = outputPath,
                ["idempotencyKey"] = key,
            };

        private static AgentDataApplication CodeExports(AgentAccessHost host) =>
            (AgentDataApplication)typeof(AgentAccessHost)
                .GetField("_data", BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(host);

        private static IFieldValue[] LaterRecord() =>
        [
            new FieldValue<string>(Web.FieldKey_RequestPath, "/" + LaterCanary),
            new FieldValue<string>(
                Web.FieldKey_RequestLineAndHeaders,
                $"GET /{LaterCanary} HTTP/1.1\r\nHost: 127.0.0.1\r\nAuthorization: {LaterCanary}\r\n\r\n"),
            new FieldValue<string>(
                Web.FieldKey_RequestBody, Convert.ToBase64String(Encoding.UTF8.GetBytes(LaterCanary))),
        ];

        private static void AssertCodeRefusal(
            CallToolResult reply, string error, string code = null, string reason = null)
        {
            Assert.True(reply.IsError);
            JsonElement content = Payload(reply);
            Assert.Equal(error, content.GetProperty("error").GetString());
            Assert.Equal(code, content.TryGetProperty("code", out JsonElement given) ? given.GetString() : null);
            Assert.Equal(reason, content.TryGetProperty("reason", out JsonElement why) ? why.GetString() : null);
            Assert.DoesNotContain(CodeCanary, content.GetRawText(), StringComparison.OrdinalIgnoreCase);
        }
    }
}
