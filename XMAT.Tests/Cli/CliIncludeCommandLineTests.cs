// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using XMAT.Cli;

namespace XMAT.Tests.Cli
{
    // --expand-includes and --allow-include as xmat parses them: the commands that take them, the usage errors, whose
    // message repeats nothing that was typed, and the one option that becomes repeatable. Nothing is read when parsing.
    public sealed class CliIncludeCommandLineTests
    {
        private const string Canary = "XMATINCLUDECANARY11";
        private const string A = @"C:\data\a.bin";
        private const string B = @"C:\data\b.bin";

        private static readonly string[] Compose = { "compose", "--url", "https://a.test/" };

        private static readonly string[] Expanding =
        {
            "--body-file", "t.txt", "--expand-includes", "--allow-include", A,
        };

        // Every command that takes --body-file takes an expansion of it; curl's consent is checked when it runs.
        [Theory]
        [InlineData("replay", "a.saz", "--request", "1")]
        [InlineData("compose", "--url", "https://a.test/")]
        [InlineData("compose", "--request-file", "r.json")]
        [InlineData("save-request", "--url", "https://a.test/", "--include-sensitive")]
        [InlineData("curl", "--url", "https://a.test/", "--include-sensitive")]
        [InlineData("curl", "--url", "https://a.test/")]
        public void AnExpansion_IsTakenWhereverABodyFileIs(params string[] command)
        {
            CliParseResult result = Parse(command, Expanding.Concat(new[] { "--allow-include", B }).ToArray());

            Assert.True(result.Succeeded, result.Error?.Message);
        }

        // An expansion needs both its switch and at least one allowed file, of a --body-file; --allow-include alone
        // allows nothing.
        [Theory]
        [InlineData("--expand-includes", "--allow-include", A)]
        [InlineData("--body-file", "t.txt", "--expand-includes")]
        [InlineData("--body-file", "t.txt", "--allow-include", A)]
        [InlineData("--allow-include", A)]
        public void AnExpansion_NeedsABodyFileItsSwitchAndAnAllowedFile(params string[] options)
        {
            Assert.Equal("cli.usage.missing-option", Parse(Compose, options).Error?.Code);
        }

        // The switch is given once and takes no value, and a form is no body file.
        [Theory]
        [InlineData("cli.usage.duplicate-option", "--expand-includes")]
        [InlineData("cli.usage.conflicting-options", "--form", "a=b")]
        [InlineData("cli.usage.conflicting-options", "--form-string", "a=b")]
        public void AnExpansion_TakesItsSwitchOnce_AndNoForm(string code, params string[] options)
        {
            Assert.Equal(code, Parse(Compose, Expanding.Concat(options).ToArray()).Error?.Code);
        }

        [Fact]
        public void TheSwitch_TakesNoValue()
        {
            CliParseResult result = Parse(
                Compose, "--body-file", "t.txt", "--expand-includes=yes", "--allow-include", A);

            Assert.Equal("cli.usage.invalid-value", result.Error?.Code);
        }

        // An allowed file is a plain local path, as a token's is.
        [Theory]
        [InlineData("relative.bin")]
        [InlineData(@"\\server\share\a.bin")]
        [InlineData(@"\\?\C:\data\a.bin")]
        [InlineData(@"C:\data\..\a.bin")]
        [InlineData(@"C:\data\a.bin:ads")]
        [InlineData(@"C:\data\CON")]
        [InlineData("C:/data/a.bin")]
        [InlineData(@"C:\data\a.bin.")]
        public void AllowInclude_TakesOnlyAPathInTheGrammar(string path)
        {
            CliParseResult result = Parse(
                Compose, "--body-file", "t.txt", "--expand-includes", "--allow-include", path);

            Assert.Equal("cli.usage.invalid-value", result.Error?.Code);
        }

        // Each file is allowed once, by one spelling: the same file again, in any case, is refused.
        [Theory]
        [InlineData(A)]
        [InlineData(@"c:\DATA\A.BIN")]
        public void AllowInclude_RefusesTheSameFileTwice(string again)
        {
            CliParseResult result = Parse(Compose, Expanding.Concat(new[] { "--allow-include", again }).ToArray());

            Assert.Equal("cli.usage.invalid-value", result.Error?.Code);
        }

