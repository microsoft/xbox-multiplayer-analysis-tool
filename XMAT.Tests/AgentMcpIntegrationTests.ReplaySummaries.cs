// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using XMAT.AgentAccess;
using XMAT.Cli;
using XMAT.Models;
using XMAT.Operations;
using XMAT.Operations.Replay;
using XMAT.SharedInterfaces;
using XMAT.Tests.Cli;

namespace XMAT.Tests
{
    // xmat_open_replay_summary reads an xmat replay or compose summary.json only after confirming the exact admitted file,
    // keeps its rows as a connection-owned ReplayResults result and bounds every reply as the transport writes it.
    public partial class AgentMcpIntegrationTests
    {
        private const string SummaryTool = "xmat_open_replay_summary";
        private const string SummaryCanary = "XMATREPLAYSUMMARYCANARY29";

        // Fits a completed receipt, not a pending confirmation (SummaryPagesFitASmallReplyBoundAsTheTransportWritesThem).
        private const int WithdrawingBound = 2048;

        [Theory]
        [InlineData(false, false, true)]
        [InlineData(false, true, false)]
        [InlineData(true, false, false)]
        [InlineData(true, true, true)]
        public void ReplaySummaryOpensOnlyTheConfirmedFileAndPagesItsNormalizedRows(bool headless, bool fullControl, bool complete)
        {
            WithReplaySummaryHost(headless, fullControl, complete, (host, owner, client, directory, _) =>
            {
                var tool = Complete(client.ListToolsAsync().AsTask()).Single(item => item.Name == SummaryTool).ProtocolTool;
                Assert.True(tool.Annotations.ReadOnlyHint);
                Assert.False(tool.Annotations.DestructiveHint);
                Assert.True(tool.Annotations.IdempotentHint);
                Assert.True(tool.Annotations.OpenWorldHint);
                var path = WriteReplaySummary(directory, "summary.json", 150);
                var bytes = File.ReadAllBytes(path);
                Assert.Equal("InvalidPath", SummaryError(SummaryCall(client, SummaryTool, SummaryArguments("summary.json", "relative"))));
                Assert.Equal("InvalidPath", SummaryError(SummaryCall(client, SummaryTool,
                    SummaryArguments(Path.ChangeExtension(path, ".txt"), "text"))));

                // Nothing is read before the exact admitted file is confirmed; a retry is the same operation.
                var arguments = SummaryArguments(path, "open-summary");
                var requested = RequestConfirmation(client, SummaryTool, arguments);
                var operation = requested.GetProperty("id").GetGuid();
                var details = host.Runtime.GetApprovalDetails(operation);
                Assert.Contains("summary.json", details, StringComparison.Ordinal);
                Assert.Contains(bytes.Length.ToString(CultureInfo.InvariantCulture), details, StringComparison.Ordinal);
                Assert.Contains(Convert.ToHexString(SHA256.HashData(bytes)), details, StringComparison.Ordinal);
                Assert.Empty(host.Runtime.GetOwnedResources());
                Assert.Equal(operation, Payload(SummaryCall(client, SummaryTool, arguments)).GetProperty("id").GetGuid());
                ConfirmThroughClient(client, requested, accept: true);
                Finish(host.Runtime.WaitForCompletionAsync(owner, operation));
                var status = host.Runtime.GetOperation(owner, operation);
                Assert.Equal(AgentOperationState.Succeeded, status.State);
                var receipt = SummaryResult(client, operation);
                var inputId = receipt.GetProperty("inputId").GetGuid();
                var resultId = receipt.GetProperty("resultId").GetGuid();
                Assert.Equal(
                    new[]
                    {
                        new AgentPermission(AgentCapability.FileRead, AgentScope.InputFile(inputId)),
                        new AgentPermission(AgentCapability.SummaryRead, AgentScope.InputFile(inputId)),
                    },
                    status.Requirements);
                Assert.Equal(
                    ("replaySummary", 150, "cliSummary"),
                    (receipt.GetProperty("kind").GetString(), receipt.GetProperty("rowCount").GetInt32(),
                        receipt.GetProperty("evidence").GetString()));
                Assert.Equal(operation, Payload(SummaryCall(client, SummaryTool, arguments)).GetProperty("id").GetGuid());

                // Its rows, in pages that the session's limits bound, in the file's order.
                var ordinals = new List<int>();
                var states = new List<string>();
                string cursor = null;
                string firstCursor = null;
                var pages = 0;
                do
                {
                    var page = SummaryPage(client, resultId, cursor);
                    pages++;
                    Assert.Equal(
                        ("replaySummary", "inputFile", inputId, "ReplayResults", 150),
                        (page.GetProperty("kind").GetString(), page.GetProperty("origin").GetProperty("kind").GetString(),
                            page.GetProperty("origin").GetProperty("inputId").GetGuid(), page.GetProperty("section").GetString(),
                            page.GetProperty("totalCount").GetInt32()));
                    foreach (var row in page.GetProperty("rows").EnumerateArray())
                    {
                        ordinals.Add(row.GetProperty("ordinal").GetInt32());
                        states.Add(row.GetProperty("verification").GetProperty("state").GetString());
                        Assert.Equal(("cliSummary", "direct"), (row.GetProperty("evidence").GetString(), row.GetProperty("transport").GetString()));
                        Assert.False(row.TryGetProperty("recordId", out var _));
                    }
                    cursor = page.GetProperty("hasMore").GetBoolean() ? page.GetProperty("nextCursor").GetString() : null;
                    firstCursor ??= cursor;
                } while (cursor != null);
                Assert.True(pages > 1);
                Assert.Equal(Enumerable.Range(1, 150), ordinals);
                Assert.Equal(Enumerable.Range(1, 150).Select(id => id % 4 == 0 ? "mismatch" : "match"), states);

                // Its cursor is for its own section; another section, a changed cursor and another session find nothing.
                Assert.Equal("OperationNotFound", SummaryError(SummaryCall(client, "xmat_get_data_page",
                    new() { ["resultId"] = resultId, ["section"] = "Records", ["cursor"] = firstCursor })));
                Assert.Equal("OperationNotFound", SummaryError(SummaryCall(client, "xmat_get_data_page",
                    new() { ["resultId"] = resultId, ["section"] = "ReplayResults", ["cursor"] = "A" + firstCursor })));
                Assert.Equal("OperationNotFound", SummaryError(SummaryCall(client, "xmat_get_data_details",
                    new() { ["resultId"] = resultId, ["kind"] = "Record", ["itemId"] = 1 })));
                var other = Complete(Connect(host, "replay summary borrower"));
                try
                {
                    Assert.Equal("OperationNotFound", SummaryError(SummaryCall(other, "xmat_get_data_page",
                        new() { ["resultId"] = resultId, ["section"] = "ReplayResults" })));
                    Assert.Equal("OperationNotFound", SummaryError(SummaryCall(other, "xmat_release_data_result",
                        new() { ["resultId"] = resultId })));
                }
                finally
                {
                    Finish(other.DisposeAsync().AsTask());
                }

                var released = Payload(SummaryCall(client, "xmat_release_data_result", new() { ["resultId"] = resultId }));
                Assert.Equal((resultId, true), (released.GetProperty("resultId").GetGuid(), released.GetProperty("released").GetBoolean()));
                Assert.Equal("OperationNotFound", SummaryError(SummaryCall(client, "xmat_get_data_page",
                    new() { ["resultId"] = resultId, ["section"] = "ReplayResults" })));
                Assert.Empty(host.Runtime.GetOwnedResources());
                Assert.Equal(bytes, File.ReadAllBytes(path));
            });
        }

