// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Reflection;
using XMAT.Cli;
using XMAT.Operations.Capabilities;
using XMAT.Operations.Replay;

namespace XMAT.Tests.HeadlessParity
{
    // Resolving <@INCLUDE@> tokens is a capability of its own, in slice S14: the composer's Resolve include tokens and
    // the review window that it asks in, the shared operation that both adapters use, and a command line for every
    // command that takes a --body-file, as the capability table in docs/cli.md shows them.
    public sealed class BodyIncludesCapabilityTests
    {
        private const string Id = "request.body-includes";

        [Fact]
        public void BodyIncludes_IsSupportedInS14_ByTheComposerAndEveryCommandThatTakesABodyFile()
        {
            Capability includes = Assert.Single(CapabilityRegistry.All, capability => capability.Id == Id);
            string resolve = CapabilityKeys.Click(
                "Engines/WebServiceProxy/Windows/RequestComposerWindow.xaml", "ResolveIncludes_Click");
            string review = CapabilityKeys.Window("XMAT.WebServiceCapture.IncludeReviewWindow");

            Assert.Equal((CapabilityStatus.Supported, "S14"), (includes.Status, includes.Slice));
            Assert.Equal("XMAT.Operations.Replay.RequestIncludeOperation", includes.Operation);
            Assert.Equal(new[] { resolve, review }, includes.GuiEntryPoints);
            Assert.Equal(CliCommands.Compose, CliCatalog.CommandOf(includes.CliRoute));
            Assert.Equal(
                new[] { "code", CliCommands.Compose, CliCommands.Curl, CliCommands.Replay, CliCommands.SaveRequest },
                includes.CliRoutes.Select(CliCatalog.CommandOf).Order(StringComparer.Ordinal));
            Assert.All(includes.CliRoutes, route =>
            {
                Assert.Contains("--body-file FILE", route, StringComparison.Ordinal);
                Assert.Contains("--expand-includes", route, StringComparison.Ordinal);
                Assert.Contains("--allow-include FILE", route, StringComparison.Ordinal);
            });
        }

        [Fact]
        public void TheCapabilityTable_ShowsBodyIncludesInS14()
        {
            string docs = File.ReadAllText(Path.Join(RepositoryPaths.Root, "docs", "cli.md"));
            static bool IsRow(string line) =>
                line.StartsWith("| ", StringComparison.Ordinal) && line.Contains($"(`{Id}`)", StringComparison.Ordinal);

            string row = Assert.Single(docs.Split('\n'), IsRow);
            Assert.EndsWith("| Supported (S14) |", row.TrimEnd('\r'), StringComparison.Ordinal);
        }

        // docs/cli.md names every code that --expand-includes can report.
        [Fact]
        public void TheDocs_NameEveryIncludeCode()
        {
            string docs = File.ReadAllText(Path.Join(RepositoryPaths.Root, "docs", "cli.md"));
            string[] codes = typeof(IncludeCodes).GetFields(BindingFlags.Static | BindingFlags.NonPublic)
                .Where(field => field.IsLiteral && field.FieldType == typeof(string))
                .Select(field => (string)field.GetRawConstantValue())
                .ToArray();

            Assert.NotEmpty(codes);
            Assert.All(codes, code => Assert.Contains("`" + code + "`", docs, StringComparison.Ordinal));
        }
    }
}
