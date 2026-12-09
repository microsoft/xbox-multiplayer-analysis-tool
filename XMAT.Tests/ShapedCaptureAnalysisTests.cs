// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using XMAT.ApplicationServices;
using XMAT.Models;
using XMAT.Operations.Captures;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;
using XMAT.XboxLiveCaptureAnalysis;
using XMAT.XboxLiveCaptureAnalysis.Models;
using static XMAT.Tests.CaptureDeviceTestData;

namespace XMAT.Tests
{
    [Collection(CaptureUiApplicationCollection.Name)]
    public class ShapedCaptureAnalysisTests(CaptureUiApplicationFixture application)
    {
        private const string HistoryFile = "network-shaping.json";

        [Theory]
        [InlineData("off", false)]
        [InlineData("min", false)]
        [InlineData("avg", false)]
        [InlineData("exc", false)]
        [InlineData("broken", false)]
        [InlineData("disconnect", false)]
        [InlineData("min", true)]
        public void ReopenedDesktopCaptureReportsItsRecordedHistory(string profile, bool endWithOff)
        {
            application.Run(_ =>
            {
                using var directory = new InvestigationDirectory();
                var shaping = new NetworkShapingController();
                if (profile != "off")
                    shaping.Apply(NetworkShapingProfile.Preset(profile));
                if (endWithOff)
                    shaping.Apply(NetworkShapingProfile.Off);
                var history = NetworkShapingMetadata.Serialize(NetworkShapingMetadata.From(shaping, 120));
                var capture = WriteCapture(directory.Path, history, answered: 1, unanswered: 0);

                AnalyzeOpened(capture, directory.Path, ECaptureAnalyzerResult.Success,
                    result => AssertReportsHistory(result, profile == "off" ? null : history));
            });
        }

        [Fact]
        public void ImportedSazReportsItsArchivedHistory()
        {
            application.Run(_ =>
            {
                using var directory = new InvestigationDirectory();
                var history = History("avg");
                var saz = Path.Combine(directory.Path, "capture.saz");
                FiddlerSazHandler.CreateSazFile(saz, new[]
                {
                    new ProxyConnectionModel(1, "200", CaptureInvestigationTestData.Start, TimeSpan.FromMilliseconds(2500),
                        "https", "api.xboxlive.com:443", "GET", "/users/xuid(123)/calls",
                        "GET https://api.xboxlive.com/users/xuid(123)/calls HTTP/1.1\r\nHost: api.xboxlive.com\r\n" +
                        "x-xbl-api-build-version: adk\r\n\r\n",
                        [], "HTTP/1.1 200 OK\r\n\r\n", [], "10.0.0.1"),
                });
                using (var archive = ZipFile.Open(saz, ZipArchiveMode.Update))
                using (var stream = archive.CreateEntry(NetworkShapingMetadata.ArchiveEntry).Open())
                    stream.Write(Encoding.UTF8.GetBytes(history));

                AnalyzeOpened(saz, directory.Path, ECaptureAnalyzerResult.Success,
                    result => AssertReportsHistory(result, history));
            });
        }

        [Fact]
        public void HeadlessRecordingReportsItsHistory()
        {
            application.Run(_ =>
            {
                using var directory = new InvestigationDirectory();
                var capture = Path.Combine(directory.Path, "headless.xmatcap");
                var shaping = new NetworkShapingController();
                shaping.Apply(NetworkShapingProfile.Preset("min"));
                var metadata = NetworkShapingMetadata.From(shaping, 120);
                using (var recorder = new ProxyCaptureRecorder(capture))
                {
                    recorder.RecordShaping(metadata);
                    var proxy = new WebServiceProxy();
                    recorder.Attach(proxy);
                    var request = new ClientRequest
                    {
                        RequestNumber = 1, Version = "HTTP/1.1", Scheme = "https", Host = "api.xboxlive.com",
                        Port = 443, Method = "GET", Path = "/users/xuid(123)/calls",
                    };
                    request.Headers.Add("Host", "api.xboxlive.com");
                    request.Headers.Add("x-xbl-api-build-version", "adk");
                    var response = new ServerResponse { Version = "HTTP/1.1", Status = "200", StatusDescription = "OK" };
                    Assert.True(Complete(proxy.RaiseReceivedWebRequestAsync(1, request, CancellationToken.None)));
                    Assert.True(Complete(proxy.RaiseReceivedWebResponseAsync(
                        1, request, response, CancellationToken.None, responseForwarded: true)));
                }

                AnalyzeOpened(capture, directory.Path, ECaptureAnalyzerResult.Success,
                    result => AssertReportsHistory(result, NetworkShapingMetadata.Serialize(metadata)));
            });
        }

