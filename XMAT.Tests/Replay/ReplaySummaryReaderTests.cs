// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using XMAT.Cli;
using XMAT.Operations;
using XMAT.Operations.Replay;
using XMAT.SharedInterfaces;

namespace XMAT.Tests.Replay
{
    // Reads xmat-replay/1 summaries, as CliJson writes them, into rows of fixed words saying only what the file proves;
    // malformed, contradictory or oversize files are refused whole with a fixed code, and other text is never returned.
    public class ReplaySummaryReaderTests
    {
        private const string Canary = "XMATSUMMARYCANARY73";

        // Parts of OneRow: options that a file leaves out or names, a send's verify member, and its verification.
        private const string NoOptions = null;
        private const string DiffOnly = "{\"verifyDiff\":true}";
        private const string NoVerify = "null";
        private const string MatchVerify = "{\"result\":\"match\",\"differences\":[],\"detail\":null}";
        private const string CompleteVerify =
            "{\"result\":\"match\",\"differences\":[],\"detail\":{\"state\":\"complete\",\"file\":\"replays/00001/diff.json\"}}";
        private const string MatchVerification = "{\"state\":\"match\",\"reason\":\"none\"}";

        // One verified send of a replay run, in the form that CliJson writes, with every member that the reader reads.
        private const string OneSend =
            "{\"schema\":\"xmat-replay/1\",\"command\":\"replay\",\"runId\":\"run\"," +
            "\"options\":{\"verify\":true,\"verifyDiff\":false,\"managedProxy\":false,\"raw\":false}," +
            "\"replays\":[{\"id\":1,\"device\":\"d1\",\"request\":7,\"sequence\":null,\"iteration\":1," +
            "\"outcome\":\"completed\",\"status\":200,\"durationMs\":12,\"responseBytes\":5,\"redirects\":0," +
            "\"transport\":\"direct\",\"raw\":false,\"requestBytesWritten\":null,\"managedSendId\":null," +
            "\"managedRefusal\":null,\"code\":null,\"verify\":{\"result\":\"match\",\"differences\":[],\"detail\":null}," +
            "\"verification\":{\"state\":\"match\",\"reason\":\"none\"}}]," +
            "\"totals\":{\"replays\":1,\"completed\":1,\"failed\":0,\"matched\":1,\"mismatched\":0}}";