        // Declining reads nothing; bytes changed after admission are never read; a non-summary or contradictory file is
        // refused with its fixed code, never its text; an oversize one is refused before anything is asked.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ReplaySummaryIsReadOnlyFromTheConfirmedFileAndRefusedWithoutItsText(bool headless)
        {
            WithReplaySummaryHost(headless, true, false, (host, owner, client, directory, _) =>
            {
                var path = WriteReplaySummary(directory, "summary.json", 3);
                var declined = RequestConfirmation(client, SummaryTool, SummaryArguments(path, "declined"));
                ConfirmThroughClient(client, declined, accept: false);
                var declinedId = declined.GetProperty("id").GetGuid();
                Finish(host.Runtime.WaitForCompletionAsync(owner, declinedId));
                Assert.Equal(AgentOperationState.Denied, host.Runtime.GetOperation(owner, declinedId).State);
                Assert.Empty(host.Runtime.GetOwnedResources());

                Dictionary<string, object> changedArguments = SummaryArguments(path, "changed");
                var changed = RequestConfirmation(client, SummaryTool, changedArguments);
                Guid changedInput = Assert.Single(host.GetInputFiles(), input =>
                    input.Kind == CaptureInputKind.ReplaySummary &&
                    input.FileName == "summary.json").Id;
                WriteReplaySummary(directory, "summary.json", 4);
                Assert.Equal("LimitExceeded", SummaryError(SummaryCall(
                    client, SummaryTool, SummaryArguments(path, "changed-readmit"))));
                Guid replacementInput = Assert.Single(host.GetInputFiles(), input =>
                    input.Kind == CaptureInputKind.ReplaySummary &&
                    input.FileName == "summary.json").Id;
                Assert.NotEqual(changedInput, replacementInput);
                ConfirmThroughClient(client, changed, accept: true);
                var changedId = changed.GetProperty("id").GetGuid();
                Finish(host.Runtime.WaitForCompletionAsync(owner, changedId));
                AgentOperationSnapshot changedState = host.Runtime.GetOperation(owner, changedId);
                Assert.Equal(AgentOperationState.SourceChanged, changedState.State);
                Assert.False(changedState.HasResult);
                Assert.Equal(AgentAccessError.ResultUnavailable,
                    Assert.Throws<AgentAccessException>(() => host.Runtime.GetResult(owner, changedId)).Error);
                int admittedAfterChange = host.GetInputFiles().Count;
                Assert.Equal(changedId, Payload(SummaryCall(
                    client, SummaryTool, changedArguments)).GetProperty("id").GetGuid());
                Assert.Equal(admittedAfterChange, host.GetInputFiles().Count);
                Assert.Empty(host.Runtime.GetOwnedResources());

                foreach (var (name, content, code) in new[]
                {
                    ("other.json", "{\"schema\":\"other/1\",\"note\":\"" + SummaryCanary + "\"}", ReplaySummaryReader.UnsupportedCode),
                    ("broken.json", "{\"schema\":\"xmat-replay/1\",\"command\":\"replay\",\"" + SummaryCanary + "\":",
                        ReplaySummaryReader.InvalidCode),
                    ("rules.json", "{\"version\":4,\"rules\":[]}", ReplaySummaryReader.UnsupportedCode),
                })
                {
                    var file = Path.Join(directory, name);
                    File.WriteAllText(file, content);
                    var (error, refusal) = Refused(client, host, owner, file, name);
                    Assert.Equal(AgentAccessError.InvalidRequest, error);
                    Assert.Equal(
                        ("InvalidRequest", code),
                        (refusal.GetProperty("error").GetString(), refusal.GetProperty("code").GetString()));
                }
                Assert.DoesNotContain(host.GetInputFiles(), input =>
                    input.Kind is CaptureInputKind.AutoResponderRules or CaptureInputKind.AutoResponderFarx);

                var (crowdedError, crowded) = Refused(
                    client, host, owner, WriteReplaySummary(directory, "crowded.json", ReplaySummaryReader.MaximumRows + 1), "crowded");
                Assert.Equal(AgentAccessError.LimitExceeded, crowdedError);
                Assert.False(crowded.TryGetProperty("code", out var _));

                var oversized = Path.Join(directory, "oversized.json");
                using (var file = File.Create(oversized))
                    file.SetLength(ReplaySummaryReader.MaximumInputBytes + 1);
                Assert.Equal("LimitExceeded", SummaryError(SummaryCall(client, SummaryTool, SummaryArguments(oversized, "oversized"))));
                Assert.DoesNotContain(host.Runtime.GetOperations(), item => item.Action == "data.open_replay_summary" &&
                    item.State == AgentOperationState.AwaitingApproval);

                // A file name in any script is named as it is, within a reply that fits.
                const string Named = "\u96ea\u6458\u8981.json";
                var named = RequestConfirmation(client, SummaryTool, SummaryArguments(WriteReplaySummary(directory, Named, 1), "named"));
                Assert.Contains(Named, host.Runtime.GetApprovalDetails(named.GetProperty("id").GetGuid()), StringComparison.Ordinal);
                ConfirmThroughClient(client, named, accept: false);
                Assert.Empty(host.Runtime.GetOwnedResources());
            });
        }

        // The form also gives the file's size and hash and says that automation may accept it.
        [Fact]
        public void ReplaySummaryFormConfirmationNamesTheFileAndDefaultsToDecline()
        {
            var answers = new Queue<string>(new[] { "decline", "accept" });
            var prompts = new List<ElicitRequestParams>();
            var options = new McpClientOptions
            {
                Capabilities = new() { Elicitation = new() { Form = new() } },
                Handlers = new()
                {
                    ElicitationHandler = (request, _) =>
                    {
                        lock (prompts)
                            prompts.Add(request);
                        var action = answers.Dequeue();
                        return ValueTask.FromResult(new ElicitResult
                        {
                            Action = action,
                            Content = action == "accept"
                                ? new Dictionary<string, JsonElement> { ["accept"] = AgentJson.Encode(true) }
                                : null
                        });
                    }
                }
            };
            WithReplaySummaryHost(false, false, true, (host, owner, client, directory, _) =>
            {
                var path = WriteReplaySummary(directory, "summary.json", 2);
                var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
                var declined = Payload(SummaryCall(client, SummaryTool, SummaryArguments(path, "form-declined"))).GetProperty("id").GetGuid();
                Finish(host.Runtime.WaitForCompletionAsync(owner, declined));
                Assert.Equal(AgentOperationState.Denied, host.Runtime.GetOperation(owner, declined).State);
                Assert.Empty(host.Runtime.GetOwnedResources());
                var accepted = Payload(SummaryCall(client, SummaryTool, SummaryArguments(path, "form-accepted"))).GetProperty("id").GetGuid();
                Finish(host.Runtime.WaitForCompletionAsync(owner, accepted));
                Assert.Equal(AgentOperationState.Succeeded, host.Runtime.GetOperation(owner, accepted).State);
                Assert.Equal(2, prompts.Count);
                Assert.All(prompts, prompt =>
                {
                    Assert.Contains("summary.json", prompt.Message, StringComparison.Ordinal);
                    Assert.Contains(hash, prompt.Message, StringComparison.Ordinal);
                    Assert.Contains("automation", prompt.Message, StringComparison.Ordinal);
                    Assert.Contains("accept", prompt.RequestedSchema.Required);
                    var accept = Assert.IsType<ElicitRequestParams.BooleanSchema>(prompt.RequestedSchema.Properties["accept"]);
                    Assert.False(accept.Default);
                });
            }, options);
        }

        // A capture result has no replay results, and a summary is no capture result.
        [Fact]
        public void ReplaySummariesShareTheSessionsResultCountAndEndWithItsPolicyAndConnection()
        {
            WithReplaySummaryHost(false, true, true, (host, owner, client, directory, policy) =>
            {
                var source = Complete(host.GetSourcesAsync()).Single().Id;
                var capture = RunData(client, host, owner, source, "WebProxy", false, "capture");
                var path = WriteReplaySummary(directory, "summary.json", 2);
                var summaries = Enumerable.Range(1, 3).Select(index => OpenSummary(client, host, owner, path, "summary-" + index)).ToArray();
                var fifth = RequestConfirmation(client, SummaryTool, SummaryArguments(path, "fifth"));
                ConfirmThroughClient(client, fifth, accept: true);
                var fifthId = fifth.GetProperty("id").GetGuid();
                Finish(host.Runtime.WaitForCompletionAsync(owner, fifthId));
                Assert.Equal(AgentAccessError.LimitExceeded, host.Runtime.GetOperation(owner, fifthId).Error);

                Assert.Equal("InvalidRequest", SummaryError(SummaryCall(client, "xmat_get_data_page",
                    new() { ["resultId"] = capture, ["section"] = "ReplayResults" })));
                Assert.Equal("OperationNotFound", SummaryError(SummaryCall(client, "xmat_get_data_page",
                    new() { ["resultId"] = summaries[0], ["section"] = "Records" })));
                Assert.Equal(2, SummaryPage(client, summaries[0]).GetProperty("rows").GetArrayLength());
                Assert.False(SummaryCall(client, "xmat_release_data_result", new() { ["resultId"] = capture }).IsError ?? false);
                var fourth = OpenSummary(client, host, owner, path, "after-release");
                Assert.Equal(4, host.Runtime.GetOwnedResources().Count);

                Complete(policy.SaveAsync(new()
                {
                    Enabled = true,
                    Actions = AgentActionAccess.FullControl,
                    DataSharing = AgentDataSharing.Redacted,
                }, policy.Current.Settings.Revision));
                Finish(host.SynchronizePolicyAsync());
                CaptureDeviceTestData.PumpUntil(() => host.Runtime.GetOwnedResources().Count == 0);
                Assert.Equal("OperationNotFound", SummaryError(SummaryCall(client, "xmat_get_data_page",
                    new() { ["resultId"] = fourth, ["section"] = "ReplayResults" })));

                var reader = Complete(Connect(host, "disconnecting summary reader"));
                var disposed = false;
                try
                {
                    Complete(reader.CallToolAsync("xmat_get_session").AsTask());
                    var readerSession = host.FindSession(host.Runtime.GetSessions()
                        .Single(item => item.DeclaredClientName == "disconnecting summary reader").Id);
                    OpenSummary(reader, host, readerSession, path, "before-disconnect");
                    Assert.Single(host.Runtime.GetOwnedResources());
                    Finish(reader.DisposeAsync().AsTask());
                    disposed = true;
                    CaptureDeviceTestData.PumpUntil(() => host.Runtime.GetOwnedResources().Count == 0);
                }
                finally
                {
                    if (!disposed)
                        Finish(reader.DisposeAsync().AsTask());
                }
            });
        }

        // Counted as written, with the request's own correlation ID: a page that fits is sent, else LimitExceeded with that
        // ID; if not even that fits, nothing is sent, the connection ends and what the session owned is released.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ReplaySummaryRepliesAreBoundedAsTheTransportWritesThem(bool headless)
        {
            WithReplaySummaryHost(headless, true, true, (host, owner, client, directory, _) =>
            {
                var resultId = OpenSummary(client, host, owner, WriteReplaySummary(directory, "summary.json", 40), "bounded");
                var ceiling = host.Runtime.GetSession(owner).Limits.ResponseBytes;

                var sent = Complete(SummaryPageRequest(client, resultId, new RequestId("page")));
                var page = JsonSerializer.Deserialize<CallToolResult>(sent.Result, McpJsonUtilities.DefaultOptions);
                Assert.False(page.IsError ?? false);
                Assert.Equal(40, Assert.IsType<JsonElement>(page.StructuredContent).GetProperty("rows").GetArrayLength());
                Assert.True(JsonSerializer.SerializeToUtf8Bytes<JsonRpcMessage>(sent, McpJsonUtilities.DefaultOptions).Length < ceiling);

                var longId = new RequestId(new string('i', ceiling - 600));
                var limited = Complete(SummaryPageRequest(client, resultId, longId));
                Assert.Equal(longId, limited.Id);
                var refused = JsonSerializer.Deserialize<CallToolResult>(limited.Result, McpJsonUtilities.DefaultOptions);
                Assert.True(refused.IsError);
                Assert.Equal("LimitExceeded", Assert.IsType<JsonElement>(refused.StructuredContent).GetProperty("error").GetString());
                Assert.Single(host.Runtime.GetOwnedResources());

                var unanswerable = SummaryPageRequest(client, resultId, new RequestId(new string('c', ceiling)));
                CaptureDeviceTestData.PumpUntil(() => unanswerable.IsCompleted);
                Assert.True(unanswerable.IsFaulted || unanswerable.IsCanceled);
                CaptureDeviceTestData.PumpUntil(() => host.Runtime.GetOwnedResources().Count == 0);
                Assert.DoesNotContain(host.Runtime.GetSessions(), session =>
                    session.Id == owner.Id && session.State == AgentSessionState.Connected);
            });
        }

