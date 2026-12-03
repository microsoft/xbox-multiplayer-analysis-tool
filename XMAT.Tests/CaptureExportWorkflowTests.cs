// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using System.Reflection;
using XMAT.DataAbstractionLayer;
using XMAT.Models;
using XMAT.Operations;
using XMAT.Operations.Analysis;
using XMAT.Operations.Captures;
using XMAT.Operations.Export;
using XMAT.Operations.Processes;
using XMAT.SharedInterfaces;
using XMAT.Telemetry;
using XMAT.Tests.Cli;
using XMAT.Tests.Fixtures;
using XMAT.Tests.Operations.Analysis;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using static XMAT.Tests.Operations.Export.ExportTestData;

namespace XMAT.Tests
{
    // A GUI export holds the data-operation lease from its snapshot to its result, confirms what it will export (with
    // the counts) before it asks for a file, asks for consent before writing a sanitized archive, and always disposes its
    // snapshot and releases the lease. File > Export exports every session of the selected tab and never another tab's.
    public class CaptureExportWorkflowTests
    {
        // Three of four sessions are selected; the live capture has not recorded the third one's response yet. Stop waits
        // for the export, and a snapshot that fails to close keeps neither the lease nor the result from the user.
        [Fact]
        public async Task Export_ConfirmsTheCountsAndRunsTheSharedOperationUnderTheLease()
        {
            var app = new CaptureAppModel();
            ICaptureDeviceContext tab = Tab(app, "Game PC");
            var snapshot = new Snapshot(
                true, Session(1), Session(2), Session(3, responseHeaders: false, responseTimestamp: false), Session(4))
            {
                DisposeFailure = new IOException("Simulated close failure."),
            };
            CaptureSelectionSpec selection = Selection(keys: ImmutableHashSet.Create(Key(1), Key(2), Key(3)));
            var dialogs = new Dialogs { Destination = new("subset.xmatcap", CaptureExportFormat.Xmatcap, true) };
            var operation = new Operation(app);

            await Workflow(dialogs, snapshot, operation).RunAsync(app, tab, selection, sanitizedOnly: false);

            Assert.Equal(new[] { "confirm Game PC", "destination", "progress", "result" }, dialogs.Calls);
            Assert.Equal(new CaptureExportCounts(4, 4, 3, 2, 0, 0, 1, 1), dialogs.Counts);
            ExportCaptureRequest request = operation.Request;
            Assert.Same(snapshot, request.Snapshot);
            Assert.Same(selection, request.Selection);
            Assert.Equal(
                ((string)null, CaptureExportFormat.Xmatcap, "subset.xmatcap", true, AnalysisLimits.Default, false),
                (request.InputPath, request.Format, request.OutputPath, request.ReplaceExisting, request.Limits,
                    request.AllowUnprotectedOutput));
            Assert.True(operation.LeaseHeld, "The export must hold the data-operation lease while it runs.");
            Assert.False(operation.StopAllowed, "Stop must wait for the export.");
            Assert.True(operation.SnapshotOpen, "The snapshot must stay open until the export completes.");
            AssertReleased(app, snapshot);
        }