        [Fact]
        public void TheWritersSummary_ReadsBackAsItsNormalizedRows()
        {
            CliReport report = Report(
                new CliReplay(Selection: "1-2", Repeat: 2, Verify: true, VerifyDiff: true),
                new ReplayItemResult(
                    1, "d1", 7, 1, ReplayOutcome.Completed, 200, TimeSpan.FromMilliseconds(3), 5, 0, null,
                    new ReplayVerification(Array.Empty<string>()),
                    VerificationDisposition: ReplayVerificationDisposition.Matched, VerifyDiffRequested: true),
                new ReplayItemResult(
                    2, "d1", 7, 2, ReplayOutcome.Completed, 404, TimeSpan.Zero, 5, 0, null,
                    new ReplayVerification(new[] { ReplayVerifier.StatusDifference, ReplayVerifier.BodyDifference }),
                    VerificationDisposition: ReplayVerificationDisposition.Mismatched, VerifyDiffRequested: true),
                new ReplayItemResult(
                    3, "d1", 9, 1, ReplayOutcome.Failed, 0, TimeSpan.Zero, 0, 0, ReplaySender.SendFailedCode, null,
                    VerificationDisposition: ReplayVerificationDisposition.NotVerified(ReplayVerificationReason.SendIncomplete),
                    VerifyDiffRequested: true),
                new ReplayItemResult(
                    4, "d1", 9, 2, ReplayOutcome.Completed, 200, TimeSpan.Zero, 5, 0, null, null,
                    VerificationDisposition: ReplayVerificationDisposition.NotVerified(ReplayVerificationReason.CapturedBodyNotKept),
                    VerifyDiffRequested: true));
            report.Replay.Details[1] = VerifyDiffState.Complete;
            report.Replay.Details[2] = VerifyDiffState.Limited;
            report.Warnings.Add(new OperationDiagnostic("replay.test", OperationDiagnosticSeverity.Warning, Canary));

            ReplaySummaryDocument document = Read(CliJson.SerializeReplaySummary(report));

            Assert.Equal(("replay", 4L * ReplaySummaryReader.RetainedBytesPerRow), (document.Command, document.RetainedBytes));
            Assert.Equal(new[] { 1, 2, 3, 4 }, document.Rows.Select(row => row.Ordinal));
            Assert.Equal(new long?[] { 7, 7, 9, 9 }, document.Rows.Select(row => row.RequestNumber));
            Assert.Equal(new int?[] { 1, 2, 1, 2 }, document.Rows.Select(row => row.Iteration));
            Assert.Equal(new[] { "completed", "completed", "failed", "completed" }, document.Rows.Select(row => row.Outcome));
            Assert.Equal(new int?[] { 200, 404, null, 200 }, document.Rows.Select(row => row.StatusCode));
            Assert.Equal(new[] { null, null, ReplaySender.SendFailedCode, null }, document.Rows.Select(row => row.Code));
            Assert.Equal(
                new[]
                {
                    ("match", "none", "", "complete"),
                    ("mismatch", "none", "status,body", "limited"),
                    ("notVerified", "sendIncomplete", "", "unavailable"),
                    ("notVerified", "capturedBodyNotKept", "", "unavailable"),
                },
                document.Rows.Select(Verification));
            Assert.All(document.Rows, row => Assert.Equal(
                ("direct", ReplayResultProjection.CliSummaryEvidence, (long?)null, (string)null),
                (row.Transport, row.Evidence, row.RecordId, row.LogicalSendId)));
            Assert.DoesNotContain(Canary, JsonSerializer.Serialize(document.Rows), StringComparison.Ordinal);
        }

        [Fact]
        public void AManagedRunsSummary_KeepsEachSendsCorrelationAndRefusal()
        {
            Guid first = Guid.NewGuid();
            Guid second = Guid.NewGuid();
            CliReport report = Report(
                new CliReplay(Selection: "3", Repeat: 2, ManagedProxyCaptureId: Guid.NewGuid(), AllowManagedProxy: true),
                new ReplayItemResult(
                    1, "d1", 3, 1, ReplayOutcome.Completed, 200, TimeSpan.Zero, 5, 0, null, null,
                    Transport: ReplayTransportOptions.ManagedName, ManagedSendId: first,
                    VerificationDisposition: ReplayVerificationDisposition.NotRequested, VerifyDiffRequested: false),
                new ReplayItemResult(
                    2, "d1", 3, 2, ReplayOutcome.Failed, 403, TimeSpan.Zero, 0, 0, ReplayOperation.ManagedRouteRefusedCode, null,
                    Transport: ReplayTransportOptions.ManagedName, ManagedSendId: second, ManagedRefusal: "scope",
                    VerificationDisposition: ReplayVerificationDisposition.NotRequested, VerifyDiffRequested: false));

            ReplaySummaryDocument document = Read(CliJson.SerializeReplaySummary(report));

            Assert.Equal(
                new[]
                {
                    (ReplayTransportOptions.ManagedName, first.ToString("N"), (string)null, (string)null, "completed"),
                    (ReplayTransportOptions.ManagedName, second.ToString("N"), "scope", ReplayOperation.ManagedRouteRefusedCode, "failed"),
                },
                document.Rows.Select(row => (row.Transport, row.LogicalSendId, row.ManagedRefusal, row.Code, row.Outcome)));
            Assert.All(document.Rows, row => Assert.Null(row.ManagedHop));
            Assert.All(document.Rows, row => Assert.Equal(
                ("notRequested", "none", "notRequested"),
                (row.Verification.State, row.Verification.Reason, row.Verification.DetailState)));
        }