        // At most the session's response bytes and 1 MiB, counting the ID, escapes, the text duplicate and server metadata.
        // A page made before its request is known keeps room for any unescaped ID of up to 128 characters.
        [Fact]
        public void ReplySummaryBoundCountsEveryByteThatTheTransportWrites()
        {
            Assert.Equal(64 * 1024, AgentReplyLimit.Ceiling(64 * 1024));
            Assert.Equal(300, AgentReplyLimit.Ceiling(300));
            Assert.Equal(1024 * 1024, AgentReplyLimit.Ceiling(int.MaxValue));

            var content = AgentJson.Encode(new { value = "\u96ea\"" + new string('v', 100) });
            var reply = AgentReplyLimit.Reply(content);
            Assert.Equal(content.GetRawText(), Assert.Single(reply.Content.OfType<TextContentBlock>()).Text);
            static long Escaped(string value) =>
                Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(value, McpJsonUtilities.DefaultOptions));
            var plain = AgentReplyLimit.WireBytes(reply, new RequestId("aaaa"));
            Assert.Equal(
                plain - Escaped("aaaa") + Escaped("\u96ea\u96ea\u96ea\u96ea"),
                AgentReplyLimit.WireBytes(reply, new RequestId("\u96ea\u96ea\u96ea\u96ea")));
            Assert.True(plain - AgentReplyLimit.WireBytes(new CallToolResult { StructuredContent = content }, new RequestId("aaaa")) >=
                Escaped(content.GetRawText()));
            Assert.True(AgentReplyLimit.WireBytes(reply, new RequestId("aaaa"), AgentReplyLimit.ReserveServerInfo) >
                plain + Escaped(AgentReplyLimit.ReserveServerInfo.Name));

            var reserved = checked((int)AgentReplyLimit.WireBytes(reply, AgentReplyLimit.ReserveId, AgentReplyLimit.ReserveServerInfo));
            Assert.True(AgentReplyLimit.Fits(content, reserved));
            Assert.False(AgentReplyLimit.Fits(content, reserved - 1));
            Assert.True(AgentReplyLimit.WireBytes(reply, new RequestId(new string('i', AgentReplyLimit.CorrelationReserveBytes)),
                AgentReplyLimit.ReserveServerInfo) <= reserved);
            Assert.True(AgentReplyLimit.WireBytes(reply, new RequestId(long.MaxValue), AgentReplyLimit.ReserveServerInfo) <= reserved);
        }

