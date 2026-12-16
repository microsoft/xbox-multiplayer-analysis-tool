// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using CaptureAnalysisEngine;
using XMAT.DataAbstractionLayer;
using XMAT.Operations;
using XMAT.Operations.Analysis;
using XMAT.Operations.Captures;
using XMAT.SharedInterfaces;
using XMAT.Tests.Cli;
using XMAT.Tests.Fixtures;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.XboxLiveCaptureAnalysis;

namespace XMAT.Tests.Operations.Analysis
{
    public sealed class AnalysisInterpretationTests
    {
        [Fact]
        public async Task NativeAndSazInputsShareTheSelectedSessionInterpretationWithoutChangingCalls()
        {
            using var directory = new CliTestDirectory();
            string native = AnalysisInterpretationTestData.WriteXmatcap(directory.Root, "interpretation.xmatcap");
            string saz = AnalysisInterpretationTestData.WriteSaz(directory.Root, "interpretation.saz");

            OperationResult<AnalysisResult> nativeResult = await AnalyzeFile(native);
            OperationResult<AnalysisResult> sazResult = await AnalyzeFile(saz);

            Assert.True(nativeResult.Succeeded, nativeResult.Diagnostics.FirstOrDefault()?.Code);
            Assert.True(sazResult.Succeeded, sazResult.Diagnostics.FirstOrDefault()?.Code);
            AssertInterpretation(AnalysisInterpretationTestData.ExpectedAll, nativeResult.Value.Summary.Interpretation);
            AssertInterpretation(AnalysisInterpretationTestData.ExpectedAll, sazResult.Value.Summary.Interpretation);
            Assert.Equal(nativeResult.Value.Summary.TotalCalls, sazResult.Value.Summary.TotalCalls);
            Assert.Equal(nativeResult.Value.Summary.TotalFindings, sazResult.Value.Summary.TotalFindings);
            Assert.Equal(5, nativeResult.Value.Summary.TotalCalls);
            Assert.DoesNotContain(
                AnalysisInterpretationTestData.Secret,
                JsonSerializer.Serialize(nativeResult.Value.Summary.Interpretation),
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                AnalysisInterpretationTestData.RuleId.ToString("D"),
                JsonSerializer.Serialize(nativeResult.Value.Summary.Interpretation),
                StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task ImportedSazKeepsMeasuredZeroAndAbsentResponseDistinctInStorageAndAnalysis()
        {
            using var directory = new CliTestDirectory();
            string path = AnalysisInterpretationTestData.WriteSaz(directory.Root, "import.saz");
            using var database = new SqLtDatabase();
            database.Initialize();
            IDataTable table = database.CreateTable(WebServiceCaptureMethod.TableName, WebProxyCaptureSchema.CreateFields());
            foreach (ProxyConnectionModel model in FiddlerSazHandler.ImportSazFile(path, CancellationToken.None))
                model.AddToDataTable(AnalysisInterpretationTestData.Device, table);

            var rows = table.Dataset.DataRecords.ToArray();
            IDataRecord Row(long number) => rows.Single(r => r.Int(WebServiceCaptureMethod.FieldKey_RequestNumber) == number);
            var zero = Row(AnalysisInterpretationTestData.Ordinary);
            Assert.False(string.IsNullOrEmpty(zero.Str(WebServiceCaptureMethod.FieldKey_RequestTimestamp)));
            Assert.Equal(zero.Str(WebServiceCaptureMethod.FieldKey_RequestTimestamp),
                zero.Str(WebServiceCaptureMethod.FieldKey_ResponseTimestamp));
            Assert.Equal(string.Empty,
                Row(AnalysisInterpretationTestData.Terminal).Str(WebServiceCaptureMethod.FieldKey_ResponseTimestamp));

            var result = await new AnalyzeCaptureOperation().ExecuteAsync(
                new AnalyzeCaptureRequest(AnalysisInput.FromRecords(rows, AnalysisInterpretationTestData.Device),
                    new AnalysisOptions()), OperationContext.None, CancellationToken.None);
            Assert.True(result.Succeeded, result.Diagnostics.FirstOrDefault()?.Code);
            AssertInterpretation(AnalysisInterpretationTestData.ExpectedAll, result.Value.Summary.Interpretation);
        }

        [Fact]
        public async Task SelectedRecordsKeepMeasuredZeroSeparateFromMissingAndLabelGeneratedCallRows()
        {
            using SqLtDatabase database = AnalysisInterpretationTestData.CreateDatabase();
            string reportDirectory = Path.Join(
                AppContext.BaseDirectory, "HeadlessTestArtifacts", "AnalysisInterpretation-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(reportDirectory);
            try
            {
                var result = await new AnalyzeCaptureOperation().ExecuteAsync(
                    new AnalyzeCaptureRequest(
                        AnalysisInput.FromRecords(
                            AnalysisInterpretationTestData.SelectedRecords(database),
                            AnalysisInterpretationTestData.Device),
                        new AnalysisOptions(ProduceLegacyReports: true, RetainCanonicalResults: true)),
                    new OperationContext(reportDirectory),
                    CancellationToken.None);

                Assert.True(result.Succeeded, result.Diagnostics.FirstOrDefault()?.Code);
                AssertInterpretation(AnalysisInterpretationTestData.ExpectedSelected, result.Value.Summary.Interpretation);
                AssertInterpretation(AnalysisInterpretationTestData.ExpectedSelected, result.Value.Canonical.Interpretation);
                Assert.Equal(3, result.Value.Summary.TotalCalls);
                Assert.Equal(3, result.Value.Summary.Interpretation.DurationSamples.Measured);
                Assert.Equal(1, result.Value.Summary.Interpretation.DurationSamples.MissingOrInvalid);
                CallReportDocument.Endpoint.Call[] calls = result.Value.Canonical.Analysis.Consoles
                    .SelectMany(console => console.Reports.OfType<CallReportDocument>())
                    .SelectMany(report => report.CallEndpoints)
                    .SelectMany(endpoint => endpoint.Calls)
                    .ToArray();
                Assert.Equal(3, calls.Length);
                Assert.Contains(calls, call =>
                    call.Intervention == "None" && call.CapturedElapsedTimeMs == 0);
                Assert.Contains(calls, call =>
                    call.Intervention == "AutoResponder" && call.CapturedElapsedTimeMs == 50);
                Assert.Contains(calls, call =>
                    call.Intervention == "Unknown" && call.CapturedElapsedTimeMs == 30);
                Assert.DoesNotContain(calls, call => call.Intervention == "BreakpointAborted");
                Assert.False(File.Exists(Path.Join(reportDirectory, CaptureAnalysisInterpretationBuilder.ReportScriptName)));
                string script = System.Text.Encoding.UTF8.GetString(
                    CaptureAnalysisInterpretationBuilder.ReportScript(result.Value.Canonical.Interpretation));
                Assert.StartsWith("var analysisInterpretation = ", script, StringComparison.Ordinal);
                Assert.Contains("\"selectedSessions\":4", script, StringComparison.Ordinal);
                Assert.DoesNotContain(AnalysisInterpretationTestData.Secret, script, StringComparison.Ordinal);
                Assert.DoesNotContain(
                    AnalysisInterpretationTestData.RuleId.ToString("D"), script, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                TestFolderCleanup.Delete(reportDirectory);
            }
        }

        [Fact]
        public async Task EmptySelectedInputHasMeasuredZeroCountsWhileAnUncomputedSummaryRemainsNull()
        {
            var result = await new AnalyzeCaptureOperation().ExecuteAsync(
                new AnalyzeCaptureRequest(
                    AnalysisInput.FromRecords(Array.Empty<IDataRecord>(), AnalysisInterpretationTestData.Device),
                    new AnalysisOptions(RetainCanonicalResults: true)),
                OperationContext.None,
                CancellationToken.None);

            Assert.Equal(OperationOutcome.NoAnalyzableData, result.Outcome);
            CaptureAnalysisInterpretation interpretation = result.Value.Summary.Interpretation;
            Assert.NotNull(interpretation);
            Assert.Equal((0L, 0L, 0L, 0L, 0L),
                (interpretation.SelectedSessions, interpretation.ConvertedSessions,
                    interpretation.SkippedConversionSessions, interpretation.DurationSamples.Measured,
                    interpretation.DurationSamples.MissingOrInvalid));
            Assert.All(interpretation.ByIntervention, count => Assert.Equal(0, count.Sessions));
            Assert.Null(new AnalysisSummary(null, null, null, [], 0, 0).Interpretation);
        }

        [Fact]
        public async Task ReportMeasurementDistinguishesInvalidElapsedTimeFromARealZero()
        {
            IDataRecord zeroRecord = MeasurementRecord(101, TimeSpan.Zero);
            TimeSpan invalidDuration = TimeSpan.FromMilliseconds(-1);
            IDataRecord invalidRecord = MeasurementRecord(102, invalidDuration);
            ServiceCallItem zero = WebServiceCaptureRecordConverter.Convert(zeroRecord);
            ServiceCallItem invalid = WebServiceCaptureRecordConverter.Convert(invalidRecord);

            Assert.Equal((ulong?)0, zero.CapturedElapsedTimeMs);
            Assert.Null(invalid.CapturedElapsedTimeMs);
            Assert.Equal(unchecked((ulong)invalidDuration.TotalMilliseconds), invalid.ElapsedCallTimeMs);
            Assert.Equal(zero.CapturedElapsedTimeMs, zero.Copy().CapturedElapsedTimeMs);
            ServiceCallItem invalidCopy = invalid.Copy();
            Assert.Equal(invalid.ElapsedCallTimeMs, invalidCopy.ElapsedCallTimeMs);
            Assert.Null(invalidCopy.CapturedElapsedTimeMs);

            var result = await new AnalyzeCaptureOperation().ExecuteAsync(
                new AnalyzeCaptureRequest(
                    AnalysisInput.FromRecords([zeroRecord, invalidRecord], "duration-validity"),
                    new AnalysisOptions(RetainCanonicalResults: true)),
                OperationContext.None,
                CancellationToken.None);

            Assert.True(result.Succeeded, result.Diagnostics.FirstOrDefault()?.Code);
            CaptureAnalysisInterpretation interpretation = result.Value.Canonical.Interpretation;
            Assert.Equal(
                (2L, 2L, 0L, 1L, 1L),
                (interpretation.SelectedSessions, interpretation.ConvertedSessions,
                    interpretation.SkippedConversionSessions, interpretation.DurationSamples.Measured,
                    interpretation.DurationSamples.MissingOrInvalid));
            CallReportDocument.Endpoint.Call[] calls = result.Value.Canonical.Analysis.Consoles
                .SelectMany(console => console.Reports.OfType<CallReportDocument>())
                .SelectMany(report => report.CallEndpoints)
                .SelectMany(endpoint => endpoint.Calls)
                .ToArray();
            Assert.Equal((ulong?)0, Assert.Single(calls, call => call.Id == 101).CapturedElapsedTimeMs);
            Assert.Null(Assert.Single(calls, call => call.Id == 102).CapturedElapsedTimeMs);
        }

        private static Task<OperationResult<AnalysisResult>> AnalyzeFile(string path) =>
            new AnalyzeCaptureOperation().ExecuteAsync(
                new AnalyzeCaptureRequest(AnalysisInput.FromFile(path), new AnalysisOptions()),
                OperationContext.None,
                CancellationToken.None);

        private static IDataRecord MeasurementRecord(long id, TimeSpan duration)
        {
            var model = new ProxyConnectionModel(
                id,
                "200",
                new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(id),
                duration,
                "https",
                "api.xboxlive.com:443",
                "GET",
                "/analysis/duration/" + id,
                "GET /analysis/duration HTTP/1.1\r\nHost: api.xboxlive.com\r\n" +
                    "x-xbl-api-build-version: adk\r\n\r\n",
                Array.Empty<byte>(),
                "HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n",
                Array.Empty<byte>(),
                "10.0.0.1");
            return AnalyzeCaptureOperation.AnalysisDataRecord.FromProxyModel((int)id, model);
        }

        private static void AssertInterpretation(
            CaptureAnalysisInterpretation expected, CaptureAnalysisInterpretation actual) =>
            Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(actual));
    }
}
