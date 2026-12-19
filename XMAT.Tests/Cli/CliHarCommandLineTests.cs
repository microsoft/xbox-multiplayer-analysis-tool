// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using XMAT.Cli;

namespace XMAT.Tests.Cli
{
    public sealed class CliHarCommandLineTests
    {
        [Theory]
        [InlineData("capture.har", null, false, "Har", "PreserveOrRefuse")]
        [InlineData("capture.HAR", null, true, "Har", "ZeroPlaceholder")]
        [InlineData("capture.har", "har", true, "Har", "ZeroPlaceholder")]
        [InlineData("capture.har", "sanitized-har", true, "SanitizedHar", "ZeroPlaceholder")]
        public void Parse_UsesTheEffectiveHarFormatAndReadsTheExplicitLossPolicy(
            string output,
            string format,
            bool lossy,
            string expectedFormat,
            string expectedPolicy)
        {
            var args = new List<string> { "export", "capture.xmatcap", "--out", output };
            if (format != null)
            {
                args.Add("--format");
                args.Add(format);
            }
            if (lossy)
            {
                args.Add("--allow-lossy-har-timings");
            }

            CliParseResult parsed = CliCommandLine.Parse(args.ToArray());

            Assert.True(parsed.Succeeded, parsed.Error?.Code);
            Assert.Equal(expectedFormat, parsed.Request.Format?.ToString());
            Assert.Equal(expectedPolicy, parsed.Request.HarTimingPolicy.ToString());
        }

        [Theory]
        [InlineData("capture.saz", null)]
        [InlineData("capture.xmatcap", null)]
        [InlineData("capture.saz", "saz")]
        [InlineData("capture.saz", "sanitized-saz")]
        [InlineData("capture.xmatcap", "xmatcap")]
        public void Parse_RejectsLossyHarTimingConsentForEveryEffectiveNonHarFormat(string output, string format)
        {
            Assert.Contains("--allow-lossy-har-timings", CliCommandLine.ExportOptionNames);
            var args = new List<string>
            {
                "export",
                "capture.xmatcap",
                "--out",
                output,
                "--allow-lossy-har-timings",
            };
            if (format != null)
            {
                args.Add("--format");
                args.Add(format);
            }

            CliParseResult parsed = CliCommandLine.Parse(args.ToArray());

            Assert.False(parsed.Succeeded);
            Assert.Equal("cli.usage.invalid-value", parsed.Error?.Code);
        }

        [Fact]
        public void Json_WritesOneHarTimingPolicyAndNullCountsBeforeExecution()
        {
            CliParseResult parsed = CliCommandLine.Parse(new[]
            {
                "export",
                "capture.xmatcap",
                "--out",
                "capture.har",
                "--allow-lossy-har-timings",
            });
            Assert.True(parsed.Succeeded, parsed.Error?.Code);
            var report = new CliReport(CliCommands.Export, "run")
            {
                Export = CliExportReport.From(parsed.Request),
            };

            using JsonDocument document = JsonDocument.Parse(CliJson.Serialize(report));

            JsonElement export = document.RootElement.GetProperty("export");
            Assert.Single(export.EnumerateObject(), property => property.Name == "harTimingPolicy");
            JsonElement har = export.GetProperty("har");
            Assert.Equal(JsonValueKind.Null, har.GetProperty("timingCompatibilitySessions").ValueKind);
            Assert.Equal(JsonValueKind.Null, har.GetProperty("privateRequestBodies").ValueKind);
        }

        [Fact]
        public void Parse_RejectsAValueForTheLossyHarTimingSwitch()
        {
            Assert.Contains("--allow-lossy-har-timings", CliCommandLine.ExportOptionNames);
            CliParseResult parsed = CliCommandLine.Parse(new[]
            {
                "export",
                "capture.xmatcap",
                "--out",
                "capture.har",
                "--allow-lossy-har-timings=true",
            });

            Assert.False(parsed.Succeeded);
            Assert.Equal("cli.usage.invalid-value", parsed.Error?.Code);
        }
    }
}