        // No control character, C0 or C1, is in an allowed file's folder or in its name.
        [Theory]
        [InlineData('\u0001')]
        [InlineData('\u0085')]
        [InlineData('\u009f')]
        public void AllowInclude_RefusesAControlCharacterInAnyName(char control)
        {
            foreach (string path in new[] { @"C:\da" + control + @"ta\a.bin", @"C:\data\a" + control + ".bin" })
            {
                CliParseResult result = Parse(
                    Compose, "--body-file", "t.txt", "--expand-includes", "--allow-include", path);

                Assert.Equal("cli.usage.invalid-value", result.Error?.Code);
            }
        }

        // A request file's own body is never a template: only --body-file is, so --empty-body cannot be expanded.
        [Fact]
        public void ARequestFilesBody_IsNeverExpanded()
        {
            string[] fromFile = { "compose", "--request-file", "r.json" };

            CliParseResult result = Parse(fromFile, "--empty-body", "--expand-includes", "--allow-include", A);

            Assert.Equal("cli.usage.missing-option", result.Error?.Code);
        }

        // A save without --include-sensitive is a template, which keeps no body: expanding one would read files for
        // nothing, so it is refused before anything is read.
        [Fact]
        public void SaveRequest_ExpandsOnlyWithItsContent()
        {
            string[] save = { "save-request", "--url", "https://a.test/" };

            Assert.Equal("cli.usage.missing-option", Parse(save, Expanding).Error?.Code);
            Assert.True(Parse(save, Expanding.Append("--include-sensitive").ToArray()).Succeeded);
        }

        // Raw mode sends its file's exact bytes: there is no body file to expand.
        [Fact]
        public void Raw_TakesNoExpansion()
        {
            string[] raw = { "compose", "--raw", "r.http", "--target", "http://127.0.0.1:9" };

            CliParseResult result = Parse(raw, "--expand-includes", "--allow-include", A);

            Assert.Equal("cli.usage.conflicting-options", result.Error?.Code);
        }

        // At most 16 files can be allowed, as a template names at most 16.
        [Fact]
        public void AllowInclude_TakesAtMost16Files()
        {
            static string[] Allowed(int count) => Enumerable.Range(1, count)
                .SelectMany(index => new[] { "--allow-include", $@"C:\data\f{index}.bin" }).ToArray();
            string[] expanding = { "--body-file", "t.txt", "--expand-includes" };

            Assert.True(Parse(Compose, expanding.Concat(Allowed(16)).ToArray()).Succeeded);
            Assert.Equal(
                "cli.usage.invalid-value", Parse(Compose, expanding.Concat(Allowed(17)).ToArray()).Error?.Code);
        }

        // --allow-include is the only option that this adds to those that repeat.
        [Fact]
        public void OnlyAllowIncludeRepeats()
        {
            Assert.True(Parse(Compose, Expanding.Concat(new[] { "--allow-include", B }).ToArray()).Succeeded);
            CliParseResult twice = Parse(Compose, "--body-file", "a.txt", "--body-file", "b.txt");
            CliParseResult again = Parse(Compose, Expanding.Concat(new[] { "--body-file", "u.txt" }).ToArray());
            Assert.Equal("cli.usage.duplicate-option", twice.Error?.Code);
            Assert.Equal("cli.usage.duplicate-option", again.Error?.Code);
        }

        // A refusal names options, never a value: not a path, whole or in part.
        [Theory]
        [InlineData(Canary + ".bin")]
        [InlineData(@"\\" + Canary + @"\share\a.bin")]
        [InlineData(@"C:\" + Canary + @"\..\a.bin")]
        [InlineData(@"C:\" + Canary + @"\nul")]
        public void Refusals_RepeatNothingThatWasTyped(string allowed)
        {
            CliParseResult result = Parse(
                Compose, "--body-file", Canary + ".txt", "--expand-includes", "--allow-include", allowed);

            Assert.Equal("cli.usage.invalid-value", result.Error?.Code);
            Assert.DoesNotContain(Canary, result.Error.Message, StringComparison.OrdinalIgnoreCase);
        }

        // Commands without a request body know neither option.
        [Theory]
        [InlineData("analyze", "a.saz")]
        [InlineData("export", "a.saz")]
        public void CommandsWithoutABody_TakeNoExpansion(params string[] command)
        {
            Assert.Equal("cli.usage.unknown-option", Parse(command, "--expand-includes").Error?.Code);
            Assert.Equal("cli.usage.unknown-option", Parse(command, "--allow-include", A).Error?.Code);
        }

        // The command, then --out, then the options.
        private static CliParseResult Parse(string[] command, params string[] options) =>
            CliCommandLine.Parse(command.Concat(new[] { "--out", "o" }).Concat(options).ToArray());
    }
}