        // A send without a verdict in a verified run is unknown unless it lacked a complete response; without the run's
        // options only a verdict is known.
        [Fact]
        public void AnOlderSummaryWithoutVerification_SaysOnlyWhatItsFieldsProve()
        {
            CliReport report = Report(
                new CliReplay(Selection: "1-3", Verify: true),
                new ReplayItemResult(
                    1, "d1", 1, 1, ReplayOutcome.Completed, 200, TimeSpan.Zero, 5, 0, null,
                    new ReplayVerification(new[] { ReplayVerifier.BodyDifference })),
                new ReplayItemResult(2, "d1", 2, 1, ReplayOutcome.TimedOut, 0, TimeSpan.Zero, 0, 0, ReplaySender.TimeoutCode, null),
                new ReplayItemResult(
                    3, "d1", 3, 1, ReplayOutcome.Completed, 200, TimeSpan.Zero, 5, 0, null, null,
                    VerificationDisposition: ReplayVerificationDisposition.NotVerified(ReplayVerificationReason.CapturedBodyNotKept)));
            JsonNode summary = JsonNode.Parse(Encoding.UTF8.GetString(CliJson.SerializeReplaySummary(report)));
            foreach (JsonNode replay in summary["replays"].AsArray())
            {
                Assert.True(replay.AsObject().Remove("verification"));
            }

            Assert.Equal(
                new[]
                {
                    ("mismatch", "none", "body", "notRequested"),
                    ("notVerified", "sendIncomplete", "", "notRequested"),
                    ("notVerified", "unknown", "", "notRequested"),
                },
                ReadNode(summary).Rows.Select(Verification));

            Assert.True(summary.AsObject().Remove("options"));
            Assert.Equal(
                new[]
                {
                    ("mismatch", "none", "body", "unknown"),
                    ("unknown", "metadataUnavailable", "", "unknown"),
                    ("unknown", "metadataUnavailable", "", "unknown"),
                },
                ReadNode(summary).Rows.Select(Verification));
        }

        [Fact]
        public void OneSend_IsReadAsItsOneRow()
        {
            ReplayResultRow row = Assert.Single(ReadText(OneSend).Rows);
            Assert.Equal(
                (1, (long?)7, (int?)1, "completed", (int?)200, "direct"),
                (row.Ordinal, row.RequestNumber, row.Iteration, row.Outcome, row.StatusCode, row.Transport));
            Assert.Equal(("match", "none", "", "notRequested"), Verification(row));
        }

        // The intent is the verify option, or verifyDiff:true when an older file omits verify; otherwise unknown. A compose
        // run has no captured responses, so no verdict or reason about one; refusals here are of otherwise valid files.
        [Theory]
        [InlineData("compose", NoOptions, true, MatchVerify, null, "Invalid")]
        [InlineData("compose", NoOptions, true, MatchVerify, MatchVerification, "Invalid")]
        [InlineData("compose", NoOptions, true, NoVerify, "{\"state\":\"notVerified\",\"reason\":\"capturedResponseMissing\"}", "Invalid")]
        [InlineData("compose", NoOptions, true, NoVerify, "{\"state\":\"notVerified\",\"reason\":\"capturedBodyNotKept\"}", "Invalid")]
        [InlineData("compose", NoOptions, true, NoVerify, "{\"state\":\"notVerified\",\"reason\":\"noBaseline\"}", "notVerified,noBaseline,unknown")]
        [InlineData("compose", NoOptions, true, NoVerify, null, "unknown,metadataUnavailable,unknown")]
        [InlineData("compose", "{\"verify\":false}", true, NoVerify, null, "notRequested,none,notRequested")]
        [InlineData("replay", DiffOnly, true, NoVerify, "{\"state\":\"notRequested\",\"reason\":\"none\"}", "Invalid")]
        [InlineData("replay", DiffOnly, true, NoVerify, null, "notVerified,unknown,unavailable")]
        [InlineData("replay", DiffOnly, false, NoVerify, null, "notVerified,sendIncomplete,unavailable")]
        [InlineData("replay", DiffOnly, true, MatchVerify, null, "match,none,unavailable")]
        [InlineData("replay", "{\"verify\":true,\"verifyDiff\":true}", true, MatchVerify, MatchVerification, "match,none,unavailable")]
        [InlineData("replay", "{\"verify\":true,\"verifyDiff\":true}", true, CompleteVerify, MatchVerification, "match,none,complete")]
        [InlineData("replay", "{\"verify\":true,\"verifyDiff\":false}", true, MatchVerify, null, "match,none,notRequested")]
        [InlineData("replay", NoOptions, true, MatchVerify, null, "match,none,unknown")]
        [InlineData("replay", NoOptions, true, NoVerify, null, "unknown,metadataUnavailable,unknown")]
        public void TheRunsEffectiveIntent_DecidesWhatItsVerificationCanSay(
            string command, string options, bool completed, string verify, string verification, string expected)
        {
            string json = OneRow(command, options, completed, verify, verification);

            if (expected == "Invalid")
            {
                Assert.Equal(ReplaySummaryFailure.Invalid, Refusal(json, long.MaxValue));
                return;
            }

            ReplayResultRow row = Assert.Single(ReadText(json).Rows);
            Assert.Equal(
                expected,
                string.Join(",", row.Verification.State, row.Verification.Reason, row.Verification.DetailState));
        }