        [Fact]
        public void LiveCaptureReportsItsCurrentHistory()
        {
            application.Run(_ =>
            {
                using var directory = new InvestigationDirectory();
                using var database = CaptureInvestigationTestData.WebDatabase();
                CaptureInvestigationTestData.AddWeb(database, 1, status: 200);
                var model = new CaptureAppModel { ActiveDatabase = database };
                var context = new ScriptCaptureContext("test-device");
                context.Controller.Shaping.Apply(NetworkShapingProfile.Preset("min"));
                model.CaptureDeviceContexts.Add(context);
                var analyzer = new XboxLiveCaptureAnalyzer(AppContext.BaseDirectory, () => directory.Path);
                analyzer.Initialize(model);
                model.CaptureAnalyzers.Add(analyzer);
                try
                {
                    var result = Analyze(model, analyzer, context, ECaptureAnalyzerResult.Success);
                    AssertReportsHistory(result, NetworkShapingMetadata.Serialize(context.Controller.RecordedShaping));
                }
                finally
                {
                    analyzer.Shutdown();
                    Finish(model.DisposeInvestigationAsync());
                }
            });
        }

        // Blocked (Block List), aborted and in-flight calls are recorded without a response.
        [Theory]
        [InlineData(1, ECaptureAnalyzerResult.Success)]
        [InlineData(0, ECaptureAnalyzerResult.NoSuitableData)]
        public void UnansweredCallsUnderShapingDoNotFailAnalysis(int answered, ECaptureAnalyzerResult expected)
        {
            application.Run(_ =>
            {
                using var directory = new InvestigationDirectory();
                var history = History("min");
                var capture = WriteCapture(directory.Path, history, answered, unanswered: 3);

                AnalyzeOpened(capture, directory.Path, expected, result =>
                {
                    if (expected == ECaptureAnalyzerResult.Success)
                        AssertReportsHistory(result, history);
                });
            });
        }

        private static string History(string preset)
        {
            var shaping = new NetworkShapingController();
            shaping.Apply(NetworkShapingProfile.Preset(preset));
            return NetworkShapingMetadata.Serialize(NetworkShapingMetadata.From(shaping, 120));
        }

        private static string WriteCapture(string directory, string history, int answered, int unanswered)
        {
            var capture = Path.Combine(directory, "capture.xmatcap");
            using var database = CaptureInvestigationTestData.WebDatabase();
            CaptureDatabaseSchema.CreateDevices(database).AddRow((long)DeviceType.Unknown, "test-device",
                (long)CaptureType.WebProxy, history ?? string.Empty);
            for (int number = 1; number <= answered + unanswered; number++)
                CaptureInvestigationTestData.AddWeb(database, number, status: 200, complete: number <= answered);
            database.SaveToFile(capture);
            return capture;
        }

        // Opens a saved capture or SAZ file as the desktop app does, then runs the registered analysis.
        private static void AnalyzeOpened(
            string path, string output, ECaptureAnalyzerResult expected, Action<AnalysisResultsModel> verify)
        {
            using var setup = new CaptureDeviceTestData();
            var model = setup.Model;
            var analyzer = new XboxLiveCaptureAnalyzer(AppContext.BaseDirectory, () => output);
            analyzer.Initialize(model);
            model.CaptureAnalyzers.Add(analyzer);
            try
            {
                Assert.True(Path.GetExtension(path) == ".saz"
                    ? Complete(model.CaptureSazImports.ImportDesktopAsync(path)).Published
                    : Complete(model.CaptureFileLoads.LoadDesktopAsync(path)).Published);
                var target = Assert.Single(model.CaptureDeviceContexts, context => context.IsReadOnly);
                var proxy = Assert.IsType<WebServiceDeviceCaptureController>(target.CaptureController);
                Assert.Equal(NetworkShapingMode.Off, proxy.Shaping.Current.Mode);
                verify(Analyze(model, analyzer, target, expected));
            }
            finally
            {
                analyzer.Shutdown();
                Finish(model.DisposeInvestigationAsync());
                Finish(model.CaptureFileLoads.DisposeAsync().AsTask());
                Finish(model.CaptureSazImports.DisposeAsync().AsTask());
            }
        }

        private static AnalysisResultsModel Analyze(CaptureAppModel model, XboxLiveCaptureAnalyzer analyzer,
            ICaptureDeviceContext target, ECaptureAnalyzerResult expected)
        {
            var run = model.AddAnalysisRun(analyzer);
            Assert.True(model.TryBeginAnalysis(target, out var lease));
            string error = null;
            using (lease)
                Assert.True(Complete(model.RunAnalysisAsync(run, target.CaptureController, message => error = message)) ==
                    expected, error);
            return run.AnalysisData as AnalysisResultsModel;
        }

