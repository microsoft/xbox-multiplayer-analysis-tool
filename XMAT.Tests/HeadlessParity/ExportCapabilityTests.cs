// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using XMAT.Cli;
using XMAT.Operations.Capabilities;
using XMAT.Operations.Captures;

namespace XMAT.Tests.HeadlessParity
{
    // Every export format runs headless: xmat export and the GUI's export entry points (File > Export, File > Export
    // Sanitized and the capture list's row menu) use the shared export operation, and the export command lines, which
    // help and docs/cli.md show, name exactly the options that the parser accepts.
    public class ExportCapabilityTests
    {
        private const string Operation = "XMAT.Operations.Export.ExportCaptureSessionsOperation";
        private const string ProxyCommands = "XMAT.WebServiceCapture.WebServiceProxyCommands.";

        [Fact]
        public void Export_IsSupportedForEveryFormatThroughTheSharedOperation()
        {
            Capability[] export = CliCatalog.CapabilitiesOf(CliCommands.Export)
                .Where(capability => capability.Operation == Operation)
                .ToArray();
            string[] named = export
                .SelectMany(capability => capability.CliRoute.Split(
                    new[] { ' ', '[', ']' },
                    StringSplitOptions.RemoveEmptyEntries))
                .Where(token => token.StartsWith("--", StringComparison.Ordinal))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(option => option, StringComparer.Ordinal)
                .ToArray();

            Assert.Equal(
                new[]
                {
                    "capture-file.export-har",
                    "capture-file.export-saz",
                    "capture-file.export-xmatcap",
                    "capture-file.sanitize",
                    "capture-file.sanitize-har",
                },
                export.Select(capability => capability.Id));
            Assert.Equal(
                CliCommandLine.ExportOptionNames.OrderBy(option => option, StringComparer.Ordinal),
                named);
            Assert.Equal("S10", export.Single(item => item.Id == "capture-file.export-xmatcap").Slice);
            Assert.Equal(
                new[] { "capture-file.export-har", "capture-file.sanitize-har" },
                export.Where(item => item.Slice == "S15").Select(item => item.Id));
            Assert.Contains(
                "--format sanitized-saz",
                export.Single(item => item.Id == "capture-file.sanitize").CliRoute,
                StringComparison.Ordinal);
            Assert.Contains(
                "--format sanitized-har",
                export.Single(item => item.Id == "capture-file.sanitize-har").CliRoute,
                StringComparison.Ordinal);
            foreach (Capability capability in export)
            {
                string fileCommand = capability.Id is "capture-file.sanitize" or "capture-file.sanitize-har"
                    ? "ExportSanitized"
                    : "Export";
                Assert.Contains(CapabilityKeys.Command("XMAT.AppCommands." + fileCommand), capability.GuiEntryPoints);
                Assert.Contains(
                    CapabilityKeys.Command(ProxyCommands + "ExportSelectedSessions"),
                    capability.GuiEntryPoints);
                Assert.Contains(
                    CapabilityKeys.Command(ProxyCommands + "ExportVisibleSessions"),
                    capability.GuiEntryPoints);
            }
        }

        // export also selects sessions by process: that capability is the shared filtering operation, not a format.
        [Fact]
        public void Export_SelectsByProcessThroughTheSharedFilteringOperation()
        {
            Capability process = Assert.Single(
                CliCatalog.CapabilitiesOf(CliCommands.Export),
                capability => capability.Operation != Operation);

            Assert.Equal("capture.process-filter", process.Id);
            Assert.Equal(typeof(FilterCaptureSessionsOperation).FullName, process.Operation);
        }
    }
}
