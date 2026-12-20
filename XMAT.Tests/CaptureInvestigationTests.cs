// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Text.Json;
using System.Windows.Controls;
using System.Windows.Threading;
using XMAT.ApplicationServices;
using XMAT.DataAbstractionLayer;
using XMAT.NetworkTrace;
using XMAT.NetworkTrace.Models;
using XMAT.NetworkTraceCaptureAnalysis;
using XMAT.NetworkTraceCaptureAnalysis.Models;
using XMAT.Models;
using XMAT.Operations.Captures;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests
{
    [Collection(CaptureUiApplicationCollection.Name)]
    public class CaptureInvestigationTests(CaptureUiApplicationFixture application)
    {
        [Fact]
        public void SearchUsesExplicitMetadataFiltersAndNeverProjectsRawRequestData()
        {
            application.Run(_ =>
            {
                using var database = CaptureInvestigationTestData.WebDatabase();
                CaptureInvestigationTestData.AddWeb(database, 1, duration: 10);
                var expected = CaptureInvestigationTestData.AddWeb(database, 2, duration: 150);
                CaptureInvestigationTestData.AddWeb(database, 3, status: 200, duration: 200);
                CaptureInvestigationTestData.AddWeb(database, 4, duration: 500, device: "different");
                var model = new CaptureAppModel { ActiveDatabase = database };
                var source = Complete(model.CaptureQueries.GetSourcesAsync()).Single().Id;
                var filter = new CaptureDataFilter(deviceName: "test-device", host: "API.XBOXLIVE.COM", statusCode: 429,
                    afterUtc: new DateTimeOffset(CaptureInvestigationTestData.Start.AddSeconds(1)),
                    beforeUtc: new DateTimeOffset(CaptureInvestigationTestData.Start.AddSeconds(4)), minimumDurationMilliseconds: 100);
                var result = Complete(Task.Run(() => model.CaptureInvestigation.SearchAsync(source, CaptureDataKind.WebProxy, filter, Options())));
                var row = Assert.Single(result.Records);
                Assert.Equal(expected, row.RecordId);
                Assert.Equal("Unknown", row.ResponseIntervention); // Legacy table without the optional column.
                Assert.Equal(150, row.DurationMilliseconds);
                Assert.Equal(4, result.ScannedRecords);
                Assert.Equal(1, result.MatchedRecords);
                Assert.Null(model.SelectedDeviceContext);
                Assert.False(model.IsCaptureDataOperationRunning);
                var json = JsonSerializer.Serialize(result);
                Assert.DoesNotContain(CaptureInvestigationTestData.Secret, json);
                Assert.DoesNotContain("Authorization", json);
                Assert.DoesNotContain("xuid(", json);
                Assert.DoesNotContain("ReqBody", json);
                CaptureInvestigationTestData.AddWeb(database, 5);
                Assert.Single(result.Records);
                Assert.Equal(150, result.Metrics.Single(metric => metric.Id == "http.duration.p95").Value);
                CaptureDeviceTestData.Finish(result.DisposeAsync().AsTask());
            });
        }

        [Fact]
        public void DurationMetricsUseNearestRankAndMissingDurationsAreNotFabricated()
        {
            application.Run(_ =>
            {
                using var database = CaptureInvestigationTestData.WebDatabase();
                foreach (var value in new[] { 10, 20, 30, 40 })
                    CaptureInvestigationTestData.AddWeb(database, value / 10, duration: value);
                var incomplete = CaptureInvestigationTestData.AddWeb(database, 5, complete: false);
                var model = new CaptureAppModel { ActiveDatabase = database };
                var source = Complete(model.CaptureQueries.GetSourcesAsync()).Single().Id;
                var result = Complete(model.CaptureInvestigation.SearchAsync(source, CaptureDataKind.WebProxy, null, Options()));
                Assert.Equal(20, result.Metrics.Single(metric => metric.Id == "http.duration.p50").Value);
                Assert.Equal(40, result.Metrics.Single(metric => metric.Id == "http.duration.p95").Value);
                Assert.Equal(25, result.Metrics.Single(metric => metric.Id == "http.duration.mean").Value);
                Assert.Equal(5, result.Metrics.Single(metric => metric.Id == "http.status").Count);
                Assert.Null(result.Records.Single(record => record.RecordId == incomplete).DurationMilliseconds);
                Assert.Equal(4, result.Metrics.Single(metric => metric.Id == "http.duration.mean").Count);
                CaptureDeviceTestData.Finish(result.DisposeAsync().AsTask());
            });
        }

        [Fact]
        public void BuiltInAnalysisProjectsAllConsolesAndOnlyControlledFindingsWithSnapshotEvidence()
        {
            application.Run(_ =>
            {
                using var database = CaptureInvestigationTestData.WebDatabase();
                var first = CaptureInvestigationTestData.AddWeb(database, 1);
                var second = CaptureInvestigationTestData.AddWeb(database, 2, console: "10.0.0.2");
                var model = new CaptureAppModel { ActiveDatabase = database };
                model.CaptureAnalyzers.Add(CaptureInvestigationTestData.Analyzer(new CaptureInvestigationTestData.SensitiveRule()));
                var source = Complete(model.CaptureQueries.GetSourcesAsync()).Single().Id;
                var changedOffDispatcher = false;
                model.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(model.IsAnalysisRunning) && !System.Windows.Application.Current.Dispatcher.CheckAccess())
                        changedOffDispatcher = true;
                };
                var result = Complete(Task.Run(() => model.CaptureInvestigation.AnalyzeAsync(source, CaptureDataKind.WebProxy, null, Options())));
                Assert.Equal(2, result.EligibleServiceCalls);
                Assert.Equal(new[] { "10.0.0.1", "10.0.0.2" }, result.Findings.Select(finding => finding.Console).Order());
                Assert.All(result.Findings, finding =>
                {
                    Assert.Equal(CaptureFindingSeverity.Error, finding.Severity);
                    Assert.Equal(nameof(CaptureInvestigationTestData.SensitiveRule), finding.RuleId);
                    Assert.Equal(1, finding.AffectedRecords);
                    Assert.Equal(0, finding.UnmappedCalls);
                });
                Assert.Equal(2, result.Findings.Select(finding => finding.ConsoleId).Distinct().Count());
                Assert.Single(result.Findings.Select(finding => finding.EndpointId).Distinct());
                Assert.Equal(new[] { first, second }, result.Evidence.Values.SelectMany(value => value).Select(reference => reference.RecordId).Order());
                Assert.DoesNotContain(CaptureInvestigationTestData.Secret, JsonSerializer.Serialize(result));
                Assert.NotEqual(Guid.Empty, result.SnapshotId);
                Assert.False(model.IsAnalysisRunning);
                Assert.False(changedOffDispatcher);
                Assert.Empty(model.AnalysisRuns);
                Assert.Null(model.SelectedDeviceContext);
                CaptureDeviceTestData.Finish(result.DisposeAsync().AsTask());
            });
        }

        [Fact]
        public void BuiltInAnalysisUsesTheSharedHeadlessWorkBudgetAndReleasesItsSnapshotAndLeaseOnLimit()
        {
            application.Run(_ =>
            {
                using var database = CaptureInvestigationTestData.WebDatabase();
                CaptureInvestigationTestData.AddWeb(database, 1);
                CaptureInvestigationTestData.AddWeb(database, 2);
                var model = new CaptureAppModel { ActiveDatabase = database };
                var analyzer = new XboxLiveCaptureAnalysis.XboxLiveCaptureAnalyzer(
                    AppContext.BaseDirectory, () => throw new InvalidOperationException("No desktop output was requested."),
                    workBudgetFactory: () => new CaptureAnalysisEngine.AnalysisWorkBudget(1));
                analyzer.Initialize(model);
                model.CaptureAnalyzers.Add(analyzer);
                var source = Complete(model.CaptureQueries.GetSourcesAsync()).Single().Id;
                try
                {
                    var failure = Assert.Throws<CaptureDataException>(() => Complete(
                        model.CaptureInvestigation.AnalyzeAsync(source, CaptureDataKind.WebProxy, null, Options())));
                    Assert.Equal(CaptureDataError.LimitExceeded, failure.Error);
                    Assert.False(model.IsAnalysisRunning);
                    Assert.False(model.IsCaptureDataOperationRunning);
                    var result = Complete(model.CaptureInvestigation.SearchAsync(source, CaptureDataKind.WebProxy, null, Options()));
                    Assert.Equal(2, result.MatchedRecords);
                    CaptureDeviceTestData.Finish(result.DisposeAsync().AsTask());
                }
                finally { analyzer.Shutdown(); }
            });
        }

        [Fact]
        public void SearchAndAnalysisRespectExistingLeasesAndReleasedSources()
        {
            application.Run(_ =>
            {
                using var database = CaptureInvestigationTestData.WebDatabase();
                CaptureInvestigationTestData.AddWeb(database, 1);
                var model = new CaptureAppModel { ActiveDatabase = database };
                model.CaptureAnalyzers.Add(CaptureInvestigationTestData.Analyzer());
                var source = Complete(model.CaptureQueries.GetSourcesAsync()).Single().Id;
                Assert.True(model.TryBeginCaptureDataOperation(out var lease));
                using (lease)
                {
                    Assert.Equal(CaptureDataError.SourceBusy, Assert.Throws<CaptureDataException>(() =>
                        Complete(model.CaptureInvestigation.SearchAsync(source, CaptureDataKind.WebProxy, null, Options()))).Error);
                    Assert.True(model.IsCaptureDataOperationRunning);
                }
                Assert.True(model.TryBeginSourceAnalysis(out var analysis));
                using (analysis)
                {
                    Assert.Equal(CaptureDataError.SourceBusy, Assert.Throws<CaptureDataException>(() =>
                        Complete(model.CaptureInvestigation.AnalyzeAsync(source, CaptureDataKind.WebProxy, null, Options()))).Error);
                }
                model.ActiveDatabase = null;
                Assert.Equal(CaptureDataError.SourceChanged, Assert.Throws<CaptureDataException>(() =>
                    Complete(model.CaptureInvestigation.SearchAsync(source, CaptureDataKind.WebProxy, null, Options()))).Error);
                Assert.False(model.IsAnalysisRunning);
            });
        }

        [Fact]
        public void TruncatedDeviceLabelsCannotAccidentallyMatchAnExactDeviceFilter()
        {
            application.Run(_ =>
            {
                using var database = CaptureInvestigationTestData.WebDatabase();
                var prefix = new string('a', 256);
                CaptureInvestigationTestData.AddWeb(database, 1, device: prefix + "other");
                var model = new CaptureAppModel { ActiveDatabase = database };
                var source = Complete(model.CaptureQueries.GetSourcesAsync()).Single().Id;
                var result = Complete(model.CaptureInvestigation.SearchAsync(source, CaptureDataKind.WebProxy,
                    new CaptureDataFilter(deviceName: prefix), Options()));
                Assert.Empty(result.Records);
                CaptureDeviceTestData.Finish(result.DisposeAsync().AsTask());
            });
        }

        [Fact]
        public void DesktopPacketAnalyzerRetainsItsVisibleFilteredInputAndTopicOrder()
        {
            application.Run(_ =>
            {
                using var database = CaptureInvestigationTestData.NetworkDatabase();
                CaptureInvestigationTestData.AddPacket(database, CaptureInvestigationTestData.Start);
                CaptureInvestigationTestData.AddPacket(database, CaptureInvestigationTestData.Start.AddMilliseconds(10));
                var packets = database.TableByName(NetworkTraceCaptureMethod.TableName).Dataset.DataRecords
                    .Select(record => new NetworkTracePacketDataModel(record)).ToArray();
                var grid = new ListView();
                grid.Items.Add(packets[1]);
                var controller = new NetworkTraceCaptureController("test-device", DeviceType.LocalPC) { FilteredItems = grid.Items };
                var run = new AnalysisRunModel(NetworkTraceCaptureAnalyzer.Analyzer, 1);
                Assert.Equal(ECaptureAnalyzerResult.Success, Complete(NetworkTraceCaptureAnalyzer.Analyzer.RunAsync(run, controller)));
                var result = Assert.IsType<NetworkTraceAnalyzerModel>(run.AnalysisData);
                Assert.Equal(1, result.TotalPacketsScanned);
                Assert.Equal(1, result.CanonicalAnalysis.TotalPackets);
                Assert.Equal(6, result.NumericStatsLists.Count);
                Assert.Equal(Localization.GetLocalizedString("NETCAP_ANALYSIS_RESULT_PCBP"), result.NumericStatsLists[0].Topic);
                Assert.Equal(Localization.GetLocalizedString("NETCAP_ANALYSIS_RESULT_PSBS"), result.NumericStatsLists[1].Topic);
                Assert.Single(result.NumericStatsLists[0].Values);
                Assert.Empty(result.NumericStatsLists[2].Values);
            });
        }

        [Fact]
        public void ResultQuotaAndInvalidFilterErrorsLeaveNoAnalysisLeaseOrPartialResult()
        {
            application.Run(_ =>
            {
                using var database = CaptureInvestigationTestData.WebDatabase();
                for (var index = 0; index < 100; index++)
                    CaptureInvestigationTestData.AddWeb(database, index);
                var model = new CaptureAppModel { ActiveDatabase = database };
                var source = Complete(model.CaptureQueries.GetSourcesAsync()).Single().Id;
                var limited = Assert.Throws<CaptureDataException>(() =>
                    Complete(model.CaptureInvestigation.SearchAsync(source, CaptureDataKind.WebProxy, null,
                        new QueryExecutionOptions(TimeSpan.FromSeconds(5), 16 * 1024))));
                Assert.Equal(CaptureDataError.LimitExceeded, limited.Error);
                Assert.False(model.IsCaptureDataOperationRunning);
                Assert.Equal(CaptureDataError.InvalidFilter, Assert.Throws<CaptureDataException>(() =>
                    Complete(model.CaptureInvestigation.SearchAsync(source, CaptureDataKind.WebProxy,
                        new CaptureDataFilter(protocol: 17), Options()))).Error);
                Assert.False(model.IsAnalysisRunning);
            });
        }

        [Fact]
        public void SnapshotDeadlineIsReportedAsTimeoutWhileCallerCancellationRemainsCancellation()
        {
            application.Run(_ =>
            {
                var model = new CaptureAppModel();
                var service = new CaptureInvestigation(model, Dispatcher.CurrentDispatcher, new DelayedQueries());
                Assert.Equal(CaptureDataError.Timeout, Assert.Throws<CaptureDataException>(() =>
                    Complete(service.SearchAsync(Guid.NewGuid(), CaptureDataKind.WebProxy, null,
                        new QueryExecutionOptions(TimeSpan.FromMilliseconds(20))))).Error);
                using var cancellation = new CancellationTokenSource();
                cancellation.Cancel();
                Assert.ThrowsAny<OperationCanceledException>(() => Complete(service.SearchAsync(
                    Guid.NewGuid(), CaptureDataKind.WebProxy, null, Options(), cancellation.Token)));
                Assert.False(model.IsAnalysisRunning);
                Assert.False(model.IsCaptureDataOperationRunning);
            });
        }

        [Fact]
        public void BreakpointsAreReadOnlyForACaptureThatStillBelongsToTheSourceOnceTheSourcesAreRead()
        {
            application.Run(_ =>
            {
                using var database = CaptureInvestigationTestData.WebDatabase();
                using var other = CaptureInvestigationTestData.WebDatabase();
                var model = new CaptureAppModel { ActiveDatabase = database };
                var context = new ScriptCaptureContext("breakpoint device");
                model.CaptureDeviceContexts.Add(context);
                var queries = new HeldQueries(model.CaptureQueries);
                var service = new CaptureInvestigation(model, Dispatcher.CurrentDispatcher, queries);
                var source = Complete(model.CaptureQueries.GetSourcesAsync()).Single().Id;
                var captureId = model.CaptureCatalog.DescribeTarget(context).Id;
                Assert.Equal(CaptureBreakpointAvailability.NotConfigured,
                    Complete(service.GetBreakpointsAsync(source, captureId)).Availability);

                // Bound to another source while the sources were read, it is no longer this source's capture.
                var held = queries.Hold();
                var read = service.GetBreakpointsAsync(source, captureId);
                Complete(held);
                model.NotifyCaptureDataRebound(context, other);
                Assert.Equal(captureId, model.CaptureCatalog.DescribeTarget(context).Id);
                queries.Continue();
                Assert.Equal(CaptureDataError.DetailNotFound, Assert.Throws<CaptureDataException>(() => Complete(read)).Error);

                // Bound to the source again it reads, until it is removed while the sources are read.
                model.NotifyCaptureDataRebound(context, database);
                Assert.Equal(captureId, Complete(service.GetBreakpointsAsync(source, captureId)).CaptureId);
                held = queries.Hold();
                read = service.GetBreakpointsAsync(source, captureId);
                Complete(held);
                model.CaptureDeviceContexts.Remove(context);
                queries.Continue();
                Assert.Equal(CaptureDataError.DetailNotFound, Assert.Throws<CaptureDataException>(() => Complete(read)).Error);
            });
        }

        [Fact]
        public void GatewayCaptureDoesNotProjectStaleLegacyBreakpointConfiguration()
        {
            application.Run(_ =>
            {
                using var database = CaptureInvestigationTestData.WebDatabase();
                var model = new CaptureAppModel { ActiveDatabase = database };
                var context = new ScriptCaptureContext("gateway breakpoint device");
                var noPlan = new ScriptCaptureContext("gateway without breakpoints");
                model.CaptureDeviceContexts.Add(context);
                model.CaptureDeviceContexts.Add(noPlan);
                context.Controller.ApplyBreakpointConfiguration(new(
                    true,
                    true,
                    BreakpointTarget.Create("http://127.0.0.1:8080/legacy", BreakpointStage.Request, "url")));
                Assert.True(UpstreamGatewayConfiguration.TryCreate(
                    "http://gateway.test:8080",
                    GatewayAuthenticationKind.None,
                    null,
                    UpstreamGatewayConfiguration.DefaultConnectTimeoutSeconds,
                    out UpstreamGatewayConfiguration gateway,
                    out GatewayConfigurationFailure failure),
                    failure.ToString());
                context.Controller.SetGatewayConfiguration(gateway);
                noPlan.Controller.SetGatewayConfiguration(gateway);
                Guid source = Complete(model.CaptureQueries.GetSourcesAsync()).Single().Id;
                Guid capture = model.CaptureCatalog.DescribeTarget(context).Id;
                Guid noPlanCapture = model.CaptureCatalog.DescribeTarget(noPlan).Id;

                CaptureBreakpointState state =
                    Complete(model.CaptureInvestigation.GetBreakpointsAsync(source, capture));

                Assert.Equal(CaptureBreakpointAvailability.Unsupported, state.Availability);
                Assert.Equal(CaptureBreakpointUnsupportedReason.GatewayRequiresAuthorizedPlan, state.Reason);
                Assert.True(state.LocalTestCapture);
                Assert.Null(state.Stage);
                Assert.Null(state.Stages);
                Assert.Null(state.Capacity);
                Assert.Empty(state.Pending);
                // The start gate refuses to arm it for the same reason, before the capture listens.
                Assert.Equal(CaptureOperationFailure.BreakpointsUnavailable, Complete(
                    model.CaptureOperations.SetRunningAsync(context, CaptureStartIntent.ArmBreakpoints)).Failure);
                Assert.False(context.Controller.IsRunning);
                CaptureBreakpointState unconfigured =
                    Complete(model.CaptureInvestigation.GetBreakpointsAsync(source, noPlanCapture));
                Assert.Equal(CaptureBreakpointAvailability.NotConfigured, unconfigured.Availability);
                Assert.Null(unconfigured.Reason);
                Assert.Null(unconfigured.Stages);
            });
        }

        [Fact]
        public void GatewayCapturePausesOnlyUnderAnAppliedAnyHttpOriginPlan()
        {
            application.Run(_ =>
            {
                using var database = CaptureInvestigationTestData.WebDatabase();
                var model = new CaptureAppModel { ActiveDatabase = database };
                var loopback = new ScriptCaptureContext("gateway loopback plan");
                var authorized = new ScriptCaptureContext("gateway any-origin plan");
                model.CaptureDeviceContexts.Add(loopback);
                model.CaptureDeviceContexts.Add(authorized);
                UpstreamGatewayConfiguration gateway = BreakpointObserverTestData.Gateway();
                loopback.Controller.ApplyBreakpointConfiguration(BreakpointObserverTestData.Pausing(
                    BreakpointCheckpointFlags.Request));
                loopback.Controller.SetGatewayConfiguration(gateway);
                authorized.Controller.SetGatewayConfiguration(gateway);
                authorized.Controller.ApplyBreakpointConfiguration(BreakpointObserverTestData.Pausing(
                    BreakpointCheckpointFlags.Request | BreakpointCheckpointFlags.ForwardedResponse,
                    BreakpointTargetScope.AnyHttpOrigin));

                CaptureBreakpointState stale = Breakpoints(model, loopback);
                Assert.Equal(CaptureBreakpointAvailability.Unsupported, stale.Availability);
                Assert.Equal(CaptureBreakpointUnsupportedReason.GatewayRequiresAuthorizedPlan, stale.Reason);
                Assert.Null(stale.Stage);
                Assert.Null(stale.Stages);
                CaptureBreakpointState eligible = Breakpoints(model, authorized);
                Assert.Equal(CaptureBreakpointAvailability.Configured, eligible.Availability);
                Assert.Null(eligible.Reason);
                Assert.Null(eligible.Stage);
                Assert.Equal([CaptureBreakpointStage.Request, CaptureBreakpointStage.OriginResponse], eligible.Stages);
                Assert.Equal(BreakpointCoordinator.MaximumQueueCapacity, eligible.Capacity);
            });
        }

        [Fact]
        public void ConfiguredStagesAreExplicitAndTheLegacyStageNamesOnlyASingleStage()
        {
            application.Run(_ =>
            {
                using var database = CaptureInvestigationTestData.WebDatabase();
                var model = new CaptureAppModel { ActiveDatabase = database };
                var context = new ScriptCaptureContext("staged device");
                model.CaptureDeviceContexts.Add(context);
                CaptureBreakpointState Apply(BreakpointConfiguration configuration)
                {
                    context.Controller.ApplyBreakpointConfiguration(configuration);
                    return Breakpoints(model, context);
                }

                CaptureBreakpointState legacy = Apply(new(true, true, BreakpointTarget.Create(
                    "http://127.0.0.1:9/legacy", BreakpointStage.OriginResponse, "url")));
                Assert.Equal(CaptureBreakpointAvailability.Configured, legacy.Availability);
                Assert.Equal(CaptureBreakpointStage.OriginResponse, legacy.Stage);
                Assert.Equal([CaptureBreakpointStage.OriginResponse], legacy.Stages);

                CaptureBreakpointState single =
                    Apply(BreakpointObserverTestData.Pausing(BreakpointCheckpointFlags.MockResponse));
                Assert.Equal(CaptureBreakpointStage.MockResponse, single.Stage);
                Assert.Equal([CaptureBreakpointStage.MockResponse], single.Stages);

                CaptureBreakpointState every =
                    Apply(BreakpointObserverTestData.Pausing(BreakpointObserverTestData.EveryCheckpoint));
                Assert.Equal(CaptureBreakpointAvailability.Configured, every.Availability);
                Assert.Null(every.Stage);
                Assert.Equal(BreakpointObserverTestData.EveryStage, every.Stages);
                Assert.Equal(BreakpointCoordinator.MaximumQueueCapacity, every.Capacity);
                Assert.Equal(BreakpointCoordinator.MaximumRetainedBytes, every.ByteLimit);
                Assert.Equal(30, every.MaximumPauseSeconds);

                CaptureBreakpointState off = Apply(BreakpointConfiguration.None);
                Assert.Equal(CaptureBreakpointAvailability.NotConfigured, off.Availability);
                Assert.Null(off.Stage);
                Assert.Null(off.Stages);
            });
        }

        [Fact]
        public void EachPauseShowsItsStageAndEgressFromTheRunThatAdmittedIt()
        {
            application.Run(_ =>
            {
                using var database = CaptureInvestigationTestData.WebDatabase();
                var model = new CaptureAppModel { ActiveDatabase = database };
                var context = new ScriptCaptureContext("gateway breakpoint run");
                model.CaptureDeviceContexts.Add(context);
                context.Controller.SetGatewayConfiguration(BreakpointObserverTestData.Gateway());
                BreakpointConfiguration pausing = BreakpointObserverTestData.Pausing(
                    BreakpointObserverTestData.EveryCheckpoint, BreakpointTargetScope.AnyHttpOrigin);
                context.Controller.ApplyBreakpointConfiguration(pausing);
                var queue = new BreakpointCoordinator(pausing.Plan);
                var run = new BreakpointOperator(queue, Guid.NewGuid());
                var pauses = new List<Task<BreakpointWaitStatus>>();
                using var ending = new CancellationTokenSource();
                try
                {
                    context.Controller.Breakpoints.BeginRun(run, "127.0.0.1:8123");
                    var uri = new Uri(BreakpointObserverTestData.OriginUrl);
                    void Pause(BreakpointStage stage, int number, EgressProvenance provenance)
                    {
                        ServerResponse response = stage == BreakpointStage.Request
                            ? null
                            : new() { Status = "200", BodyBytes = new byte[7] };
                        pauses.Add(queue.PauseAsync(queue.BeginFlight("GET", uri), stage,
                            new ClientRequest { RequestNumber = number, Method = "GET", BodyBytes = new byte[2] }, uri,
                            ending.Token, response, provenance));
                    }
                    Pause(BreakpointStage.Request, 4, EgressProvenance.NotForwarded);
                    Pause(BreakpointStage.OriginResponse, 5, EgressProvenance.Upstream);
                    Pause(BreakpointStage.MockResponse, 6, EgressProvenance.NotForwarded);
                    // Provenance that the forwarding path did not supply stays Unknown, never NotForwarded.
                    Pause(BreakpointStage.OriginResponse, 8, EgressProvenance.Unknown);

                    CaptureBreakpointState armed = Breakpoints(model, context);
                    Assert.Equal(CaptureBreakpointAvailability.Armed, armed.Availability);
                    Assert.Null(armed.Stage);
                    Assert.Equal(BreakpointObserverTestData.EveryStage, armed.Stages);
                    Assert.Equal([4L, 5L, 6L, 8L], armed.Pending.Select(pause => pause.RequestNumber));
                    Assert.Equal<CaptureBreakpointStage?>(
                        [CaptureBreakpointStage.Request, CaptureBreakpointStage.OriginResponse,
                            CaptureBreakpointStage.MockResponse, CaptureBreakpointStage.OriginResponse],
                        armed.Pending.Select(pause => pause.Stage));
                    Assert.Equal(
                        [CaptureBreakpointEgress.NotForwarded, CaptureBreakpointEgress.Upstream,
                            CaptureBreakpointEgress.NotForwarded, CaptureBreakpointEgress.Unknown],
                        armed.Pending.Select(pause => pause.Egress));
                    Assert.Equal([2, 7, 7, 7], armed.Pending.Select(pause => pause.BodyBytes));

                    context.Controller.Breakpoints.MarkRevoked(run.Generation);
                    CaptureBreakpointState revoked = Breakpoints(model, context);
                    Assert.Equal(CaptureBreakpointAvailability.Revoked, revoked.Availability);
                    Assert.Null(revoked.Stage);
                    Assert.Equal(BreakpointObserverTestData.EveryStage, revoked.Stages);
                    Assert.Empty(revoked.Pending);
                }
                finally
                {
                    context.Controller.Breakpoints.EndRun(run.Generation);
                    ending.Cancel();
                    CaptureDeviceTestData.Finish(Task.WhenAll(pauses));
                    CaptureDeviceTestData.Finish(run.DisposeAsync().AsTask());
                    CaptureDeviceTestData.Finish(queue.DisposeAsync().AsTask());
                }
            });
        }

        [Fact]
        public void AnAdmittedRunIsDescribedByItsOwnFrozenStagesRatherThanTheAppliedSetup()
        {
            application.Run(_ =>
            {
                using var database = CaptureInvestigationTestData.WebDatabase();
                var model = new CaptureAppModel { ActiveDatabase = database };
                var context = new ScriptCaptureContext("stale gateway with a run");
                model.CaptureDeviceContexts.Add(context);
                context.Controller.ApplyBreakpointConfiguration(new(true, true, BreakpointTarget.Create(
                    "http://127.0.0.1:9/legacy", BreakpointStage.Request, "url")));
                context.Controller.SetGatewayConfiguration(BreakpointObserverTestData.Gateway());
                // A standalone run stands in for one admitted earlier; the applied setup no longer qualifies.
                BreakpointConfiguration admitted = BreakpointObserverTestData.Pausing(
                    BreakpointCheckpointFlags.MockResponse | BreakpointCheckpointFlags.ForwardedResponse,
                    BreakpointTargetScope.AnyHttpOrigin);
                var queue = new BreakpointCoordinator(admitted.Plan);
                var run = new BreakpointOperator(queue, Guid.NewGuid());
                try
                {
                    context.Controller.Breakpoints.BeginRun(run, "127.0.0.1:8124");
                    CaptureBreakpointState armed = Breakpoints(model, context);
                    Assert.Equal(CaptureBreakpointAvailability.Armed, armed.Availability);
                    Assert.Null(armed.Reason);
                    Assert.Null(armed.Stage);
                    Assert.Equal(
                        [CaptureBreakpointStage.MockResponse, CaptureBreakpointStage.OriginResponse], armed.Stages);
                    Assert.Equal("127.0.0.1:8124", armed.ListeningEndpoint);
                }
                finally
                {
                    context.Controller.Breakpoints.EndRun(run.Generation);
                    CaptureDeviceTestData.Finish(run.DisposeAsync().AsTask());
                    CaptureDeviceTestData.Finish(queue.DisposeAsync().AsTask());
                }
                CaptureBreakpointState ended = Breakpoints(model, context);
                Assert.Equal(CaptureBreakpointAvailability.Unsupported, ended.Availability);
                Assert.Equal(CaptureBreakpointUnsupportedReason.GatewayRequiresAuthorizedPlan, ended.Reason);
            });
        }

        private static CaptureBreakpointState Breakpoints(CaptureAppModel model, ICaptureDeviceContext context)
        {
            Guid source = Complete(model.CaptureQueries.GetSourcesAsync()).Single().Id;
            Guid capture = model.CaptureCatalog.DescribeTarget(context).Id;
            return Complete(model.CaptureInvestigation.GetBreakpointsAsync(source, capture));
        }

        private sealed class DelayedQueries : ICaptureQueries
        {
            public Task<IReadOnlyList<QuerySourceDescriptor>> GetSourcesAsync(CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyList<QuerySourceDescriptor>>([]);
            public Task<IReadOnlyList<QueryTable>> GetSchemaAsync(Guid sourceId, CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyList<QueryTable>>([]);
            public async Task<IQuerySession> CreateSessionAsync(Guid sourceId, CancellationToken cancellationToken = default)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                throw new InvalidOperationException("The delay should be cancelled.");
            }
        }

        // Reads the sources, then waits after a call to Hold until Continue, so the test can change the captures meanwhile.
        private sealed class HeldQueries(ICaptureQueries queries) : ICaptureQueries
        {
            private TaskCompletionSource<bool> _held;
            private TaskCompletionSource _continue;

            internal Task<bool> Hold()
            {
                _held = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _continue = new(TaskCreationOptions.RunContinuationsAsynchronously);
                return _held.Task;
            }

            internal void Continue() => _continue.TrySetResult();

            public async Task<IReadOnlyList<QuerySourceDescriptor>> GetSourcesAsync(CancellationToken cancellationToken = default)
            {
                var sources = await queries.GetSourcesAsync(cancellationToken);
                if (_held is { Task.IsCompleted: false } held)
                {
                    held.TrySetResult(true);
                    await _continue.Task.WaitAsync(cancellationToken);
                }
                return sources;
            }

            public Task<IReadOnlyList<QueryTable>> GetSchemaAsync(Guid sourceId, CancellationToken cancellationToken = default) =>
                queries.GetSchemaAsync(sourceId, cancellationToken);
            public Task<IQuerySession> CreateSessionAsync(Guid sourceId, CancellationToken cancellationToken = default) =>
                queries.CreateSessionAsync(sourceId, cancellationToken);
        }

        private static QueryExecutionOptions Options() => new(TimeSpan.FromSeconds(10), 2 * 1024 * 1024);
        private static T Complete<T>(Task<T> task)
        {
            var elapsed = Stopwatch.StartNew();
            while (!task.IsCompleted && elapsed.Elapsed < TimeSpan.FromSeconds(15))
            {
                WpfTestHost.Pump();
                Thread.Sleep(1);
            }
            Assert.True(task.IsCompleted, "The investigation did not complete.");
            return task.GetAwaiter().GetResult();
        }
    }
}