        // A null history means the report must not claim shaping.
        private static void AssertReportsHistory(AnalysisResultsModel result, string history)
        {
            Assert.NotNull(result.CompletedReport);
            Assert.NotNull(result.CreateExportSource());
            var html = File.ReadAllText(Path.Combine(result.OutputDirectory, "index.html"));
            var path = Path.Combine(result.OutputDirectory, HistoryFile);
            if (history == null)
            {
                Assert.False(File.Exists(path));
                Assert.DoesNotContain("network-shaping-banner", html);
                Assert.DoesNotContain(result.ArtifactManifest, entry => entry.RelativePath == HistoryFile);
                return;
            }
            Assert.Contains("id=\"network-shaping-banner\"", html);
            Assert.Contains("href=\"network-shaping.json\"", html);
            Assert.Equal(history, File.ReadAllText(path));
            var manifest = Assert.Single(result.ArtifactManifest, item => item.RelativePath == HistoryFile);
            Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))), manifest.Sha256);
        }

        [Fact]
        public void DesktopReportRefusesAnUnexpectedExistingHistoryFile()
        {
            application.Run(_ =>
            {
                using var directory = new InvestigationDirectory();
                using var database = CaptureInvestigationTestData.WebDatabase();
                CaptureInvestigationTestData.AddWeb(database, 1, status: 200);
                var model = new CaptureAppModel { ActiveDatabase = database };
                var context = new ScriptCaptureContext("test-device");
                context.Controller.Shaping.Apply(NetworkShapingProfile.Preset("min"));
                model.CaptureDeviceContexts.Add(context);
                var analyzer = new XboxLiveCaptureAnalyzer(AppContext.BaseDirectory, () => directory.Path);
                analyzer.Initialize(model);
                model.CaptureAnalyzers.Add(analyzer);
                try
                {
                    var run = model.AddAnalysisRun(analyzer);
                    var output = Directory.CreateDirectory(Path.Combine(directory.Path, $"xlca_{run.Id}"));
                    string path = Path.Combine(output.FullName, "network-shaping.json");
                    File.WriteAllText(path, "existing file");
                    Assert.True(model.TryBeginAnalysis(context, out var lease));
                    using (lease)
                        Assert.Equal(ECaptureAnalyzerResult.UnknownError,
                            Complete(model.RunAnalysisAsync(run, context.Controller, _ => { })));
                    Assert.Equal("existing file", File.ReadAllText(path));
                    Assert.Empty(Complete(model.CaptureInvestigation.GetCompletedReportsAsync()));
                }
                finally
                {
                    analyzer.Shutdown();
                    Finish(model.DisposeInvestigationAsync());
                }
            });
        }

        [Theory]
        [InlineData(0, true)]
        [InlineData(1, false)]
        public void CombinedInvestigationHistoryRespectsTheReportLimit(int extraTrace, bool expectHistory)
        {
            application.Run(_ =>
            {
                using var database = CaptureInvestigationTestData.WebDatabase();
                var model = new CaptureAppModel { ActiveDatabase = database };
                model.CaptureAnalyzers.Add(CaptureInvestigationTestData.Analyzer());
                var shaping = new NetworkShapingController();
                shaping.Apply(NetworkShapingProfile.Preset("min"));
                var trace = Assert.Single(NetworkShapingMetadata.From(shaping, 120).Traces);
                const int half = NetworkShapingMetadata.MaximumTraces / 2;
                for (int i = 0; i < 2; i++)
                {
                    var context = new ScriptCaptureContext($"device-{i}");
                    context.Controller.ImportedShaping = new(1, Enumerable.Repeat(trace, half + i * extraTrace).ToArray());
                    model.CaptureDeviceContexts.Add(context);
                    CaptureInvestigationTestData.AddWeb(database, i + 1, device: context.DeviceName);
                }
                try
                {
                    var source = Assert.Single(Complete(model.CaptureQueries.GetSourcesAsync()));
                    var result = Complete(model.CaptureInvestigation.AnalyzeAsync(source.Id, CaptureDataKind.WebProxy,
                        null, new QueryExecutionOptions(TimeSpan.FromSeconds(15))));
                    try
                    {
                        Assert.Equal(2, result.MatchedRecords);
                        var manifest = Complete(result.Details.GetReportManifestAsync(4 * 1024 * 1024));
                        Assert.Equal(expectHistory, manifest.Any(entry => entry.RelativePath == "network-shaping.json"));
                    }
                    finally { Finish(result.DisposeAsync().AsTask()); }
                }
                finally { Finish(model.DisposeInvestigationAsync()); }
            });
        }
    }
}