        // The one-row array of the largest row that any accepted value makes, serialized as Agent Access does: R + 2 bytes
        // per row covers any array. Members and vocabularies are pinned here, so a new one must join this shape first.
        [Fact]
        public void TheRetainedChargeIsTheOneRowArrayOfTheLargestRowThatAnyAcceptedValueMakes()
        {
            string[] outcomes = Enum.GetValues<ReplayOutcome>().Select(ReplayResultProjection.OutcomeName)
                .Append(ReplayResultProjection.UnknownName).Distinct().Order(StringComparer.Ordinal).ToArray();
            string[] codes = ReplayResultProjection.KnownItemCodes.Append(ReplayResultProjection.UnknownName)
                .Order(StringComparer.Ordinal).ToArray();
            string[] states = Enum.GetValues<ReplayVerificationState>().Select(ReplayResultProjection.StateName)
                .Order(StringComparer.Ordinal).ToArray();
            string[] reasons = Enum.GetValues<ReplayVerificationReason>().Select(ReplayResultProjection.ReasonName)
                .Order(StringComparer.Ordinal).ToArray();
            string[] details = Enum.GetValues<VerifyDiffState>().Select(ReplayResultProjection.DetailName)
                .Append(ReplayResultProjection.DetailNotRequestedName).Append(ReplayResultProjection.DetailNotRetainedName)
                .Append(ReplayResultProjection.UnknownName).Distinct().Order(StringComparer.Ordinal).ToArray();
            string[] transports = ReplayResultProjection.KnownTransports.Append(ReplayResultProjection.UnknownName)
                .Order(StringComparer.Ordinal).ToArray();
            string[] refusals = Enum.GetValues<XMAT.WebServiceCapture.Proxy.ManagedReplayRefusal>()
                .Select(XMAT.WebServiceCapture.Proxy.ManagedReplayRefusals.ToCode).Append(ReplayResultProjection.UnknownName)
                .Order(StringComparer.Ordinal).ToArray();
            string[] interventions = Enum.GetNames<XMAT.DataAbstractionLayer.ResponseInterventionKind>()
                .Order(StringComparer.Ordinal).ToArray();

            // The evidence that the row's own description names, of which captureMetadata has no producer yet.
            string[] evidence = [ReplayResultProjection.CliSummaryEvidence, "captureMetadata", ReplayResultProjection.LiveMemoryEvidence];

            Assert.Equal(["completed", "failed", "timedOut", "tooLarge", "unknown"], outcomes);
            Assert.Equal(
                [
                    "replay.managed-route.busy", "replay.managed-route.closed",
                    "replay.managed-route.refused", "replay.proxy.auth-required", "replay.proxy.tunnel-failed",
                    "replay.proxy.unreachable", "replay.raw.alpn", "replay.raw.response-coding",
                    "replay.raw.response-incomplete", "replay.raw.response-invalid", "replay.raw.target-denied",
                    "replay.redirect.insecure", "replay.redirect.limit", "replay.redirect.origin-change",
                    "replay.redirect.unsupported", "replay.response.timeout", "replay.response.too-large",
                    "replay.route-broker-disconnected", "replay.route-broker-failed", "replay.route-broker-identity-invalid",
                    "replay.route-broker-incompatible", "replay.route-broker-invalid-request",
                    "replay.route-broker-invalid-response", "replay.route-broker-unavailable", "replay.send.cancelled",
                    "replay.send.failed", "unknown",
                ],
                codes);
            Assert.Equal(["match", "mismatch", "notRequested", "notVerified", "unavailable", "unknown"], states);
            Assert.Equal(
                ["capturedBodyNotKept", "capturedResponseMissing", "metadataUnavailable", "noBaseline", "none", "sendIncomplete", "unknown"],
                reasons);
            Assert.Equal(["complete", "limited", "notRequested", "notRetained", "unavailable", "unknown"], details);
            Assert.Equal(["connect-to", "direct", "managed", "proxy", "unknown"], transports);
            Assert.Equal(["changed", "loop", "rejected", "scope", "unknown", "unsupported"], refusals);
            Assert.Equal(
                [
                    "AutoResponder", "AutoResponderDrop", "AutoResponderMiss", "AutoResponderReset", "BreakpointAborted",
                    "BreakpointEdited", "BreakpointExpired", "BreakpointLimit", "BreakpointRevoked",
                    "ManagedReplayRefused", "None", "ProxyGenerated", "Unknown",
                ],
                interventions);
            Assert.Equal("ManagedReplayRefused", Longest(interventions));

            var largest = new ReplayResultRow
            {
                Ordinal = int.MinValue,
                RecordId = long.MinValue,
                RequestNumber = long.MinValue,
                Sequence = long.MinValue,
                Iteration = int.MinValue,
                Outcome = Longest(outcomes),
                StatusCode = int.MinValue,
                Code = Longest(codes),
                Verification = new ReplayResultVerification
                {
                    State = Longest(states),
                    Reason = Longest(reasons),
                    Differences = [ReplayVerifier.StatusDifference, ReplayVerifier.BodyDifference],
                    DetailState = Longest(details),
                },
                Transport = Longest(transports),
                LogicalSendId = new string('f', 32),
                ManagedRefusal = Longest(refusals),
                ResponseIntervention = Longest(interventions),
                ManagedHop = int.MinValue,
                Evidence = Longest(evidence),
            };
            byte[] serialized = JsonSerializer.SerializeToUtf8Bytes(largest, XMAT.AgentAccess.AgentJson.Options);

            // Every member of the row is in the shape, under the name that it is returned by.
            static string[] Members(Type type) => type.GetProperties()
                .Select(property => JsonNamingPolicy.CamelCase.ConvertName(property.Name)).Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(
                [
                    "code", "evidence", "iteration", "logicalSendId", "managedHop", "managedRefusal", "ordinal", "outcome",
                    "recordId", "requestNumber", "responseIntervention", "sequence", "statusCode", "transport", "verification",
                ],
                Members(typeof(ReplayResultRow)));
            Assert.Equal(["detailState", "differences", "reason", "state"], Members(typeof(ReplayResultVerification)));
            using JsonDocument shape = JsonDocument.Parse(serialized);
            Assert.Equal(
                Members(typeof(ReplayResultRow)),
                shape.RootElement.EnumerateObject().Select(member => member.Name).Order(StringComparer.Ordinal));
            Assert.Equal(
                Members(typeof(ReplayResultVerification)),
                shape.RootElement.GetProperty("verification").EnumerateObject().Select(member => member.Name)
                    .Order(StringComparer.Ordinal));

            // The row plus its two brackets, measured, not assumed; an empty array's 2 bytes are no row's charge.
            byte[] oneRow = JsonSerializer.SerializeToUtf8Bytes(new[] { largest }, XMAT.AgentAccess.AgentJson.Options);
            Assert.Equal(serialized.Length + "[]".Length, oneRow.Length);
            Assert.Equal(ReplaySummaryReader.RetainedBytesPerRow, oneRow.Length);
        }

