// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using XMAT.ApplicationServices;
using XMAT.Models;
using XMAT.Operations.Captures;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Proxy;
using XMAT.XboxLiveCaptureAnalysis;
using XMAT.XboxLiveCaptureAnalysis.Models;
using static XMAT.Tests.CaptureDeviceTestData;

namespace XMAT.Tests
{
    [Collection(CaptureUiApplicationCollection.Name)]
    public class ShapedCaptureAnalysisTests(CaptureUiApplicationFixture application)
    {
        [Theory]
        [InlineData("off", false)]
        [InlineData("min", false)]
        [InlineData("avg", false)]
        [InlineData("min", true)]
        public void ReopenedDesktopCaptureReportsItsRecordedHistory(string profile, bool endWithOff)
        {
            application.Run(_ =>
            {
                using var directory = new InvestigationDirectory();
                using var setup = new CaptureDeviceTestData();
                var model = setup.Model;
                var shaping = new NetworkShapingController();
                if (profile != "off")
                    shaping.Apply(NetworkShapingProfile.Preset(profile));
                if (endWithOff)
                    shaping.Apply(NetworkShapingProfile.Off);
                var history = NetworkShapingMetadata.Serialize(NetworkShapingMetadata.From(shaping, 120));
                var capture = Path.Combine(directory.Path, "capture.xmatcap");
                using (var database = CaptureInvestigationTestData.WebDatabase())
                {
                    CaptureDatabaseSchema.CreateDevices(database).AddRow((long)DeviceType.Unknown, "test-device",
                        (long)CaptureType.WebProxy, history ?? string.Empty);
                    CaptureInvestigationTestData.AddWeb(database, 1, status: 200);
                    database.SaveToFile(capture);
                }

                var analyzer = new XboxLiveCaptureAnalyzer(AppContext.BaseDirectory, () => directory.Path);
                analyzer.Initialize(model);
                model.CaptureAnalyzers.Add(analyzer);
                try
                {
                    Assert.True(Complete(model.CaptureFileLoads.LoadDesktopAsync(capture)).Published);
                    var target = Assert.Single(model.CaptureDeviceContexts);
                    var proxy = Assert.IsType<WebServiceDeviceCaptureController>(target.CaptureController);
                    Assert.Equal(NetworkShapingMode.Off, proxy.Shaping.Current.Mode);
                    var run = model.AddAnalysisRun(analyzer);
                    Assert.True(model.TryBeginAnalysis(target, out var lease));
                    string error = null;
                    using (lease)
                        Assert.True(Complete(model.RunAnalysisAsync(run, proxy, message => error = message)) ==
                            ECaptureAnalyzerResult.Success, error);

                    var result = Assert.IsType<AnalysisResultsModel>(run.AnalysisData);
                    Assert.NotNull(result.CompletedReport);
                    Assert.NotNull(result.CreateExportSource());
                    var html = File.ReadAllText(Path.Combine(result.OutputDirectory, "index.html"));
                    const string name = "network-shaping.json";
                    var path = Path.Combine(result.OutputDirectory, name);
                    if (profile == "off")
                    {
                        Assert.False(File.Exists(path));
                        Assert.DoesNotContain("network-shaping-banner", html);
                        Assert.DoesNotContain(result.ArtifactManifest, entry => entry.RelativePath == name);
                    }
                    else
                    {
                        Assert.Contains("id=\"network-shaping-banner\"", html);
                        Assert.Contains("href=\"network-shaping.json\"", html);
                        Assert.Equal(history, File.ReadAllText(path));
                        var entry = Assert.Single(result.ArtifactManifest, item => item.RelativePath == name);
                        Assert.Equal(Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))), entry.Sha256);
                    }
                }
                finally
                {
                    analyzer.Shutdown();
                    Finish(model.DisposeInvestigationAsync());
                    Finish(model.CaptureFileLoads.DisposeAsync().AsTask());
                }
            });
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