        [Fact]
        public void LegacyHostsHaveNoReplaySummaryTool()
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
                    Assert.DoesNotContain(Complete(client.ListToolsAsync().AsTask()), item => item.Name == SummaryTool);
                }
                finally
                {
                    if (client != null)
                        Finish(client.DisposeAsync().AsTask());
                    Finish(host.DisposeAsync().AsTask());
                }
            });
        }

        // Replies stay M2 until the connection ends: after release or revocation, calls naming the result or its operation,
        // even malformed or with escaped IDs, are bounded as written with that ID. Another session finds neither.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ReplaySummaryRepliesStayBoundedOnceTheirDataIsRetired(bool headless)
        {
            WithReplaySummaryHost(headless, true, true, (host, owner, client, directory, policy) =>
            {
                var path = WriteReplaySummary(directory, "summary.json", 40);
                var (released, releasedResult) = OpenSummaryOperation(client, host, owner, path, "released");
                AssertRepliesBounded(client, host, owner, released, releasedResult, "ReplayResults", release: false);
                Assert.False(SummaryCall(client, "xmat_release_data_result", new() { ["resultId"] = releasedResult }).IsError ?? false);
                Assert.Equal("OperationNotFound", SummaryError(SummaryCall(client, "xmat_get_data_page",
                    new() { ["resultId"] = releasedResult, ["section"] = "ReplayResults" })));
                Assert.Equal(releasedResult, SummaryResult(client, released).GetProperty("resultId").GetGuid());
                AssertRepliesBounded(client, host, owner, released, releasedResult, "ReplayResults");

                var (revoked, revokedResult) = OpenSummaryOperation(client, host, owner, path, "revoked");
                Complete(policy.SaveAsync(new()
                {
                    Enabled = true,
                    Actions = AgentActionAccess.FullControl,
                    DataSharing = AgentDataSharing.Redacted,
                }, policy.Current.Settings.Revision));
                Finish(host.SynchronizePolicyAsync());
                CaptureDeviceTestData.PumpUntil(() => host.Runtime.GetOwnedResources().Count == 0);
                Assert.Equal("OperationNotFound", SummaryError(SummaryCall(client, "xmat_get_data_page",
                    new() { ["resultId"] = revokedResult, ["section"] = "ReplayResults" })));
                AssertRepliesBounded(client, host, owner, revoked, revokedResult, "ReplayResults");
                AssertRepliesBounded(client, host, owner, released, releasedResult, "ReplayResults");

                var other = Complete(Connect(host, "replay summary borrower"));
                try
                {
                    Assert.Equal("OperationNotFound", SummaryError(SummaryCall(other, "xmat_get_data_page",
                        new() { ["resultId"] = revokedResult, ["section"] = "ReplayResults" })));
                    Assert.Equal("OperationNotFound", SummaryError(SummaryCall(other, "xmat_get_result",
                        new() { ["operationId"] = released })));
                }
                finally
                {
                    Finish(other.DisposeAsync().AsTask());
                }
            });
        }

        // One group per operation in the session's history: with a history of three, all three released summaries stay
        // bounded after a fourth is refused, until the connection ends.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void EveryOperationThatASmallHistoryHoldsStaysClassifiedUntilItsConnectionEnds(bool headless)
        {
            WithReplaySummaryHost(headless, true, true, (host, owner, client, directory, _) =>
            {
                var path = WriteReplaySummary(directory, "summary.json", 2);
                var opened = new List<(Guid Operation, Guid Result)>();
                for (var index = 1; index <= 3; index++)
                {
                    opened.Add(OpenSummaryOperation(client, host, owner, path, "history-" + index));
                    Assert.False(SummaryCall(client, "xmat_release_data_result",
                        new() { ["resultId"] = opened[^1].Result }).IsError ?? false);
                }
                Assert.Equal("LimitExceeded", SummaryError(SummaryCall(client, SummaryTool, SummaryArguments(path, "history-full"))));
                Assert.Equal(3, SummaryOperations(host).Length);
                foreach (var (operation, result) in opened)
                    AssertRepliesBounded(client, host, owner, operation, result, "ReplayResults");
                Assert.True(host.HasReplyClassification(owner));

                var reader = Complete(Connect(host, "disconnecting summary reader"));
                var disposed = false;
                try
                {
                    var readerSession = host.FindSession(host.Runtime.GetSessions()
                        .Single(item => item.State == AgentSessionState.Connected && item.Id != owner.Id).Id);
                    OpenSummaryOperation(reader, host, readerSession, path, "before-disconnect");
                    Assert.True(host.HasReplyClassification(readerSession));
                    Finish(reader.DisposeAsync().AsTask());
                    disposed = true;
                    CaptureDeviceTestData.PumpUntil(() => !host.HasReplyClassification(readerSession));
                    Assert.True(host.HasReplyClassification(owner));
                }
                finally
                {
                    if (!disposed)
                        Finish(reader.DisposeAsync().AsTask());
                }
            }, limits: new AgentLimits(maximumOperations: 3));
        }

        // Revocation ends the session before the connection closes, while a summary past its last permission check still
        // tries to classify. Until the close, calls naming what the session was given stay M2 and bounded by their own ID;
        // afterwards the publication is refused, and the connection's cleanup leaves no classification.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void RepliesAboutEarlierResultsStayBoundedWhileARevocationClosesTheConnection(bool headless)
        {
            HeldSummaryInputs inputs = null;
            WithReplaySummaryHost(headless, true, true, (host, owner, client, directory, _) =>
            {
                var path = WriteReplaySummary(directory, "summary.json", 2);
                var ceiling = AgentReplyLimit.Ceiling(host.Runtime.GetSession(owner).Limits.ResponseBytes);
                var (issued, issuedResult) = OpenSummaryOperation(client, host, owner, path, "issued");
                var calls = new[] { EdgeId(host, owner), EdgeId(host, owner, '\u96ea') }.SelectMany(edge => new[]
                {
                    (Edge: edge, Tool: "xmat_get_data_page", Arguments: new Dictionary<string, JsonElement>
                    {
                        ["resultId"] = Json(issuedResult),
                        ["section"] = Json("ReplayResults"),
                    }),
                    (Edge: edge, Tool: "xmat_get_result", Arguments: new Dictionary<string, JsonElement>
                    {
                        ["operationId"] = Json(issued),
                    }),
                }).ToArray();
                foreach (var (edge, tool, arguments) in calls)
                    Assert.True(AnsweredWithin(client, tool, arguments, edge, ceiling), tool);

                var late = new Gate();
                var afterClose = new Gate();
                var holding = new Gate();
                var revokingThread = 0;
                var held = 0;
                Task revoking = null;
                // Holds revocation between ending the session and cancelling the connection (AgentAccessHost.RevokeAsync).
                EventHandler hold = (_, _) =>
                {
                    if (Environment.CurrentManagedThreadId != Volatile.Read(ref revokingThread) ||
                        host.Runtime.GetSession(owner).State != AgentSessionState.Revoked || Interlocked.Exchange(ref held, 1) != 0)
                        return;
                    holding.Pass(TimeSpan.FromMinutes(1));
                };
                try
                {
                    // Two more summaries, each held after its read and its last permission check.
                    late.Close();
                    inputs.Counts = late;
                    var lateOperation = StartHeldRead(client, host, owner, path, "late", late);
                    afterClose.Close();
                    inputs.Counts = afterClose;
                    var lastOperation = StartHeldRead(client, host, owner, path, "after-close", afterClose);
                    inputs.Counts = new Gate();
                    Assert.Single(host.Runtime.GetOwnedResources());

                    holding.Close();
                    host.Runtime.Changed += hold;
                    revoking = Task.Run(() =>
                    {
                        Volatile.Write(ref revokingThread, Environment.CurrentManagedThreadId);
                        return host.RevokeAsync(owner.Id);
                    });
                    Finish(holding.Entered);
                    Assert.Equal(AgentSessionState.Revoked, host.Runtime.GetSession(owner).State);
                    Assert.Same(owner, host.FindSession(owner.Id));
                    Assert.False(revoking.IsCompleted);
                    Assert.All(new[] { lateOperation, lastOperation }, operation =>
                        Assert.Equal(AgentOperationState.CancellationRequested, host.Runtime.GetOperation(owner, operation).State));

                    // The first held summary now tries to classify its replies for a session that has ended, and is refused.
                    late.Open();
                    Finish(host.Runtime.WaitForCompletionAsync(owner, lateOperation));
                    var refused = host.Runtime.GetOperation(owner, lateOperation);
                    Assert.Equal(
                        (AgentOperationState.Failed, (AgentAccessError?)AgentAccessError.SessionClosed), (refused.State, refused.Error));

                    // The connection still answers, and each reply about what the session was given before is bounded.
                    foreach (var (edge, tool, arguments) in calls)
                    {
                        if (!AnsweredWithin(client, tool, arguments, edge, ceiling))
                            break;
                    }

                    // After the close the other held summary is refused; cleanup waits for it and leaves no classification.
                    holding.Open();
                    Complete(client.Completion);
                    Assert.False(revoking.IsCompleted);
                    Assert.Equal(AgentOperationState.CancellationRequested, host.Runtime.GetOperation(owner, lastOperation).State);
                    afterClose.Open();
                    Finish(revoking);
                    CaptureDeviceTestData.PumpUntil(() => !Serves(host, owner));
                    var last = host.Runtime.GetOperation(owner, lastOperation);
                    Assert.NotEqual(AgentOperationState.Succeeded, last.State);
                    Assert.False(last.HasResult);
                    Assert.False(host.HasReplyClassification(owner));
                    Assert.Empty(host.Runtime.GetOwnedResources());
                }
                finally
                {
                    host.Runtime.Changed -= hold;
                    late.Open();
                    afterClose.Open();
                    holding.Open();
                    inputs.Counts = new Gate();
                    if (revoking != null)
                        WaitQuietly(revoking);
                }
            }, inputs: inner => inputs = new HeldSummaryInputs(inner));
        }

        // A confirmation shows only in a reply that can carry it; else the new operation is withdrawn (Cancelled) with
        // LimitExceeded, so nothing unseen stays pending; a shown one stays pending even if a retry's reply can't carry it.
        [Theory]
        [InlineData(false, false)]
        [InlineData(true, true)]
        public void AConfirmationThatItsReplyCannotCarryIsWithdrawnAndNeverAsked(bool headless, bool elicitation)
        {
            var prompts = new List<ElicitRequestParams>();
            WithReplaySummaryHost(headless, true, true, (host, owner, client, directory, _) =>
            {
                var path = WriteReplaySummary(directory, "summary.json", 2);
                var edge = EdgeId(host, owner);

                var refused = ReplyTo(client, SummaryTool, SummaryJson(path, "edge"), edge);
                Assert.True(refused.IsError);
                Assert.Equal("LimitExceeded", Payload(refused).GetProperty("error").GetString());
                var withdrawn = Assert.Single(SummaryOperations(host));
                Assert.Equal(AgentOperationState.Cancelled, withdrawn.State);
                Assert.Empty(prompts);
                Assert.Empty(host.Runtime.GetOwnedResources());

                var retried = Payload(SummaryCall(client, SummaryTool, SummaryArguments(path, "edge")));
                Assert.Equal(
                    (withdrawn.Id, "Cancelled"), (retried.GetProperty("id").GetGuid(), retried.GetProperty("state").GetString()));
                Assert.False(retried.TryGetProperty("confirmation", out var _));
                Assert.Single(SummaryOperations(host));
                Assert.Empty(prompts);

                if (elicitation)
                {
                    var asked = Payload(SummaryCall(client, SummaryTool, SummaryArguments(path, "fresh"))).GetProperty("id").GetGuid();
                    Finish(host.Runtime.WaitForCompletionAsync(owner, asked));
                    Assert.Equal(AgentOperationState.Succeeded, host.Runtime.GetOperation(owner, asked).State);
                    Assert.Single(prompts);
                    return;
                }

                OpenSummary(client, host, owner, path, "fresh");
                var shown = RequestConfirmation(client, SummaryTool, SummaryArguments(path, "shown"));
                var shownId = shown.GetProperty("id").GetGuid();
                var oversized = ReplyTo(client, SummaryTool, SummaryJson(path, "shown"), edge);
                Assert.Equal("LimitExceeded", Payload(oversized).GetProperty("error").GetString());
                Assert.Equal(AgentOperationState.AwaitingApproval, host.Runtime.GetOperation(owner, shownId).State);
                ConfirmThroughClient(client, shown, accept: true);
                Finish(host.Runtime.WaitForCompletionAsync(owner, shownId));
                Assert.Equal(AgentOperationState.Succeeded, host.Runtime.GetOperation(owner, shownId).State);
            }, elicitation ? AcceptingClient(prompts) : null);
        }

        // Each call creates and withdraws its operation before anyone is asked, so none is left pending.
        [Theory]
        [InlineData(false, true)]
        [InlineData(true, false)]
        public void ConfirmationsBeyondASmallReplyBoundAreWithdrawnBeforeAnyPrompt(bool headless, bool elicitation)
        {
            var prompts = new List<ElicitRequestParams>();
            WithReplaySummaryHost(headless, true, true, (host, owner, client, directory, _) =>
            {
                var path = WriteReplaySummary(directory, "summary.json", 2);
                foreach (var key in new[] { "small-1", "small-2" })
                    Assert.Equal("LimitExceeded", SummaryError(SummaryCall(client, SummaryTool, SummaryArguments(path, key))));
                var operations = SummaryOperations(host);
                Assert.Equal(2, operations.Length);
                Assert.All(operations, operation => Assert.Equal(AgentOperationState.Cancelled, operation.State));
                var retried = Payload(SummaryCall(client, SummaryTool, SummaryArguments(path, "small-1")));
                Assert.Contains(operations, operation => operation.Id == retried.GetProperty("id").GetGuid());
                Assert.Equal("Cancelled", retried.GetProperty("state").GetString());
                Assert.Equal(2, SummaryOperations(host).Length);
                Assert.Empty(prompts);
                Assert.Empty(host.Runtime.GetOwnedResources());
            }, elicitation ? AcceptingClient(prompts) : null, new AgentLimits(responseBytes: WithdrawingBound));
        }

        // Below the receipt: refused before any operation exists; below the error: no reply, and the connection ends.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void AReceiptThatCouldNeverBeSentIsRefusedBeforeAnyOperationExists(bool headless)
        {
            WithReplaySummaryHost(headless, true, true, (host, owner, client, directory, _) =>
            {
                var path = WriteReplaySummary(directory, "summary.json", 2);
                Assert.Equal("LimitExceeded", SummaryError(SummaryCall(client, SummaryTool, SummaryArguments(path, "receipt"))));
                Assert.Empty(SummaryOperations(host));
                Assert.Empty(host.Runtime.GetOwnedResources());

                var unanswerable = ToolRequest(client, SummaryTool, SummaryJson(path, "unanswerable"), new RequestId(new string('u', 512)));
                CaptureDeviceTestData.PumpUntil(() => unanswerable.IsCompleted);
                Assert.True(unanswerable.IsFaulted || unanswerable.IsCanceled);
                CaptureDeviceTestData.PumpUntil(() => !host.Runtime.GetSessions().Any(session =>
                    session.Id == owner.Id && session.State == AgentSessionState.Connected));
                Assert.Empty(SummaryOperations(host));
            }, limits: new AgentLimits(responseBytes: 512));
        }

        // Under a small bound that a pending confirmation still fits, every reply (confirmation, operation, receipt, each
        // page) is written within it, measured as the transport writes it.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void SummaryPagesFitASmallReplyBoundAsTheTransportWritesThem(bool headless)
        {
            const int Bound = 8 * 1024;
            WithReplaySummaryHost(headless, true, true, (host, owner, client, directory, _) =>
            {
                var path = WriteReplaySummary(directory, "summary.json", 40);
                var pending = Complete(ToolRequest(client, SummaryTool, SummaryJson(path, "small-pages"), new RequestId("pending")));
                var requested = Payload(ToolResult(pending));
                Assert.Equal("AwaitingApproval", requested.GetProperty("state").GetString());
                Assert.InRange(WrittenBytes(pending), WithdrawingBound + 1, Bound);

                var operation = requested.GetProperty("id").GetGuid();
                var confirmed = Complete(ToolRequest(client, "xmat_confirm_operation", new Dictionary<string, JsonElement>
                {
                    ["operationId"] = Json(operation),
                    ["confirmationToken"] = Json(requested.GetProperty("confirmation").GetProperty("confirmationToken").GetString()),
                    ["accept"] = Json(true),
                }, new RequestId("confirm")));
                Assert.False(ToolResult(confirmed).IsError ?? false);
                Assert.InRange(WrittenBytes(confirmed), 1, Bound);
                Finish(host.Runtime.WaitForCompletionAsync(owner, operation));
                Assert.Equal(AgentOperationState.Succeeded, host.Runtime.GetOperation(owner, operation).State);

                var receipt = Complete(ToolRequest(client, "xmat_get_result",
                    new Dictionary<string, JsonElement> { ["operationId"] = Json(operation) }, new RequestId("receipt")));
                Assert.False(ToolResult(receipt).IsError ?? false);
                Assert.InRange(WrittenBytes(receipt), 1, WithdrawingBound);

                var pages = PageAllWithin(client, Payload(ToolResult(receipt)).GetProperty("resultId").GetGuid(), Bound);
                Assert.Equal(Enumerable.Range(1, 40), pages.SelectMany(page => page));
                Assert.True(pages.Count > 2);
            }, limits: new AgentLimits(responseBytes: Bound));
        }

        // Above a 1 MiB limit, pages are still cut to 1 MiB as written, though twice the rows would fit that limit.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void SummaryRepliesNeverExceed1MiBWhateverTheSessionAllows(bool headless)
        {
            const int Sends = 6000;
            WithReplaySummaryHost(headless, true, true, (host, owner, client, directory, _) =>
            {
                var resultId = OpenSummary(client, host, owner, WriteReplaySummary(directory, "summary.json", Sends), "large-pages");
                var pages = PageAllWithin(client, resultId, AgentReplyLimit.MaximumBytes);
                Assert.Equal(Enumerable.Range(1, Sends), pages.SelectMany(page => page));
                Assert.True(pages.Count > 2);
            }, limits: new AgentLimits(responseRows: 10000, responseBytes: 2 * 1024 * 1024));
        }

        // Concurrent calls with one key are one operation: its creator withdraws it only while no reply has shown its
        // confirmation, and a withdrawn operation is shown to no one as pending.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ConcurrentCallsWithOneKeyNeverLeaveAConfirmationThatNoReplyShowed(bool headless)
        {
            WithReplaySummaryHost(headless, true, true, (host, owner, client, directory, _) =>
            {
                var path = WriteReplaySummary(directory, "summary.json", 2);
                var edge = EdgeId(host, owner);
                var seen = new HashSet<Guid>();
                for (var round = 0; round < 6; round++)
                {
                    var key = "concurrent-" + round;
                    var oversized = ToolRequest(client, SummaryTool, SummaryJson(path, key), edge);
                    var fitting = ToolRequest(client, SummaryTool, SummaryJson(path, key), new RequestId("fitting-" + round));
                    Assert.Equal("LimitExceeded", Payload(ToolResult(Complete(oversized))).GetProperty("error").GetString());
                    var shown = Payload(ToolResult(Complete(fitting)));
                    var operation = Assert.Single(SummaryOperations(host), item => !seen.Contains(item.Id));
                    seen.Add(operation.Id);
                    Assert.Equal(operation.Id, shown.GetProperty("id").GetGuid());
                    var state = host.Runtime.GetOperation(owner, operation.Id).State;
                    if (shown.TryGetProperty("confirmation", out var _))
                    {
                        Assert.Equal(AgentOperationState.AwaitingApproval, state);
                        ConfirmThroughClient(client, shown, accept: false);
                    }
                    else
                    {
                        Assert.Equal(("Cancelled", AgentOperationState.Cancelled), (shown.GetProperty("state").GetString(), state));
                    }
                    Assert.DoesNotContain(SummaryOperations(host), item => item.State == AgentOperationState.AwaitingApproval);
                }
            });
        }

        // Admission, revalidation and read end at the shorter of 60 s and the query timeout (host clock): QueryTimeout,
        // keeping nothing; a caller's cancellation or a sharing change ends a held read as Cancelled, never as a timeout.
        [Theory]
        [InlineData(false, 30)]
        [InlineData(true, 30)]
        [InlineData(false, 120)]
        [InlineData(true, 120)]
        public void ReplaySummaryDeadlinesAreTheShorterOf60SecondsAndTheSessionsTimeout(bool headless, int sessionSeconds)
        {
            var clock = new ManualClock();
            HeldSummaryInputs inputs = null;
            var deadline = TimeSpan.FromSeconds(Math.Min(60, sessionSeconds));
            var second = TimeSpan.FromSeconds(1);
            WithReplaySummaryHost(headless, true, true, (host, owner, client, directory, policy) =>
            {
                var path = WriteReplaySummary(directory, "summary.json", 3);

                inputs.Registration.Close();
                var admitting = ToolRequest(client, SummaryTool, SummaryJson(path, "admission"), new RequestId("admission"));
                Finish(inputs.Registration.Entered);
                clock.Advance(deadline - second);
                Settle();
                Assert.False(admitting.IsCompleted);
                clock.Advance(second);
                Assert.Equal("QueryTimeout", Payload(ToolResult(Complete(admitting))).GetProperty("error").GetString());
                inputs.Registration.Open();
                Assert.Empty(SummaryOperations(host));

                inputs.Reads.Close();
                var reading = StartHeldRead(client, host, owner, path, "read", inputs.Reads);
                clock.Advance(deadline - second);
                Settle();
                Assert.Equal(AgentOperationState.Running, host.Runtime.GetOperation(owner, reading).State);
                clock.Advance(second);
                Finish(host.Runtime.WaitForCompletionAsync(owner, reading));
                var timedOut = host.Runtime.GetOperation(owner, reading);
                Assert.Equal(
                    (AgentOperationState.Failed, (AgentAccessError?)AgentAccessError.QueryTimeout), (timedOut.State, timedOut.Error));
                Assert.Empty(host.Runtime.GetOwnedResources());
                inputs.Reads.Open();
                var next = OpenSummary(client, host, owner, path, "after-timeout");
                Assert.False(SummaryCall(client, "xmat_release_data_result", new() { ["resultId"] = next }).IsError ?? false);

                inputs.Reads.Close();
                var cancelled = StartHeldRead(client, host, owner, path, "cancelled", inputs.Reads);
                Assert.True(Payload(SummaryCall(client, "xmat_cancel_operation", new() { ["operationId"] = cancelled }))
                    .GetProperty("cancellationRequested").GetBoolean());
                Finish(host.Runtime.WaitForCompletionAsync(owner, cancelled));
                var stopped = host.Runtime.GetOperation(owner, cancelled);
                Assert.Equal((AgentOperationState.Cancelled, (AgentAccessError?)null), (stopped.State, stopped.Error));

                inputs.Reads.Close();
                var revoked = StartHeldRead(client, host, owner, path, "revoked", inputs.Reads);
                Complete(policy.SaveAsync(new()
                {
                    Enabled = true,
                    Actions = AgentActionAccess.FullControl,
                    DataSharing = AgentDataSharing.Redacted,
                }, policy.Current.Settings.Revision));
                Finish(host.SynchronizePolicyAsync());
                Finish(host.Runtime.WaitForCompletionAsync(owner, revoked));
                var ended = host.Runtime.GetOperation(owner, revoked);
                Assert.Equal((AgentOperationState.Cancelled, (AgentAccessError?)null), (ended.State, ended.Error));
                inputs.Reads.Open();
                Assert.Empty(host.Runtime.GetOwnedResources());
            }, limits: new AgentLimits(queryTimeoutSeconds: sessionSeconds, maximumQueryResults: 1),
                inputs: inner => inputs = new HeldSummaryInputs(inner), clock: clock);
        }

        // The smallest budget takes what its charge covers and refuses one more row, keeping and reserving nothing.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ASummaryOverTheSessionsResultBudgetIsRefusedAndKeepsNothing(bool headless)
        {
            const long Budget = 16 * 1024;
            const int Fitting = (int)(Budget / ReplaySummaryReader.RetainedBytesPerRow);
            WithReplaySummaryHost(headless, true, true, (host, owner, client, directory, _) =>
            {
                var error = Refused(client, host, owner, WriteComposeSummary(directory, "over.json", Fitting + 1), "over").Error;
                Assert.Equal(AgentAccessError.LimitExceeded, error);
                var resultId = OpenSummary(client, host, owner, WriteComposeSummary(directory, "within.json", Fitting), "within");
                Assert.Equal(Fitting, SummaryPage(client, resultId).GetProperty("totalCount").GetInt32());
            }, limits: new AgentLimits(maximumQueryResultBytes: Budget, maximumQueryResults: 1));
        }

        // A malformed or missing argument naming a summary's result or operation gets only InvalidRequest, never echoed in
        // the reply, trace or log. Managed send correlations are returned exactly, and a send without one has none.
        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void ReplaySummaryErrorsAreFixedAndManagedCorrelationsExact(bool headless, bool complete)
        {
            var numeric = Guid.ParseExact("00000000000000000000000000000123", "N");
            var mixed = Guid.ParseExact("0123abcd4567ef890123abcd4567ef89", "N");
            WithReplaySummaryHost(headless, true, complete, (host, owner, client, directory, _) =>
            {
                var traced = new StringWriter();
                using var listener = new TextWriterTraceListener(traced);
                var marker = LogMarker();
                Trace.Listeners.Add(listener);
                try
                {
                    var path = WriteManagedSummary(directory, "managed.json", numeric, mixed, null);
                    var (operation, active) = OpenSummaryOperation(client, host, owner, path, "managed");
                    var rows = SummaryPage(client, active).GetProperty("rows").EnumerateArray().ToArray();
                    Assert.Equal(
                        new[] { numeric.ToString("N"), mixed.ToString("N"), null },
                        rows.Select(row => row.TryGetProperty("logicalSendId", out var id) ? id.GetString() : null));
                    Assert.All(rows, row => Assert.Equal("managed", row.GetProperty("transport").GetString()));

                    var retired = OpenSummaryOperation(client, host, owner, path, "retired").Result;
                    Assert.False(SummaryCall(client, "xmat_release_data_result", new() { ["resultId"] = retired }).IsError ?? false);
                    foreach (var result in new[] { active, retired })
                    {
                        AssertFixedError(ReplyTo(client, "xmat_get_data_page", new()
                        {
                            ["resultId"] = Json(result),
                            ["section"] = Json(SummaryCanary),
                            ["cursor"] = Json(new { canary = SummaryCanary }),
                        }, new RequestId("malformed-page")), "InvalidRequest");
                        AssertFixedError(ReplyTo(client, "xmat_get_finding_evidence", new()
                        {
                            ["resultId"] = Json(result),
                            ["cursor"] = Json(SummaryCanary),
                        }, new RequestId("missing-finding")), "InvalidRequest");
                    }
                    AssertFixedError(ReplyTo(client, "xmat_confirm_operation", new()
                    {
                        ["operationId"] = Json(operation),
                        ["confirmationToken"] = Json(new[] { SummaryCanary }),
                        ["accept"] = Json(SummaryCanary),
                    }, new RequestId("malformed-confirm")), "InvalidRequest");
                    AssertFixedError(ReplyTo(client, SummaryTool, new()
                    {
                        ["path"] = Json(new { canary = SummaryCanary }),
                        ["idempotencyKey"] = Json("malformed-open"),
                    }, new RequestId("malformed-open")), "InvalidRequest");

                    // A call that names no M2 operation or result fails as it always did, with the generic fixed error.
                    var unclassified = ReplyTo(client, "xmat_get_operation",
                        new() { ["operationId"] = Json(SummaryCanary) }, new RequestId("unclassified"));
                    Assert.True(unclassified.IsError);
                    Assert.Equal("ExecutionFailed", Payload(unclassified).GetProperty("error").GetString());
                    Assert.DoesNotContain(SummaryCanary, Payload(unclassified).GetRawText() +
                        string.Concat(unclassified.Content.OfType<TextContentBlock>().Select(block => block.Text)), StringComparison.Ordinal);
                }
                finally
                {
                    Trace.Listeners.Remove(listener);
                }
                listener.Flush();
                Assert.DoesNotContain(SummaryCanary, traced + LoggedSince(marker), StringComparison.Ordinal);
            });
        }

        // A policy host built with the test's dependencies (initial limits, input registry, deadline clock). Under its own
        // limits a session's general replies may not fit, so only replay-summary calls are made.
        private void WithReplaySummaryHost(
            bool headless, bool fullControl, bool complete,
            Action<AgentAccessHost, AgentSession, McpClient, string, AgentAccessPolicyService> action,
            McpClientOptions options = null, AgentLimits limits = null,
            Func<ICaptureFileInputs, ICaptureFileInputs> inputs = null, TimeProvider clock = null)
        {
            _application.Run(_ =>
            {
                using var directory = new CliTestDirectory();
                using var database = CaptureInvestigationTestData.WebDatabase();
                CaptureInvestigationTestData.AddWeb(database, 1, host: "127.0.0.1");
                var model = new CaptureAppModel { ActiveDatabase = database };
                var policy = new AgentAccessPolicyService(new(Path.Join(directory.Root, "policy.json")));
                model.ConfigureAgentPolicy(policy, headless);
                var host = new AgentAccessHost(model, Dispatcher.CurrentDispatcher, policy: policy, initialLimits: limits,
                    summaryInputs: inputs?.Invoke(model.CaptureFileInputs), timeProvider: clock);
                McpClient client = null;
                try
                {
                    Complete(policy.SaveAsync(new()
                    {
                        Enabled = true,
                        Actions = fullControl ? AgentActionAccess.FullControl : AgentActionAccess.InspectAndExport,
                        DataSharing = complete ? AgentDataSharing.Complete : AgentDataSharing.Redacted,
                    }, 0));
                    host.MarkReady();
                    Finish(host.SynchronizePolicyAsync());
                    client = Complete(Connect(host, "replay summary reader", options));
                    var owner = host.FindSession(host.Runtime.GetSessions().Single().Id);
                    Assert.Equal(limits ?? new AgentLimits(), host.Runtime.GetSession(owner).Limits);
                    if (limits == null)
                    {
                        var info = Payload(Complete(client.CallToolAsync("xmat_get_session").AsTask()));
                        Assert.Equal(headless ? "headless" : "desktop", info.GetProperty("hostMode").GetString());
                    }
                    action(host, owner, client, directory.Root, policy);
                    Assert.False(model.HasAgentAccess);
                }
                finally
                {
                    if (client != null)
                        Finish(client.DisposeAsync().AsTask());
                    Finish(host.DisposeAsync().AsTask());
                    Finish(policy.DisposeAsync().AsTask());
                }
            });
        }

        // As xmat replay writes it; every fourth send differed; its one warning, SummaryCanary, is never returned.
        private static string WriteReplaySummary(string directory, string fileName, int sends)
        {
            var report = new CliReport(CliCommands.Replay, "run")
            {
                Replay = new CliReplayReport(new CliReplay(Selection: "1", Verify: true), CliLimits.Default)
                {
                    InputKind = "saz",
                    InputSha256 = new string('a', 64),
                    Items = Enumerable.Range(1, sends).Select(id => new ReplayItemResult(
                        id, "d1", 7, 1, ReplayOutcome.Completed, 200, TimeSpan.Zero, 5, 0, null,
                        new ReplayVerification(id % 4 == 0 ? new[] { ReplayVerifier.BodyDifference } : Array.Empty<string>()),
                        VerificationDisposition: id % 4 == 0
                            ? ReplayVerificationDisposition.Mismatched
                            : ReplayVerificationDisposition.Matched,
                        VerifyDiffRequested: false)).ToArray(),
                },
            };
            report.Warnings.Add(new OperationDiagnostic("replay.test", OperationDiagnosticSeverity.Warning, SummaryCanary));
            var path = Path.Join(directory, fileName);
            File.WriteAllBytes(path, CliJson.SerializeReplaySummary(report));
            return path;
        }

        private static Guid OpenSummary(McpClient client, AgentAccessHost host, AgentSession owner, string path, string key) =>
            OpenSummaryOperation(client, host, owner, path, key).Result;

        private static (Guid Operation, Guid Result) OpenSummaryOperation(
            McpClient client, AgentAccessHost host, AgentSession owner, string path, string key)
        {
            var requested = RequestConfirmation(client, SummaryTool, SummaryArguments(path, key));
            ConfirmThroughClient(client, requested, accept: true);
            var operation = requested.GetProperty("id").GetGuid();
            Finish(host.Runtime.WaitForCompletionAsync(owner, operation));
            Assert.Equal(AgentOperationState.Succeeded, host.Runtime.GetOperation(owner, operation).State);
            return (operation, SummaryResult(client, operation).GetProperty("resultId").GetGuid());
        }

        // In the fewest bytes that the reader accepts.
        private static string WriteComposeSummary(string directory, string fileName, int sends)
        {
            var json = new StringBuilder(
                "{\"schema\":\"xmat-replay/1\",\"command\":\"compose\",\"options\":{\"verify\":false},\"replays\":[");
            for (var id = 1; id <= sends; id++)
            {
                json.Append(id == 1 ? "{\"id\":" : ",{\"id\":").Append(id)
                    .Append(",\"request\":null,\"iteration\":1,\"outcome\":\"completed\",\"status\":200,")
                    .Append("\"transport\":\"direct\",\"raw\":false,\"verify\":null}");
            }

            json.Append("],\"totals\":{\"replays\":").Append(sends).Append(",\"completed\":").Append(sends)
                .Append(",\"failed\":0,\"matched\":0,\"mismatched\":0}}");
            var path = Path.Join(directory, fileName);
            File.WriteAllText(path, json.ToString());
            return path;
        }

        // As xmat replay writes it: one unverified send per correlation, null for a send without one.
        private static string WriteManagedSummary(string directory, string fileName, params Guid?[] sends)
        {
            var report = new CliReport(CliCommands.Replay, "run")
            {
                Replay = new CliReplayReport(
                    new CliReplay(Selection: "1", ManagedProxyCaptureId: Guid.NewGuid(), AllowManagedProxy: true), CliLimits.Default)
                {
                    InputKind = "saz",
                    InputSha256 = new string('a', 64),
                    Items = sends.Select((send, index) => new ReplayItemResult(
                        index + 1, "d1", 7, 1, ReplayOutcome.Completed, 200, TimeSpan.Zero, 5, 0, null, null,
                        Transport: ReplayTransportOptions.ManagedName, ManagedSendId: send,
                        VerificationDisposition: ReplayVerificationDisposition.NotRequested,
                        VerifyDiffRequested: false)).ToArray(),
                },
            };
            report.Warnings.Add(new OperationDiagnostic("replay.test", OperationDiagnosticSeverity.Warning, SummaryCanary));
            var path = Path.Join(directory, fileName);
            File.WriteAllBytes(path, CliJson.SerializeReplaySummary(report));
            return path;
        }

        // The result holds the file's fixed refusal code, never its text.
        private static (AgentAccessError? Error, JsonElement Result) Refused(
            McpClient client, AgentAccessHost host, AgentSession owner, string path, string key)
        {
            var requested = RequestConfirmation(client, SummaryTool, SummaryArguments(path, key));
            ConfirmThroughClient(client, requested, accept: true);
            var operation = requested.GetProperty("id").GetGuid();
            Finish(host.Runtime.WaitForCompletionAsync(owner, operation));
            var status = host.Runtime.GetOperation(owner, operation);
            Assert.Equal(AgentOperationState.Failed, status.State);
            var response = SummaryCall(client, "xmat_get_result", new() { ["operationId"] = operation });
            var result = Payload(response);
            var text = string.Concat(response.Content.OfType<TextContentBlock>().Select(block => block.Text));
            Assert.DoesNotContain(SummaryCanary, result.GetRawText() + text, StringComparison.Ordinal);
            Assert.Empty(host.Runtime.GetOwnedResources());
            return (status.Error, result);
        }

        private static JsonElement SummaryResult(McpClient client, Guid operation)
        {
            var response = SummaryCall(client, "xmat_get_result", new() { ["operationId"] = operation });
            var result = Payload(response);
            Assert.False(response.IsError ?? false, result.GetRawText());
            return result;
        }

        // Its text duplicate is its structured content and holds no other text of the file.
        private static JsonElement SummaryPage(McpClient client, Guid resultId, string cursor = null)
        {
            var arguments = new Dictionary<string, object> { ["resultId"] = resultId, ["section"] = "ReplayResults" };
            if (cursor != null)
                arguments["cursor"] = cursor;
            var response = SummaryCall(client, "xmat_get_data_page", arguments);
            var page = Payload(response);
            Assert.False(response.IsError ?? false, page.GetRawText());
            var text = Assert.Single(response.Content.OfType<TextContentBlock>()).Text;
            Assert.Equal(page.GetRawText(), text);
            Assert.DoesNotContain(SummaryCanary, text, StringComparison.Ordinal);
            return page;
        }

        private static Task<JsonRpcResponse> SummaryPageRequest(McpClient client, Guid resultId, RequestId id, string cursor = null)
        {
            var arguments = new Dictionary<string, JsonElement>
            {
                ["resultId"] = Json(resultId),
                ["section"] = Json("ReplayResults"),
            };
            if (cursor != null)
                arguments["cursor"] = Json(cursor);
            return ToolRequest(client, "xmat_get_data_page", arguments, id);
        }

        private static Task<JsonRpcResponse> ToolRequest(
            McpClient client, string tool, Dictionary<string, JsonElement> arguments, RequestId id) =>
            client.SendRequestAsync(new JsonRpcRequest
            {
                Id = id,
                Method = RequestMethods.ToolsCall,
                Params = JsonSerializer.SerializeToNode(new CallToolRequestParams
                {
                    Name = tool,
                    Arguments = arguments,
                }, McpJsonUtilities.DefaultOptions),
            });

        private static CallToolResult ToolResult(JsonRpcResponse response) =>
            JsonSerializer.Deserialize<CallToolResult>(response.Result, McpJsonUtilities.DefaultOptions);

        private static CallToolResult ReplyTo(
            McpClient client, string tool, Dictionary<string, JsonElement> arguments, RequestId id)
        {
            var response = Complete(ToolRequest(client, tool, arguments, id));
            Assert.Equal(id, response.Id);
            return ToolResult(response);
        }

        private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value);

        private static Dictionary<string, JsonElement> SummaryJson(string path, string key) =>
            new() { ["path"] = Json(path), ["idempotencyKey"] = Json(key) };

        private static AgentOperationSnapshot[] SummaryOperations(AgentAccessHost host) =>
            host.Runtime.GetOperations().Where(item => item.Action == AgentDataApplication.ReplaySummaryAction).ToArray();

        // The longest one-character request ID whose fixed LimitExceeded reply still fits the bound as written; any other
        // reply to it is longer, so a bounded reply is that error and an unbounded one is sent whole.
        private static RequestId EdgeId(AgentAccessHost host, AgentSession owner, char character = 'e')
        {
            var ceiling = AgentReplyLimit.Ceiling(host.Runtime.GetSession(owner).Limits.ResponseBytes);
            var limit = new CallToolResult
            {
                IsError = true,
                StructuredContent = AgentJson.Encode(new { error = AgentAccessError.LimitExceeded }),
                Content = [new TextContentBlock { Text = nameof(AgentAccessError.LimitExceeded) }],
            };
            long Bytes(string value) => AgentReplyLimit.WireBytes(limit, new RequestId(value), AgentReplyLimit.ReserveServerInfo);
            var empty = Bytes(string.Empty);
            var id = new string(character, checked((int)((ceiling - empty) / (Bytes(character.ToString()) - empty))));
            Assert.True(Bytes(id) <= ceiling && Bytes(id + character) > ceiling);
            return new RequestId(id);
        }

        // Every call naming this operation or result, its section well or badly formed, gets the fixed LimitExceeded under
        // an edge ID and an escaped one. The result is released last unless release is false.
        private static void AssertRepliesBounded(
            McpClient client, AgentAccessHost host, AgentSession owner, Guid operation, Guid result, string section,
            bool release = true)
        {
            foreach (var edge in new[] { EdgeId(host, owner), EdgeId(host, owner, '\u96ea') })
            {
                var calls = new List<(string Tool, Dictionary<string, JsonElement> Arguments)>
                {
                    ("xmat_get_data_page", new Dictionary<string, JsonElement> { ["resultId"] = Json(result), ["section"] = Json(section) }),
                    ("xmat_get_data_page", new Dictionary<string, JsonElement> { ["resultId"] = Json(result), ["section"] = Json(SummaryCanary) }),
                    ("xmat_get_data_page", new Dictionary<string, JsonElement> { ["resultId"] = EscapedJson(result), ["section"] = Json(section) }),
                    ("xmat_get_result", new Dictionary<string, JsonElement> { ["operationId"] = Json(operation) }),
                    ("xmat_get_operation", new Dictionary<string, JsonElement> { ["operationId"] = EscapedJson(operation) }),
                    ("xmat_cancel_operation", new Dictionary<string, JsonElement> { ["operationId"] = Json(operation) }),
                    ("xmat_confirm_operation", new Dictionary<string, JsonElement>
                    {
                        ["operationId"] = Json(operation),
                        ["confirmationToken"] = Json(SummaryCanary),
                        ["accept"] = Json(SummaryCanary),
                    }),
                };
                if (release)
                    calls.Add(("xmat_release_data_result", new Dictionary<string, JsonElement> { ["resultId"] = Json(result) }));
                foreach (var (tool, arguments) in calls)
                {
                    var reply = ReplyTo(client, tool, arguments, edge);
                    Assert.True(reply.IsError, tool);
                    Assert.Equal("LimitExceeded", Payload(reply).GetProperty("error").GetString());
                }
            }
        }

        private static JsonElement EscapedJson(Guid id) =>
            JsonDocument.Parse("\"" + string.Concat(id.ToString("D").Select(character => "\\u" + ((int)character).ToString("x4",
                CultureInfo.InvariantCulture))) + "\"").RootElement.Clone();

        // The only bounded M2 reply to an edge ID (EdgeId) is the fixed LimitExceeded with that ID, within ceiling bytes.
        // False when the connection closed instead of answering.
        private static bool AnsweredWithin(
            McpClient client, string tool, Dictionary<string, JsonElement> arguments, RequestId edge, int ceiling)
        {
            var answering = ToolRequest(client, tool, arguments, edge);
            CaptureDeviceTestData.PumpUntil(() => answering.IsCompleted);
            if (!answering.IsCompletedSuccessfully)
            {
                _ = answering.Exception;
                Complete(client.Completion);
                return false;
            }
            var response = Complete(answering);
            var written = WrittenBytes(response);
            Assert.True(written <= ceiling,
                $"{tool} was answered with {written} bytes, over {ceiling}: {response.Result?.ToJsonString()}");
            Assert.Equal(edge, response.Id);
            var reply = ToolResult(response);
            Assert.True(reply.IsError, tool);
            Assert.Equal("LimitExceeded", Payload(reply).GetProperty("error").GetString());
            return true;
        }

        private static bool Serves(AgentAccessHost host, AgentSession session)
        {
            try
            { return ReferenceEquals(host.FindSession(session.Id), session); }
            catch (AgentAccessException)
            { return false; }
        }

        // Waits, within a bound and without failing again, for teardown that a failed test may have left running.
        private static void WaitQuietly(Task task)
        {
            var waited = Stopwatch.StartNew();
            while (!task.IsCompleted && waited.Elapsed < TimeSpan.FromSeconds(20))
            {
                WpfTestHost.Pump();
                Thread.Sleep(2);
            }
            _ = task.Exception;
        }

        // Only this fixed error, in structured content and text, repeating nothing that the call sent.
        private static void AssertFixedError(CallToolResult reply, string error)
        {
            Assert.True(reply.IsError);
            var content = Payload(reply);
            Assert.Equal(error, content.GetProperty("error").GetString());
            Assert.Equal(new[] { "dataSharing", "error" }, content.EnumerateObject().Select(member => member.Name).Order(StringComparer.Ordinal));
            var text = Assert.Single(reply.Content.OfType<TextContentBlock>()).Text;
            Assert.Equal(content.GetRawText(), text);
            Assert.DoesNotContain(SummaryCanary, text, StringComparison.Ordinal);
        }

        // Supports forms and accepts every confirmation, recording the prompts.
        private static McpClientOptions AcceptingClient(List<ElicitRequestParams> prompts) => new()
        {
            Capabilities = new() { Elicitation = new() { Form = new() } },
            Handlers = new()
            {
                ElicitationHandler = (request, cancellationToken) =>
                {
                    lock (prompts)
                        prompts.Add(request);
                    return ValueTask.FromResult(new ElicitResult
                    {
                        Action = "accept",
                        Content = new Dictionary<string, JsonElement> { ["accept"] = AgentJson.Encode(true) }
                    });
                }
            }
        };

        // The ordinals of each page; every reply must fit bound bytes as written, with its newline.
        private static List<int[]> PageAllWithin(McpClient client, Guid resultId, int bound)
        {
            var pages = new List<int[]>();
            string cursor = null;
            do
            {
                var response = Complete(SummaryPageRequest(client, resultId, new RequestId("page-" + pages.Count), cursor));
                var written = WrittenBytes(response);
                Assert.True(written <= bound, $"A page reply was {written} bytes, over {bound}.");
                var reply = ToolResult(response);
                Assert.False(reply.IsError ?? false);
                var page = Payload(reply);
                pages.Add(page.GetProperty("rows").EnumerateArray().Select(row => row.GetProperty("ordinal").GetInt32()).ToArray());
                cursor = page.GetProperty("hasMore").GetBoolean() ? page.GetProperty("nextCursor").GetString() : null;
            } while (cursor != null);
            return pages;
        }

        // The bytes of a reply as the transport writes it, with its newline.
        private static int WrittenBytes(JsonRpcResponse response) =>
            JsonSerializer.SerializeToUtf8Bytes<JsonRpcMessage>(response, McpJsonUtilities.DefaultOptions).Length + 1;

        // Waits until the confirmed summary is held at gate (HeldSummaryInputs.Reads or Counts); returns its operation.
        private static Guid StartHeldRead(
            McpClient client, AgentAccessHost host, AgentSession owner, string path, string key, Gate gate)
        {
            var requested = RequestConfirmation(client, SummaryTool, SummaryArguments(path, key));
            ConfirmThroughClient(client, requested, accept: true);
            Finish(gate.Entered);
            var operation = requested.GetProperty("id").GetGuid();
            Assert.Equal(AgentOperationState.Running, host.Runtime.GetOperation(owner, operation).State);
            return operation;
        }

        // Lets whatever is already due happen, so that a check after it sees anything that was due.
        private static void Settle()
        {
            var settling = Stopwatch.StartNew();
            while (settling.Elapsed < TimeSpan.FromMilliseconds(200))
            {
                WpfTestHost.Pump();
                Thread.Sleep(5);
            }
        }

        // Logs a line that nothing else logs, for LoggedSince.
        private static string LogMarker()
        {
            var marker = nameof(AgentMcpIntegrationTests) + " marker " + Guid.NewGuid().ToString("N");
            PublicUtilities.AppLog(LogLevel.INFO, marker);
            return marker;
        }

        // One writer logs in order, so once a second marker is in the file, so is every line logged before it.
        private static string LoggedSince(string marker)
        {
            var end = LogMarker();
            var path = Path.Join(PublicUtilities.StorageDirectoryPath, "Logs", "application.log");
            var waited = Stopwatch.StartNew();
            while (true)
            {
                string text;
                using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(file))
                    text = reader.ReadToEnd();
                var start = text.IndexOf(marker, StringComparison.Ordinal);
                var stop = start < 0 ? -1 : text.IndexOf(end, start, StringComparison.Ordinal);
                if (stop >= 0)
                    return text[(start + marker.Length)..stop];
                Assert.True(waited.Elapsed < TimeSpan.FromSeconds(20), path + " did not record the markers in time.");
                WpfTestHost.Pump();
                Thread.Sleep(10);
            }
        }

        private static CallToolResult SummaryCall(McpClient client, string tool, Dictionary<string, object> arguments) =>
            Complete(client.CallToolAsync(tool, arguments).AsTask());

        private static Dictionary<string, object> SummaryArguments(string path, string key) =>
            new() { ["path"] = path, ["idempotencyKey"] = key };

        private static string SummaryError(CallToolResult response)
        {
            Assert.True(response.IsError);
            return Payload(response).GetProperty("error").GetString();
        }

        // Moves only when the test advances it, then fires each due timer away from the test's thread.
        private sealed class ManualClock : TimeProvider
        {
            private readonly object _gate = new();
            private readonly List<ManualTimer> _timers = new();
            private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

            public override DateTimeOffset GetUtcNow()
            {
                lock (_gate)
                    return _now;
            }

            public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
            {
                var timer = new ManualTimer(this, callback, state);
                timer.Change(dueTime, period);
                return timer;
            }

            internal void Advance(TimeSpan time)
            {
                ManualTimer[] due;
                lock (_gate)
                {
                    _now += time;
                    due = _timers.Where(timer => timer.Due <= _now).ToArray();
                    _timers.RemoveAll(timer => timer.Due <= _now);
                }
                foreach (var timer in due)
                    Task.Run(timer.Fire);
            }

            // A one-shot timer, as the deadlines use them.
            private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object state) : ITimer
            {
                internal DateTimeOffset Due { get; private set; }

                public bool Change(TimeSpan dueTime, TimeSpan period)
                {
                    lock (clock._gate)
                    {
                        clock._timers.Remove(this);
                        if (dueTime != Timeout.InfiniteTimeSpan)
                        {
                            Due = clock._now + dueTime;
                            clock._timers.Add(this);
                        }
                    }
                    return true;
                }

                internal void Fire() => callback(state);

                public void Dispose()
                {
                    lock (clock._gate)
                        clock._timers.Remove(this);
                }

                public ValueTask DisposeAsync()
                {
                    Dispose();
                    return ValueTask.CompletedTask;
                }
            }
        }

        // The real registry (still checking identity, length, hash and kind) with gates on admission and each read. A read
        // summary is also held at the first count of its rows, which its publisher takes after its last permission check.
        private sealed class HeldSummaryInputs(ICaptureFileInputs inner) : ICaptureFileInputs
        {
            internal Gate Registration { get; } = new();

            internal Gate Reads { get; } = new();

            internal Gate Counts { get; set; } = new();

            public async Task<InputFileDescriptor> RegisterAsync(
                string path, long maximumBytes, CancellationToken cancellationToken = default)
            {
                await Registration.PassAsync(cancellationToken);
                return await inner.RegisterAsync(path, maximumBytes, cancellationToken);
            }

            public IReadOnlyList<InputFileDescriptor> GetInputs() => inner.GetInputs();

            public string GetOriginalPath(Guid inputId) => inner.GetOriginalPath(inputId);

            public Task ValidateAsync(Guid inputId, long maximumBytes, CancellationToken cancellationToken = default) =>
                inner.ValidateAsync(inputId, maximumBytes, cancellationToken);

            public Task<ScriptFileInput> ReadScriptAsync(
                Guid inputId, long maximumBytes, CancellationToken cancellationToken = default) =>
                inner.ReadScriptAsync(inputId, maximumBytes, cancellationToken);

            public Task<InputFileDescriptor> CopyCaptureAsync(
                Guid inputId, Stream destination, long maximumBytes, CancellationToken cancellationToken = default) =>
                inner.CopyCaptureAsync(inputId, destination, maximumBytes, cancellationToken);

            public Task<InputFileDescriptor> CopySazAsync(
                Guid inputId, Stream destination, long maximumBytes, CancellationToken cancellationToken = default) =>
                inner.CopySazAsync(inputId, destination, maximumBytes, cancellationToken);

            public Task<InputFileDescriptor> CopyEtlAsync(
                Guid inputId, Stream destination, long maximumBytes, CancellationToken cancellationToken = default) =>
                inner.CopyEtlAsync(inputId, destination, maximumBytes, cancellationToken);

            public async Task<T> ReadReplaySummaryAsync<T>(
                Guid inputId, long maximumBytes, Func<InputFileDescriptor, Stream, CancellationToken, Task<T>> read,
                CancellationToken cancellationToken = default)
            {
                var counts = Counts;
                var value = await inner.ReadReplaySummaryAsync(inputId, maximumBytes,
                    (admitted, file, token) => read(admitted, new HeldStream(file, Reads), token), cancellationToken);
                return value is ReplaySummaryDocument document
                    ? (T)(object)(document with { Rows = new HeldRows(document.Rows, counts) })
                    : value;
            }
        }

        private sealed class HeldRows(IReadOnlyList<ReplayResultRow> rows, Gate gate) : IReadOnlyList<ReplayResultRow>
        {
            public int Count
            {
                get
                {
                    // Counted on the publisher's own thread without a token: a gate never opened times out, not hangs.
                    if (!gate.Pass(TimeSpan.FromMinutes(1)))
                        throw new TimeoutException("A held count of summary rows was never released.");
                    return rows.Count;
                }
            }

            public ReplayResultRow this[int index] => rows[index];

            public IEnumerator<ReplayResultRow> GetEnumerator() => rows.GetEnumerator();

            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        }

        // Holds callers while closed until it opens or their token is cancelled; reports the first arrival after closing.
        private sealed class Gate
        {
            private readonly object _lock = new();
            private TaskCompletionSource _open = Opened();
            private TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);

            internal Task Entered
            {
                get
                {
                    lock (_lock)
                        return _entered.Task;
                }
            }

            internal void Close()
            {
                lock (_lock)
                {
                    _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }

            internal void Open()
            {
                lock (_lock)
                    _open.TrySetResult();
            }

            internal Task PassAsync(CancellationToken cancellationToken)
            {
                Task open;
                lock (_lock)
                {
                    open = _open.Task;
                    _entered.TrySetResult();
                }
                return open.WaitAsync(cancellationToken);
            }

            // For a caller without a token that cannot await: held on its own thread up to timeout; true if it opened.
            internal bool Pass(TimeSpan timeout) => PassAsync(CancellationToken.None).Wait(timeout);

            private static TaskCompletionSource Opened()
            {
                var opened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                opened.TrySetResult();
                return opened;
            }
        }

        private sealed class HeldStream(Stream inner, Gate gate) : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();

            public override long Position
            {
                get => throw new NotSupportedException();
                set => throw new NotSupportedException();
            }

            public override void Flush()
            {
            }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                await gate.PassAsync(cancellationToken);
                return await inner.ReadAsync(buffer, cancellationToken);
            }

            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }
    }
}