        // Another schema or command is unsupported; a repeated member, a wrong kind, range or word, contradicting fields or
        // totals, and anything but one complete JSON value are invalid. The refusal never repeats the file.
        [Theory]
        [InlineData("\"schema\":\"xmat-replay/1\"", "\"schema\":\"xmat-replay/2\"", "Unsupported")]
        [InlineData("\"command\":\"replay\"", "\"command\":\"analyze\"", "Unsupported")]
        [InlineData("{\"schema\"", "{\"schema\":\"xmat-replay/1\",\"schema\"", "Invalid")]
        [InlineData("\"id\":1,", "\"id\":1,\"id\":1,", "Invalid")]
        [InlineData("\"id\":1,", "\"id\":1,\"\\u0069d\":1,", "Invalid")]
        [InlineData("\"verify\":true,", "\"verify\":true,\"verify\":true,", "Invalid")]
        [InlineData("\"verify\":{", "\"verify\":{\"result\":\"match\",", "Invalid")]
        [InlineData("\"id\":1,", "\"id\":0,", "Invalid")]
        [InlineData("\"id\":1,", "\"id\":10001,", "Invalid")]
        [InlineData("\"request\":7", "\"request\":\"7\"", "Invalid")]
        [InlineData("\"status\":200", "\"status\":42", "Invalid")]
        [InlineData("\"status\":200", "\"status\":200.5", "Invalid")]
        [InlineData("\"iteration\":1", "\"iteration\":1001", "Invalid")]
        [InlineData("\"result\":\"match\"", "\"result\":\"same\"", "Invalid")]
        [InlineData("\"differences\":[]", "\"differences\":[\"body\"]", "Invalid")]
        [InlineData("\"detail\":null", "\"detail\":{\"state\":\"complete\",\"file\":\"replays/00001/diff.json\"}", "Invalid")]
        [InlineData("\"state\":\"match\"", "\"state\":\"mismatch\"", "Invalid")]
        [InlineData("\"reason\":\"none\"", "\"reason\":\"noBaseline\"", "Invalid")]
        [InlineData("\"reason\":\"none\"", "\"reason\":\"because\"", "Invalid")]
        [InlineData("\"outcome\":\"completed\"", "\"outcome\":\"failed\"", "Invalid")]
        [InlineData("\"verify\":true,", "\"verify\":false,", "Invalid")]
        [InlineData("\"command\":\"replay\"", "\"command\":\"compose\"", "Invalid")]
        [InlineData("\"transport\":\"direct\"", "\"transport\":\"managed\"", "Invalid")]
        [InlineData("\"managedSendId\":null", "\"managedSendId\":\"0123456789abcdef0123456789abcdef\"", "Invalid")]
        [InlineData("\"raw\":false,\"requestBytesWritten\"", "\"raw\":true,\"requestBytesWritten\"", "Invalid")]
        [InlineData("\"matched\":1", "\"matched\":0", "Invalid")]
        [InlineData("\"replays\":1,", "", "Invalid")]
        [InlineData("\"mismatched\":0}}", "\"mismatched\":0}}{}", "Invalid")]
        [InlineData("\"mismatched\":0}}", "\"mismatched\":0}", "Invalid")]
        [InlineData("{\"schema\"", "/* x */{\"schema\"", "Invalid")]
        public void AnyChangeThatTheFileCannotProve_RefusesTheWholeFile(string find, string replace, string failure)
        {
            Assert.Equal(1, Occurrences(OneSend, find));
            string json = OneSend.Replace(find, replace, StringComparison.Ordinal);

            ReplaySummaryException refusal = Assert.Throws<ReplaySummaryException>(() => ReadText(json));

            Assert.Equal(Enum.Parse<ReplaySummaryFailure>(failure), refusal.Failure);
            Assert.Equal(
                failure == "Unsupported" ? ReplaySummaryReader.UnsupportedCode : ReplaySummaryReader.InvalidCode,
                refusal.Code);
            Assert.Equal("The replay summary was refused.", refusal.Message);
        }

