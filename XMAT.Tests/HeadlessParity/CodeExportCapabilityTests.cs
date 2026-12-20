// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Reflection;
using XMAT.Cli;
using XMAT.Operations.Capabilities;
using XMAT.Operations.Replay;

namespace XMAT.Tests.HeadlessParity
{
    public sealed class CodeExportCapabilityTests
    {
        private const string Id = "request.code-export";
        private const string Composer = "Engines/WebServiceProxy/Windows/RequestComposerWindow.xaml";

        [Fact]
        public void CodeExport_IsSupportedInS16_ByTheComposerAndXmatCode()
        {
            Capability code = Assert.Single(CapabilityRegistry.All, capability => capability.Id == Id);

            Assert.Equal((CapabilityStatus.Supported, "S16"), (code.Status, code.Slice));
            Assert.Equal("XMAT.Operations.Replay.RequestCodeExportOperation", code.Operation);
            Assert.Equal(
                new[] { "ExportCode_Click", "CopyCode_Click", "SaveCode_Click" }
                    .Select(handler => CapabilityKeys.Click(Composer, handler)),
                code.GuiEntryPoints);
            Assert.Equal("code", CliCatalog.CommandOf(code.CliRoute));
            Assert.Contains("code", CliCommands.Implemented);
            Assert.Contains("--language powershell|csharp|python", code.CliRoute, StringComparison.Ordinal);
            Assert.Contains("[--http-version auto|1.1|2]", code.CliRoute, StringComparison.Ordinal);
            IEnumerable<string> named = code.CliRoute
                .Split(new[] { ' ', '[', ']' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(token => token.StartsWith("--", StringComparison.Ordinal));
            Assert.Equal(
                CliCommandLine.CurlOptionNames.Append("--language").Order(StringComparer.Ordinal),
                named.Order(StringComparer.Ordinal));
        }

        [Fact]
        public void TheCurlExport_KeepsItsOwnCapabilityInS9()
        {
            Capability curl = Assert.Single(CapabilityRegistry.All, capability => capability.Id == "request.curl");

            Assert.Equal((CapabilityStatus.Supported, "S9"), (curl.Status, curl.Slice));
            Assert.Equal(CliCommands.Curl, CliCatalog.CommandOf(curl.CliRoute));
            Assert.Equal(
                new[] { "CopyCurl_Click", "SaveCurl_Click" }.Select(handler => CapabilityKeys.Click(Composer, handler)),
                curl.GuiEntryPoints);
        }

        [Fact]
        public void TheCapabilityTable_ShowsCodeExportInS16()
        {
            string docs = File.ReadAllText(Path.Join(RepositoryPaths.Root, "docs", "cli.md"));
            static bool IsRow(string line) =>
                line.StartsWith("| ", StringComparison.Ordinal) && line.Contains($"(`{Id}`)", StringComparison.Ordinal);

            string row = Assert.Single(docs.Split('\n'), IsRow);
            Assert.EndsWith("| Supported (S16) |", row.TrimEnd('\r'), StringComparison.Ordinal);
        }

        [Fact]
        public void TheDocs_NameEveryCodeExportCode_AndTheTool()
        {
            string cli = File.ReadAllText(Path.Join(RepositoryPaths.Root, "docs", "cli.md"));
            string agents = File.ReadAllText(Path.Join(RepositoryPaths.Root, "docs", "agent-access.md"));
            string[] codes = typeof(CodeExportCodes).GetFields(BindingFlags.Static | BindingFlags.NonPublic)
                .Where(field => field.IsLiteral && field.FieldType == typeof(string))
                .Select(field => (string)field.GetRawConstantValue())
                .ToArray();

            Assert.NotEmpty(codes);
            Assert.All(codes, code => Assert.Contains("`" + code + "`", cli, StringComparison.Ordinal));
            Assert.Contains("`xmat_export_request_code`", agents, StringComparison.Ordinal);
        }

        [Fact]
        public void EverySurface_ExportsThroughTheOperation_AndNoneRendersWithTestHooks()
        {
            IReadOnlyList<MemberUse> uses =
                ForbiddenCallScanner.MemberUses(typeof(RequestCodeExportOperation).Assembly.Location);
            string execute = typeof(RequestCodeExportOperation).FullName + "::ExecuteAsync";
            string renderer = typeof(RequestCodeRenderer).FullName;
            string hooks = typeof(CodeExportTestHooks).FullName;
            string[] adapters =
            [
                typeof(XMAT.WebServiceCapture.RequestComposerWindow).FullName,
                typeof(CliCodeCommand).FullName,
                typeof(XMAT.AgentAccess.AgentDataApplication).FullName,
            ];

            Assert.All(adapters, adapter => Assert.Contains(
                uses, use => IsWithin(use.CallerType, adapter) && use.Callee == execute));
            Assert.Contains(
                uses, use => use.Callee == hooks + "::get_TrustedRootPem" && IsWithin(use.CallerType, renderer));
            Assert.DoesNotContain(
                uses,
                use => use.Callee.StartsWith(hooks + "::", StringComparison.Ordinal) &&
                    !IsWithin(use.CallerType, hooks) &&
                    (use.Callee == hooks + "::.ctor" || !IsWithin(use.CallerType, renderer)));
            Assert.DoesNotContain(
                uses,
                use => use.Callee == renderer + "::WriteWithTestHooks" && !IsWithin(use.CallerType, renderer));
        }

        private static bool IsWithin(string callerType, string owner) =>
            callerType == owner || callerType.StartsWith(owner + "+", StringComparison.Ordinal);
    }
}
