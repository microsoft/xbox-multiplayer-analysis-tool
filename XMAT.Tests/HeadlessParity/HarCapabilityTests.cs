// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using XMAT.Operations.Capabilities;

namespace XMAT.Tests.HeadlessParity
{
    public sealed class HarCapabilityTests
    {
        [Fact]
        public void HarImportExportAndSanitizationAreSupportedOnS15AndDocumentedInOrder()
        {
            string[] ids =
            {
                "capture-file.export-har",
                "capture-file.import-har",
                "capture-file.sanitize-har",
            };
            Capability[] capabilities = ids.Select(id =>
                Assert.Single(CapabilityRegistry.All, capability => capability.Id == id)).ToArray();

            Assert.All(capabilities, capability =>
            {
                Assert.Equal(CapabilityStatus.Supported, capability.Status);
                Assert.Equal("S15", capability.Slice);
            });
            Assert.Contains("analyze INPUT.har", capabilities[1].CliRoute, StringComparison.Ordinal);
            Assert.Contains("--format har", capabilities[0].CliRoute, StringComparison.Ordinal);
            Assert.Contains("--format sanitized-har", capabilities[2].CliRoute, StringComparison.Ordinal);
            Assert.Contains(
                CapabilityKeys.Command("XMAT.AppCommands.Import"),
                capabilities[1].GuiEntryPoints);

            string docs = File.ReadAllText(Path.Join(RepositoryPaths.Root, "docs", "cli.md"));
            int previous = -1;
            foreach (string id in ids.OrderBy(value => value, StringComparer.Ordinal))
            {
                int current = docs.IndexOf($"(`{id}`)", StringComparison.Ordinal);
                Assert.True(current > previous, $"{id} must have a sorted docs/cli.md capability row.");
                previous = current;
            }
        }
    }
}