        // Unread members, files, paths, warnings and messages are skipped, and none of their text is returned.
        [Fact]
        public void UnknownWordsAreUnknown_AndOtherTextIsNeverReturned()
        {
            string json = OneSend
                .Replace("\"transport\":\"direct\"", "\"transport\":\"" + Canary + "\"", StringComparison.Ordinal)
                .Replace("\"code\":null", "\"code\":\"" + Canary + "\"", StringComparison.Ordinal)
                .Replace(
                    "\"device\":\"d1\"",
                    "\"device\":\"" + Canary + "\",\"files\":{\"request\":\"C:\\\\" + Canary + "\\\\request.http\"}",
                    StringComparison.Ordinal)
                .Replace(
                    "\"totals\"",
                    "\"warnings\":[{\"code\":\"" + Canary + "\",\"message\":\"" + Canary + "\"}]," +
                        "\"future\":{\"" + Canary + "\":[1,{\"x\":null}]},\"totals\"",
                    StringComparison.Ordinal);

            ReplaySummaryDocument document = ReadText(json);

            ReplayResultRow row = Assert.Single(document.Rows);
            Assert.Equal((ReplayResultProjection.UnknownName, ReplayResultProjection.UnknownName), (row.Transport, row.Code));
            Assert.Equal(("match", "none"), (row.Verification.State, row.Verification.Reason));
            Assert.DoesNotContain(Canary, JsonSerializer.Serialize(document.Rows), StringComparison.Ordinal);
        }