        // Busy: nothing is snapshotted. Nothing eligible (a live session without a recorded response): no file is asked
        // for. Otherwise the export stops at the dialog that the user cancels.
        [Theory]
        [InlineData("busy")]
        [InlineData("nothing")]
        [InlineData("confirm")]
        [InlineData("destination")]
        [InlineData("consent")]
        public async Task Export_WritesNothingWhenBusyEmptyOrCancelled(string step)
        {
            var app = new CaptureAppModel();
            var snapshot = new Snapshot(true, Session(1, responseTimestamp: step != "nothing"));
            var dialogs = new Dialogs
            {
                Confirm = step != "confirm",
                Destination = step == "destination"
                    ? null
                    : new CaptureExportDestination("subset.saz", CaptureExportFormat.SanitizedSaz, false),
                Consent = false,
            };
            var operation = new Operation(app);
            IDisposable busy = null;
            if (step == "busy")
            {
                Assert.True(app.TryBeginCaptureDataOperation(out busy));
            }

            using (busy)
            {
                await Workflow(dialogs, snapshot, operation)
                    .RunAsync(app, Tab(app, "Game PC"), Selection(), sanitizedOnly: false);
            }

            Assert.Equal(step, dialogs.Calls[^1].Split(' ')[0]);
            Assert.Equal(step == "busy" ? 0 : 1, snapshot.Tabs.Count);
            Assert.Null(operation.Request);
            AssertReleased(app, snapshot);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task FileExport_ExportsEverySessionOfTheSelectedTabOnly(bool sanitized)
        {
            var app = new CaptureAppModel();
            Tab(app, "Console");
            ICaptureDeviceContext selected = Tab(app, "Game PC");
            var snapshot = new Snapshot(true, Session(1));
            var dialogs = new Dialogs
            {
                Destination = new("tab.saz", sanitized ? CaptureExportFormat.SanitizedSaz : CaptureExportFormat.Saz, false),
            };
            var operation = new Operation(app);

            await Workflow(dialogs, snapshot, operation).RunForSelectedTabAsync(app, sanitized);

            Assert.Same(selected, Assert.Single(snapshot.Tabs));
            Assert.Equal(
                sanitized
                    ? new[] { "confirm Game PC", "destination sanitized", "consent", "progress", "result" }
                    : new[] { "confirm Game PC", "destination", "progress", "result" },
                dialogs.Calls);
            CaptureSelectionSpec all = operation.Request.Selection;
            Assert.True(
                ProcessFilter.IsEmpty(all.Process) && all.Host.Include == null && all.Host.Exclude.IsDefaultOrEmpty &&
                    all.Statuses == null && all.Methods == null && all.Keys == null && !all.MatchNone,
                "File > Export ignores the capture list's filters.");
            AssertReleased(app, snapshot);
        }

        [Theory]
        [InlineData("source", nameof(CaptureExportFormat.Saz), "export.output.is-source")]
        [InlineData("source", nameof(CaptureExportFormat.SanitizedSaz), "export.output.is-source")]
        [InlineData("alias-saz", nameof(CaptureExportFormat.Saz), "export.output.is-source")]
        [InlineData("alias-xmatcap", nameof(CaptureExportFormat.Xmatcap), "export.output.is-source")]
        [InlineData("other-tab", nameof(CaptureExportFormat.Saz), "export.output.open-capture")]
        public async Task ImportedSazExport_RefusesItsSourceAliasesAndAnotherOpenImport(
            string destinationKind,
            string formatName,
            string expectedCode)
        {
            await using var fixture = new ImportedExportFixture();
            string source = fixture.WriteSaz("imported-source.saz", requests: 1);
            string destination = source;
            if (destinationKind.StartsWith("alias", StringComparison.Ordinal))
            {
                destination = fixture.PathOf(
                    destinationKind == "alias-xmatcap" ? "source-alias.xmatcap" : "source-alias.saz");
                CaptureAppModelTests.CreateHardLink(destination, source);
            }
            await fixture.ImportAsync(source);
            string otherSource = null;
            if (destinationKind == "other-tab")
            {
                otherSource = fixture.WriteSaz("exporting-import.saz", requests: 2);
                await fixture.ImportAsync(otherSource);
            }
            byte[] sourceBefore = File.ReadAllBytes(source);
            byte[] destinationBefore = File.ReadAllBytes(destination);
            byte[] otherBefore = otherSource == null ? null : File.ReadAllBytes(otherSource);

            OperationResult<ExportCaptureResult> result = await fixture.ExportAsync(
                destination,
                Enum.Parse<CaptureExportFormat>(formatName),
                replaceExisting: true);

            Assert.Equal(OperationOutcome.Conflict, result.Outcome);
            Assert.Contains(result.Diagnostics, diagnostic => diagnostic.Code == expectedCode);
            Assert.False(result.Value?.Published ?? false);
            Assert.Equal(sourceBefore, File.ReadAllBytes(source));
            Assert.Equal(destinationBefore, File.ReadAllBytes(destination));
            if (otherSource != null)
            {
                Assert.Equal(otherBefore, File.ReadAllBytes(otherSource));
            }
            fixture.AssertNoStaging();
        }

        [Theory]
        [InlineData(nameof(CaptureExportFormat.Xmatcap), "new-copy.xmatcap")]
        [InlineData(nameof(CaptureExportFormat.Saz), "new-copy.saz")]
        [InlineData(nameof(CaptureExportFormat.SanitizedSaz), "new-sanitized.saz")]
        public async Task ImportedSazExport_NewDestinationSucceeds(
            string formatName,
            string outputName)
        {
            await using var fixture = new ImportedExportFixture();
            string source = fixture.WriteSaz("new-destination-source.saz", requests: 1);
            byte[] sourceBefore = File.ReadAllBytes(source);
            string destination = fixture.PathOf(outputName);
            await fixture.ImportAsync(source);

            OperationResult<ExportCaptureResult> result = await fixture.ExportAsync(
                destination,
                Enum.Parse<CaptureExportFormat>(formatName),
                replaceExisting: false);

            Assert.Equal(OperationOutcome.Succeeded, result.Outcome);
            Assert.True(result.Value.Published);
            Assert.True(File.Exists(destination));
            Assert.Equal(sourceBefore, File.ReadAllBytes(source));
            fixture.AssertNoStaging();
        }

        // A file name of the other format is refused with a message before anything is written, and the save dialog
        // opens again.
        [Theory]
        [InlineData("subset.saz", nameof(CaptureExportFormat.Xmatcap), "subset.xmatcap")]
        [InlineData("subset.xmatcap", nameof(CaptureExportFormat.Saz), "subset.saz")]
        [InlineData("subset.XMATCAP", nameof(CaptureExportFormat.SanitizedSaz), "subset.SAZ")]
        public async Task Export_RefusesAFileNameOfTheOtherFormatAndAsksAgain(string mislabeled, string formatName, string labeled)
        {
            var app = new CaptureAppModel();
            CaptureExportFormat format = Enum.Parse<CaptureExportFormat>(formatName);
            var snapshot = new Snapshot(true, Session(1));
            var dialogs = new Dialogs { Destination = new(labeled, format, false) };
            dialogs.Destinations.Enqueue(new(mislabeled, format, false));
            var operation = new Operation(app);

            await Workflow(dialogs, snapshot, operation).RunAsync(app, Tab(app, "Game PC"), Selection(), sanitizedOnly: false);

            Assert.Equal(
                new[] { "destination", "failure " + CaptureExportErrorCodes.FormatMismatch, "destination" },
                dialogs.Calls.Skip(1).Take(3));
            Assert.Equal((labeled, format), (Assert.Single(operation.Requests).OutputPath, operation.Request.Format));
            AssertReleased(app, snapshot);
        }

        // Where staging cannot be made private, the export asks once about this destination: yes repeats the same export
        // with the exception allowed, no publishes nothing, and a cleanup failure never leads to the question. Nothing is
        // remembered: the next export asks again.
        [Theory]
        [InlineData(null, false, "progress|result")]
        [InlineData(nameof(OperationOutcome.Failed), true, "progress|unprotected subset.saz|progress|result")]
        [InlineData(nameof(OperationOutcome.Failed), false, "progress|unprotected subset.saz")]
        [InlineData(nameof(OperationOutcome.CleanupFailed), true, "progress|failure " + CaptureExportErrorCodes.OutputUnprotected)]
        public async Task Export_AsksOnceBeforePublishingWhereAccessCannotBeRestricted(string outcome, bool allow, string calls)
        {
            var reporter = new TelemetryReporter();
            using var telemetry = new XmatTelemetryService(reporter, _ => { });
            var app = new CaptureAppModel();
            var snapshot = new Snapshot(true, Session(1));
            var dialogs = new Dialogs { AllowUnprotected = allow, Destination = new("subset.saz", CaptureExportFormat.Saz, true) };
            var operation = new Operation(app);
            CaptureExportWorkflow workflow = Workflow(dialogs, snapshot, operation, telemetry);
            for (var export = 0; export < 2; export++)
            {
                dialogs.Calls.Clear();
                operation.Requests.Clear();
                if (outcome != null)
                {
                    operation.Failures.Enqueue((Enum.Parse<OperationOutcome>(outcome), CaptureExportErrorCodes.OutputUnprotected));
                }

                await workflow.RunAsync(app, Tab(app, "Game PC"), Selection(), sanitizedOnly: false);

                Assert.Equal(calls.Split('|'), dialogs.Calls.Skip(2));
                Assert.Equal(calls.Split('|').Count(call => call == "progress"), operation.Requests.Count);
                Assert.Equal(
                    operation.Requests.Select((_, index) => operation.Requests[0] with { AllowUnprotectedOutput = index > 0 }),
                    operation.Requests);
            }

            AssertReleased(app, snapshot);
#if XMAT_PRODUCT_TELEMETRY
            Assert.Equal(2, reporter.Events.Count(item => item.Kind == TelemetryEventKind.OperationStarted));
            var completions = reporter.Events.Where(item => item.Kind == TelemetryEventKind.OperationCompleted).ToArray();
            Assert.Equal(2, completions.Length);
            Assert.All(completions, item => Assert.Equal(
                outcome == nameof(OperationOutcome.CleanupFailed) ? TelemetryOutcome.Failed
                    : outcome != null && !allow ? TelemetryOutcome.Cancelled : TelemetryOutcome.Succeeded,
                item.Outcome));
#endif
        }

#if XMAT_PRODUCT_TELEMETRY
        [Theory]
        [InlineData(nameof(CaptureExportFormat.Saz), "subset.saz", nameof(TelemetryOperationKind.ExportSaz))]
        [InlineData(nameof(CaptureExportFormat.SanitizedSaz), "subset.saz", nameof(TelemetryOperationKind.ExportSanitizedSaz))]
        [InlineData(nameof(CaptureExportFormat.Xmatcap), "subset.xmatcap", nameof(TelemetryOperationKind.ExportCaptures))]
        public async Task ExportTelemetry_TracksTheChosenFormatAndPublishedSize(string format, string path, string kind)
        {
            var reporter = new TelemetryReporter();
            using var telemetry = new XmatTelemetryService(reporter, _ => { });
            var app = new CaptureAppModel();
            var snapshot = new Snapshot(true, Session(1));
            var dialogs = new Dialogs { Destination = new(path, Enum.Parse<CaptureExportFormat>(format), false) };
            await Workflow(dialogs, snapshot, new Operation(app), telemetry)
                .RunAsync(app, Tab(app, "private device name"), Selection(), sanitizedOnly: false);

            var start = Assert.Single(reporter.Events, item => item.Kind == TelemetryEventKind.OperationStarted);
            var completion = Assert.Single(reporter.Events, item => item.Kind == TelemetryEventKind.OperationCompleted);
            Assert.Equal(Enum.Parse<TelemetryOperationKind>(kind), start.Operation);
            Assert.Equal(TelemetryEntryPoint.Menu, start.EntryPoint);
            Assert.Equal(start.OperationId, completion.OperationId);
            Assert.Equal(TelemetryOutcome.Succeeded, completion.Outcome);
            Assert.Equal(TelemetrySizeBucket.BelowOneMb, completion.FileSize);
            Assert.DoesNotContain(reporter.Events.SelectMany(item => item.Attributes(telemetry.SessionId)),
                attribute => attribute.Value.ToString().Contains("private device name", StringComparison.Ordinal));
        }
#endif

        // The GUI exports a large stored session: its row holds about 32 MiB of base64. The fixture has a fixed size, so it
        // stays small whatever the default limits; CaptureExportSnapshotTests reads rows larger than an explicit record
        // limit.
        [Fact]
        public async Task FileExport_WritesALargeStoredSession()
        {
            using var directory = new CliTestDirectory();
            byte[] body = new byte[(24 * 1024 * 1024) + 65536];
            var large = new ProxyConnectionModel(
                1, "200", new DateTime(2026, 11, 4, 0, 0, 0, DateTimeKind.Utc), TimeSpan.FromMilliseconds(25), "https",
                "large.test:443", "GET", "/large", "GET https://large.test/large HTTP/1.1\r\nHost: large.test\r\n\r\n",
                Array.Empty<byte>(), "HTTP/1.1 200 OK\r\n\r\n", body, ProcessCaptures.ClientIp);
            using var database = new SqLtReadonlyDatabase(
                CaptureExportViewTests.WriteCapture(directory.Root, "large.xmatcap", new[] { large }));
            var controller = new WebServiceDeviceCaptureController(ProcessCaptures.Device, DeviceType.LocalPC, true);
            controller.LoadCaptureDataset(database.TableByName(WebServiceCaptureMethod.TableName).Dataset);
            var app = new CaptureAppModel();
            Tab(app, ProcessCaptures.Device, controller);
            string output = Path.Join(directory.Root, "large-copy.xmatcap");
            var dialogs = new Dialogs { Destination = new(output, CaptureExportFormat.Xmatcap, false) };

            await CaptureExportWorkflow.For(dialogs).RunForSelectedTabAsync(app, sanitizedOnly: false);

            Assert.Equal(OperationOutcome.Succeeded, dialogs.Result.Outcome);
            Assert.Equal(new long[] { 1 }, XmatExportTests.RequestNumbers(output));
        }

        // The last message tells what happened to the file: N of the capture's M sessions exported, with a warning when
        // the file could not be made private; exported although cleanup failed; or not changed. A failure is described by
        // its code, never with the operation's own text.
        [Theory]
        [InlineData(null, true, true, "EXPORT_COMPLETE")]
        [InlineData(null, true, false, "EXPORT_UNPROTECTED_WARNING")]
        [InlineData("export.cleanup.failed", true, true, "EXPORT_PUBLISHED_CLEANUP_FAILED")]
        [InlineData("export.cleanup.failed", false, null, "EXPORT_ERROR_CLEANUP")]
        [InlineData(CaptureExportErrorCodes.TextAmbiguous, false, null, "CAPTURE_TEXT_EXPORT_POLICY_REQUIRED")]
        [InlineData("export.not-yet-known", false, null, "EXPORT_ERROR_UNKNOWN")]
        public void ResultMessage_IsLocalizedByCodeAndTruthfulAboutTheFile(
            string code, bool published, bool? outputProtected, string key)
        {
            Localization.LoadLanguage("en-us");
            var value = new ExportCaptureResult(
                CaptureExportFormat.Saz, Selection(), new CaptureExportCounts(9, 6, 4, 3, published ? 2 : 0, 1, 1, 1), null, null,
                null, "records", null, null, null, published, outputProtected);
            OperationResult<ExportCaptureResult> result = code == null
                ? OperationResult<ExportCaptureResult>.Success(value)
                : new OperationResult<ExportCaptureResult>(
                    code == "export.cleanup.failed" ? OperationOutcome.CleanupFailed : OperationOutcome.Failed,
                    value,
                    new[] { new OperationDiagnostic(code, OperationDiagnosticSeverity.Error, "operation-text-canary") });

            string message = MainWindow.ExportResultMessage(result);
            bool Says(string text, params object[] values) =>
                message.Contains(Localization.GetLocalizedString(text, values), StringComparison.Ordinal);

            Assert.True(Says(key, 2L, 9L), key);
            Assert.Equal(published, Says("EXPORT_COMPLETE", 2L, 9L));
            Assert.Equal(!published, Says("EXPORT_UNCHANGED"));
            Assert.Equal(outputProtected == false, Says("EXPORT_UNPROTECTED_WARNING"));
            Assert.DoesNotContain("operation-text-canary", message, StringComparison.Ordinal);
            Assert.DoesNotContain("NO_IMPL_", message, StringComparison.Ordinal);
        }

        // Sessions loaded from a capture saved before XMAT recorded header history have an unknown history. The consent to
        // a sanitized archive warns with the number of them that the selection exports, from the snapshot's metadata
        // alone, and the completion message reports how many the archive holds. The sessions that the selection leaves
        // out count in neither, and the export still succeeds.
        [Fact]
        public async Task SanitizedExport_WarnsOfUnknownHeaderHistoryBeforeAndAfterWriting()
        {
            Localization.LoadLanguage("en-us");
            using var directory = new CliTestDirectory();
            using var database = new SqLtReadonlyDatabase(ProcessCaptures.WriteXmatcap(
                directory.Root, "legacy.xmatcap", ProcessCaptures.MixedSessions, legacy: true));
            var controller = new WebServiceDeviceCaptureController(ProcessCaptures.Device, DeviceType.LocalPC, true);
            controller.LoadCaptureDataset(database.TableByName(WebServiceCaptureMethod.TableName).Dataset);
            var app = new CaptureAppModel();
            ICaptureDeviceContext tab = Tab(app, ProcessCaptures.Device, controller);
            var dialogs = new Dialogs
            {
                Destination = new(Path.Join(directory.Root, "legacy.saz"), CaptureExportFormat.SanitizedSaz, false),
            };

            await CaptureExportWorkflow.For(dialogs).RunAsync(
                app, tab, Selection(process: ProcessFilterTestSupport.Spec(new[] { "Game.exe" })), sanitizedOnly: false);

            Assert.Equal(
                new[] { "confirm " + ProcessCaptures.Device, "destination", "consent", "progress", "result" },
                dialogs.Calls);
            Assert.Equal(4L, dialogs.UnknownHeaderProvenanceSessions);
            Assert.Equal(OperationOutcome.Succeeded, dialogs.Result.Outcome);
            Assert.Equal(4, SazArchive.UnknownHeaderProvenanceSessions(dialogs.Result.Value.Sanitization));
            Assert.Equal(
                "export.sanitization.header-provenance-unknown",
                Assert.Single(dialogs.Result.Diagnostics).Code);
            Assert.Contains(
                "Header history is unknown for 4 exported sessions. Earlier processing may have discarded context needed " +
                    "to recognize secrets. Sanitization inspected the data available; review the archive before sharing.",
                MainWindow.ExportResultMessage(dialogs.Result),
                StringComparison.Ordinal);
        }

        // The consent to a sanitized archive first warns how many of the sessions to export have an unknown header history,
        // and is the usual question alone when none has.
        [Fact]
        public void SanitizedConsent_WarnsFirstOfUnknownHeaderHistory()
        {
            Localization.LoadLanguage("en-us");
            MethodInfo consent = typeof(MainWindow).GetMethod(
                "SanitizedExportConfirmation", BindingFlags.Static | BindingFlags.NonPublic);
            Assert.NotNull(consent);

            var none = (string)consent.Invoke(null, new object[] { 0L });
            var some = (string)consent.Invoke(null, new object[] { 3L });

            string question = Localization.GetLocalizedString("SANITIZED_EXPORT_CONFIRM");
            Assert.Equal(question, none);
            Assert.StartsWith(
                "Header history is unknown for 3 of the sessions to export. Earlier processing may have discarded context " +
                    "needed to recognize secrets.",
                some,
                StringComparison.Ordinal);
            Assert.EndsWith(question, some, StringComparison.Ordinal);
        }

        // The completion message reports a sanitized archive's sessions whose header history is unknown only when the
        // archive was published, also when cleanup failed afterwards; a failed or cancelled export never claims that
        // sessions were exported.
        [Theory]
        [InlineData(null, true)]
        [InlineData("export.cleanup.failed", true)]
        [InlineData(CaptureExportErrorCodes.WriteFailed, false)]
        [InlineData("export.cancelled", false)]
        public void ResultMessage_ReportsUnknownHeaderHistoryOnlyForAPublishedArchive(string code, bool published)
        {
            Localization.LoadLanguage("en-us");
            var sanitization = new SanitizedExportSummary { Sessions = 3 };
            SazArchive.SetUnknownHeaderProvenanceSessions(sanitization, 2);
            var value = new ExportCaptureResult(
                CaptureExportFormat.SanitizedSaz, Selection(), new CaptureExportCounts(3, 3, 3, 3, published ? 3 : 0, 0, 0, 0),
                null, null, sanitization, "records", null, published ? 1L : null, published ? "sha256" : null, published,
                published ? true : null);
            OperationResult<ExportCaptureResult> result = code switch
            {
                null => OperationResult<ExportCaptureResult>.Success(value),
                "export.cancelled" => new OperationResult<ExportCaptureResult>(
                    OperationOutcome.Cancelled,
                    value,
                    new[] { new OperationDiagnostic(code, OperationDiagnosticSeverity.Info, "Operation text.") }),
                _ => new OperationResult<ExportCaptureResult>(
                    code == "export.cleanup.failed" ? OperationOutcome.CleanupFailed : OperationOutcome.Failed,
                    value,
                    new[] { new OperationDiagnostic(code, OperationDiagnosticSeverity.Error, "Operation text.") }),
            };

            string message = MainWindow.ExportResultMessage(result);

            Assert.Equal(
                published,
                message.Contains("Header history is unknown for 2 exported sessions.", StringComparison.Ordinal));
        }

        private static ICaptureDeviceContext Tab(CaptureAppModel app, string name, IDeviceCaptureController controller = null)
        {
            var tab = new TestCaptureContext(controller, name, readOnly: false, DeviceType.LocalPC);
            app.CaptureDeviceContexts.Add(tab);
            app.SelectedDeviceContext = tab;
            return tab;
        }

        private static CaptureExportWorkflow Workflow(
            Dialogs dialogs, Snapshot snapshot, Operation operation, XmatTelemetryService telemetry = null) =>
            new(dialogs, tab =>
            {
                snapshot.Tabs.Add(tab);
                return snapshot;
            }, operation, telemetry);

        private sealed class TelemetryReporter : ITelemetryReporter
        {
            internal List<TelemetryEvent> Events { get; } = new();
            public void Send(TelemetryEvent item, Guid sessionId) => Events.Add(item);
            public void Revoke() => Events.Clear();
            public void Dispose() { }
        }

        // Each snapshot that the export took is disposed once, and Stop and the lease are free again.
        private static void AssertReleased(CaptureAppModel app, Snapshot snapshot)
        {
            Assert.Equal(snapshot.Tabs.Count, snapshot.Disposals);
            Assert.True(app.CanStopCaptures, "The export must let Stop run again.");
            Assert.True(app.TryBeginCaptureDataOperation(out IDisposable next), "The export must release the lease.");
            next.Dispose();
        }

        private sealed class ImportedExportFixture : IAsyncDisposable
        {
            private readonly XMAT.Tests.Operations.Export.ExportTestDirectory _directory = new();
            private readonly SqLtDatabase _database = new();
            private readonly IDataTable _table;
            private readonly CaptureAppModel _app = new();

            internal ImportedExportFixture()
            {
                _database.Initialize();
                _table = _database.CreateTable(
                    WebServiceCaptureMethod.TableName,
                    WebProxyCaptureSchema.CreateFields());
            }

            internal string PathOf(string name) => _directory.PathOf(name);

            internal string WriteSaz(string name, int requests) =>
                SyntheticCaptures.WriteSaz(
                    _directory.Root,
                    name,
                    new SyntheticSazOptions(RequestsPerConsole: requests));

            internal async Task ImportAsync(string path)
            {
                await _app.ImportDataCapturesAsync(
                    ImportType.Fiddler,
                    path,
                    (source, target) => WebServiceCaptureMethod.MethodInstance.ImportFromFiddlerAsync(
                        source,
                        target,
                        _table));
                var controller = Assert.IsType<WebServiceDeviceCaptureController>(
                    _app.SelectedDeviceContext.CaptureController);
                FieldInfo dataTable = typeof(WebServiceDeviceCaptureController)
                    .GetField("_dataTable", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.NotNull(dataTable);
                dataTable.SetValue(controller, _table);
            }

            internal async Task<OperationResult<ExportCaptureResult>> ExportAsync(
                string destination,
                CaptureExportFormat format,
                bool replaceExisting)
            {
                var dialogs = new Dialogs
                {
                    Destination = new CaptureExportDestination(destination, format, replaceExisting),
                };
                await CaptureExportWorkflow.For(dialogs).RunForSelectedTabAsync(_app, sanitizedOnly: false);
                return dialogs.Result;
            }

            internal void AssertNoStaging() =>
                Assert.DoesNotContain(
                    Directory.GetFileSystemEntries(_directory.Root),
                    path => Path.GetFileName(path).Contains(".export-", StringComparison.Ordinal));

            public async ValueTask DisposeAsync()
            {
                using (_directory)
                using (_database)
                {
                    while (_app.CaptureDeviceContexts.Count != 0)
                    {
                        await _app.RemoveDeviceContextAsync(_app.CaptureDeviceContexts[^1]);
                    }
                }
            }
        }

        // Records each dialog (the confirmation with its tab) and answers as configured; the save dialog first answers with
        // the queued Destinations.
        private sealed class Dialogs : ICaptureExportDialogService
        {
            internal List<string> Calls { get; } = new();
            internal bool Confirm { get; init; } = true;
            internal CaptureExportDestination Destination { get; init; } = new("subset.saz", CaptureExportFormat.Saz, false);
            internal Queue<CaptureExportDestination> Destinations { get; } = new();
            internal bool Consent { get; init; } = true;
            internal bool AllowUnprotected { get; init; }
            internal CaptureExportCounts Counts { get; private set; }
            internal long? UnknownHeaderProvenanceSessions { get; private set; }
            internal OperationResult<ExportCaptureResult> Result { get; private set; }

            public Task ShowBusyAsync() => Record("busy", Task.CompletedTask);

            public Task ShowNothingToExportAsync(CaptureExportCounts counts) => Record("nothing", Task.CompletedTask, counts);

            public Task<bool> ConfirmAsync(string tabName, CaptureExportCounts counts) =>
                Record("confirm " + tabName, Task.FromResult(Confirm), counts);

            public Task<CaptureExportDestination> ChooseDestinationAsync(bool sanitizedOnly) =>
                Record(
                    sanitizedOnly ? "destination sanitized" : "destination",
                    Task.FromResult(Destinations.Count > 0 ? Destinations.Dequeue() : Destination));

            public Task<bool> ConfirmSanitizedAsync() => Record("consent", Task.FromResult(Consent));

            // The consent with the number of sessions to export whose header history is unknown, which it keeps.
            public Task<bool> ConfirmSanitizedAsync(long unknownHeaderProvenanceSessions)
            {
                UnknownHeaderProvenanceSessions = unknownHeaderProvenanceSessions;
                return Record("consent", Task.FromResult(Consent));
            }

            public Task<bool> ConfirmUnprotectedAsync(string path) =>
                Record("unprotected " + path, Task.FromResult(AllowUnprotected));

            public Task<OperationResult<ExportCaptureResult>> RunWithProgressAsync(
                Func<IProgress<OperationProgress>, CancellationToken, Task<OperationResult<ExportCaptureResult>>> export) =>
                Record("progress", export(null, CancellationToken.None));

            public Task ShowResultAsync(OperationResult<ExportCaptureResult> result)
            {
                Result = result;
                return Record(result.Succeeded ? "result" : "failure " + result.Diagnostics[0].Code, Task.CompletedTask);
            }

            private T Record<T>(string call, T answer, CaptureExportCounts counts = null)
            {
                Calls.Add(call);
                Counts = counts ?? Counts;
                return answer;
            }
        }

        // Records each request, and whether the lease was held, Stop allowed and the snapshot open while it ran. Each
        // queued failure answers one run; otherwise the export publishes, unprotected only where allowed.
        private sealed class Operation(CaptureAppModel app) : IOperation<ExportCaptureRequest, ExportCaptureResult>
        {
            internal List<ExportCaptureRequest> Requests { get; } = new();
            internal ExportCaptureRequest Request => Requests.Count == 0 ? null : Requests[^1];
            internal Queue<(OperationOutcome Outcome, string Code)> Failures { get; } = new();
            internal bool LeaseHeld { get; private set; }
            internal bool StopAllowed { get; private set; }
            internal bool SnapshotOpen { get; private set; }

            public Task<OperationResult<ExportCaptureResult>> ExecuteAsync(
                ExportCaptureRequest request, OperationContext context, CancellationToken cancellationToken)
            {
                Requests.Add(request);
                LeaseHeld = !app.TryBeginCaptureDataOperation(out IDisposable other);
                other?.Dispose();
                StopAllowed = app.CanStopCaptures;
                SnapshotOpen = ((Snapshot)request.Snapshot).Disposals == 0;
                bool failed = Failures.TryDequeue(out (OperationOutcome Outcome, string Code) failure);
                var value = new ExportCaptureResult(
                    request.Format, request.Selection, null, null, null, null, "records", null, failed ? null : 1,
                    failed ? null : "sha256", !failed, failed ? null : !request.AllowUnprotectedOutput);
                return Task.FromResult(failed
                    ? new OperationResult<ExportCaptureResult>(
                        failure.Outcome,
                        value,
                        new[] { new OperationDiagnostic(failure.Code, OperationDiagnosticSeverity.Error, "Operation text.") })
                    : OperationResult<ExportCaptureResult>.Success(value));
            }
        }

        private sealed class Snapshot(bool isLive, params CaptureExportSession[] sessions) : ICaptureExportSnapshot
        {
            internal List<ICaptureDeviceContext> Tabs { get; } = new();
            internal int Disposals { get; private set; }
            internal Exception DisposeFailure { get; init; }
            public IReadOnlyList<SqLtSchemaColumn> CaptureFields => Array.Empty<SqLtSchemaColumn>();
            public IReadOnlyList<SqLtSchemaColumn> DeviceFields => Array.Empty<SqLtSchemaColumn>();
            public IReadOnlyDictionary<string, RawExportRow> DeviceDescriptors { get; } = new Dictionary<string, RawExportRow>();
            public IReadOnlyList<CaptureExportSession> Sessions => sessions;
            public bool IsLive => isLive;
            public string InputKind => "records";
            public SqLtFileIdentity? InputIdentity => null;
            public string InputSha256 => null;
            public CaptureTextSource TextSource => CaptureTextSource.Literal;

            public CaptureExportChunk ReadChunk(IReadOnlyList<CaptureRowKey> keys, CancellationToken cancellationToken) =>
                throw new NotSupportedException();

            public void ValidateDestination(string path)
            {
            }

            public void Dispose()
            {
                Disposals++;
                if (DisposeFailure != null)
                {
                    throw DisposeFailure;
                }
            }
        }
    }
}