        // One row more than a run can send or the retained budget holds refuses the file; over 32 MiB is refused before
        // parsing, and nesting deeper than 32 is malformed, even in a skipped member.
        [Fact]
        public void RowsAndInputBeyondTheirLimits_AreRefused()
        {
            Assert.Equal(ReplayOptions.MaxSends, ReadText(Rows(ReplaySummaryReader.MaximumRows)).Rows.Count);
            Assert.Equal(ReplaySummaryFailure.LimitExceeded, Refusal(Rows(ReplaySummaryReader.MaximumRows + 1), long.MaxValue));

            const long Three = 3L * ReplaySummaryReader.RetainedBytesPerRow;
            Assert.Equal(3, ReplaySummaryReader.Parse(Encoding.UTF8.GetBytes(Rows(3)), Three, CancellationToken.None).Rows.Count);
            Assert.Equal(ReplaySummaryFailure.LimitExceeded, Refusal(Rows(3), Three - 1));

            // The smallest result budget that a session can have, 16 KiB, holds the 27 rows whose charge it covers, and not 28.
            const long Smallest = 16 * 1024;
            Assert.Equal(27, ReplaySummaryReader.Parse(Encoding.UTF8.GetBytes(Rows(27)), Smallest, CancellationToken.None).Rows.Count);
            Assert.Equal(ReplaySummaryFailure.LimitExceeded, Refusal(Rows(28), Smallest));

            Assert.Equal(
                ReplaySummaryFailure.LimitExceeded,
                Assert.Throws<ReplaySummaryException>(() => ReplaySummaryReader.Parse(
                    new byte[ReplaySummaryReader.MaximumInputBytes + 1], long.MaxValue, CancellationToken.None)).Failure);

            string deep = new string('[', 40) + new string(']', 40);
            Assert.Equal(
                ReplaySummaryFailure.Invalid,
                Refusal(OneSend.Replace("\"totals\"", "\"future\":" + deep + ",\"totals\"", StringComparison.Ordinal), long.MaxValue));
        }

        // A byte order mark is not content, and a cancelled read stops.
        [Fact]
        public async Task ReadAsync_ReadsWithinItsBound_AndStopsWhenCancelled()
        {
            byte[] json = Encoding.UTF8.GetBytes(OneSend);
            using var within = new MemoryStream(json);
            Assert.Single((await ReplaySummaryReader.ReadAsync(
                within, json.Length, long.MaxValue, CancellationToken.None)).Rows);
            using var beyond = new MemoryStream(json);
            Assert.Equal(
                ReplaySummaryFailure.LimitExceeded,
                (await Assert.ThrowsAsync<ReplaySummaryException>(() => ReplaySummaryReader.ReadAsync(
                    beyond, json.Length - 1, long.MaxValue, CancellationToken.None))).Failure);

            byte[] marked = Encoding.UTF8.GetPreamble().Concat(json).ToArray();
            using var markedStream = new MemoryStream(marked);
            Assert.Single((await ReplaySummaryReader.ReadAsync(
                markedStream, marked.Length, long.MaxValue, CancellationToken.None)).Rows);

            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();
            using var cancelled = new MemoryStream(json);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ReplaySummaryReader.ReadAsync(
                cancelled, json.Length, long.MaxValue, cancellation.Token));
        }

        private static CliReport Report(CliReplay options, params ReplayItemResult[] items) => new(CliCommands.Replay, "run")
        {
            Replay = new CliReplayReport(options, CliLimits.Default)
            {
                InputKind = "saz",
                InputSha256 = new string('a', 64),
                Items = items,
            },
        };

        // A compose run's summary of this many sends, none of them verified.
        private static string Rows(int count)
        {
            var json = new StringBuilder(
                "{\"schema\":\"xmat-replay/1\",\"command\":\"compose\",\"options\":{\"verify\":false},\"replays\":[");
            for (int id = 1; id <= count; id++)
            {
                json.Append(id == 1 ? "{\"id\":" : ",{\"id\":").Append(id)
                    .Append(",\"request\":null,\"iteration\":1,\"outcome\":\"completed\",\"status\":200,")
                    .Append("\"transport\":\"direct\",\"raw\":false,\"verify\":null}");
            }

            return json.Append("],\"totals\":{\"replays\":").Append(count).Append(",\"completed\":").Append(count)
                .Append(",\"failed\":0,\"matched\":0,\"mismatched\":0}}").ToString();
        }

        // Null options or verification leave them out; the totals agree with the send.
        private static string OneRow(string command, string options, bool completed, string verify, string verification)
        {
            bool matched = verify.Contains("\"match\"", StringComparison.Ordinal);
            return "{\"schema\":\"xmat-replay/1\",\"command\":\"" + command + "\"" +
                (options == null ? string.Empty : ",\"options\":" + options) +
                ",\"replays\":[{\"id\":1,\"request\":7,\"iteration\":1,\"outcome\":\"" + (completed ? "completed" : "failed") +
                "\",\"status\":" + (completed ? "200" : "null") + ",\"transport\":\"direct\",\"raw\":false,\"code\":" +
                (completed ? "null" : "\"" + ReplaySender.SendFailedCode + "\"") + ",\"verify\":" + verify +
                (verification == null ? string.Empty : ",\"verification\":" + verification) + "}]," +
                "\"totals\":{\"replays\":1,\"completed\":" + (completed ? "1" : "0") + ",\"failed\":" + (completed ? "0" : "1") +
                ",\"matched\":" + (matched ? "1" : "0") + ",\"mismatched\":0}}";
        }

        // The word that takes the most bytes as Agent Access serializes it.
        private static string Longest(IEnumerable<string> words) =>
            words.MaxBy(word => JsonSerializer.SerializeToUtf8Bytes(word, XMAT.AgentAccess.AgentJson.Options).Length);

        private static ReplaySummaryDocument Read(byte[] json) =>
            ReplaySummaryReader.Parse(json, long.MaxValue, CancellationToken.None);

        private static ReplaySummaryDocument ReadText(string json) => Read(Encoding.UTF8.GetBytes(json));

        private static ReplaySummaryDocument ReadNode(JsonNode json) => ReadText(json.ToJsonString());

        private static ReplaySummaryFailure Refusal(string json, long maximumRetainedBytes) =>
            Assert.Throws<ReplaySummaryException>(() =>
                ReplaySummaryReader.Parse(Encoding.UTF8.GetBytes(json), maximumRetainedBytes, CancellationToken.None)).Failure;

        private static (string State, string Reason, string Differences, string DetailState) Verification(ReplayResultRow row) =>
            (row.Verification.State, row.Verification.Reason, string.Join(",", row.Verification.Differences),
                row.Verification.DetailState);

        private static int Occurrences(string text, string value)
        {
            int count = 0;
            for (int index = text.IndexOf(value, StringComparison.Ordinal); index >= 0;
                index = text.IndexOf(value, index + 1, StringComparison.Ordinal))
            {
                count++;
            }

            return count;
        }
    }
}
