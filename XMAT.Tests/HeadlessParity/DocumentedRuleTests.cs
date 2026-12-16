// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using XMAT.Cli;
using XMAT.Operations.Captures;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.HeadlessParity
{
    // Rules from CONTRIBUTING.md and AGENTS.md, checked here so they don't depend on reading the comments.
    public class DocumentedRuleTests
    {
        internal const string PathCombineBaselineFile = "PathCombineBaseline.txt";
        internal const string PathCombineWriteVariable = "XMAT_PATH_COMBINE_WRITE";
        private const string PathCombine = "System.IO.Path::Combine";

        // Exit codes are a public contract: a renumbered or reused code fails here, a new one needs a line here and in
        // docs/cli.md.
        [Fact]
        public void ExitCodes_KeepTheirNumbers_AndMatchTheDocumentedTable()
        {
            var expected = new Dictionary<string, int>(StringComparer.Ordinal)
            {
                [nameof(CliExitCodes.Success)] = 0,
                [nameof(CliExitCodes.Usage)] = 2,
                [nameof(CliExitCodes.InvalidInput)] = 3,
                [nameof(CliExitCodes.Prerequisite)] = 4,
                [nameof(CliExitCodes.Conflict)] = 5,
                [nameof(CliExitCodes.Failed)] = 6,
                [nameof(CliExitCodes.CleanupFailed)] = 7,
                [nameof(CliExitCodes.FindingsFound)] = 10,
                [nameof(CliExitCodes.VerifyMismatch)] = 11,
                [nameof(CliExitCodes.RequestsFailed)] = 12,
                [nameof(CliExitCodes.Internal)] = 70,
                [nameof(CliExitCodes.Cancelled)] = 130,
            };
            Dictionary<string, int> actual = typeof(CliExitCodes)
                .GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
                .Where(field => field.IsLiteral && field.FieldType == typeof(int))
                .ToDictionary(field => field.Name, field => (int)field.GetRawConstantValue(), StringComparer.Ordinal);

            Assert.Equal(expected.OrderBy(entry => entry.Key), actual.OrderBy(entry => entry.Key));
            Assert.Equal(expected.Values.OrderBy(code => code), DocumentedExitCodes());
        }

        // AGENTS.md: the GUI and the command line change shaping only through SetNetworkShapingOperation.
        [Fact]
        public void NetworkShaping_IsAppliedOnlyBySetNetworkShapingOperation()
        {
            string apply = typeof(NetworkShapingController).FullName + "::" + nameof(NetworkShapingController.Apply);
            List<string> callers = ProductUses()
                .Where(use => use.Callee == apply)
                .Select(use => use.CallerType)
                .Distinct()
                .ToList();

            Assert.Equal(new[] { typeof(SetNetworkShapingOperation).FullName }, callers);
        }

        // A [TestSeam] member is for tests: product code outside its declaring type may not use it.
        [Fact]
        public void TestSeams_AreUsedOnlyByTheirDeclaringTypes()
        {
            Dictionary<string, string> seams = SeamMembers(typeof(PublicUtilities).Assembly);
            Assert.NotEmpty(seams);

            List<string> offenders = ProductUses()
                .Where(use => seams.TryGetValue(use.Callee, out string owner) && !IsWithin(use.CallerType, owner))
                .Select(use => $"  {use.Caller} uses {use.Callee}")
                .Distinct()
                .OrderBy(line => line, StringComparer.Ordinal)
                .ToList();

            Assert.True(offenders.Count == 0,
                "Product code uses test seams of other types:" + Environment.NewLine + string.Join(Environment.NewLine, offenders));
        }

        [Fact]
        public void SeamScan_FindsUsesFromOtherTypes()
        {
            Dictionary<string, string> seams = SeamMembers(typeof(TestSeamFixture).Assembly);
            string fixture = typeof(TestSeamFixture).FullName;
            string user = typeof(TestSeamFixtureUser).FullName;

            Assert.Equal(fixture, seams[fixture + "::set_" + nameof(TestSeamFixture.Hook)]);
            Assert.Equal(fixture, seams[fixture + "::" + nameof(TestSeamFixture.Field)]);
            List<MemberUse> uses = ForbiddenCallScanner.MemberUses(typeof(TestSeamFixture).Assembly.Location)
                .Where(use => seams.ContainsKey(use.Callee))
                .ToList();
            Assert.Contains(uses, use => use.CallerType == user && use.Callee.EndsWith("::set_Hook", StringComparison.Ordinal));
            Assert.Contains(uses, use => use.CallerType == user && use.Callee.EndsWith("::Field", StringComparison.Ordinal));
            Assert.Contains(uses, use => use.CallerType == fixture);
        }

        // CodeQL (cs/path-combine) flags Path.Combine, which drops earlier segments when a later one is rooted; prefer
        // Path.Join. Existing uses are counted per type in PathCombineBaseline.txt, which may only shrink. Regenerate it
        // with XMAT_PATH_COMBINE_WRITE=1 after removing uses.
        [Fact]
        public void PathCombineUses_MatchTheShrinkOnlyBaseline()
        {
            string baselinePath = Path.Join(RepositoryPaths.Root, "XMAT.Tests", "HeadlessParity", PathCombineBaselineFile);
            Dictionary<string, int> current = PathCombineCounts();
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(PathCombineWriteVariable)))
            {
                var text = new StringBuilder("# Path.Combine call sites per type (shrink-only). Format: assembly|type|count\r\n");
                foreach (KeyValuePair<string, int> entry in current.OrderBy(entry => entry.Key, StringComparer.Ordinal))
                {
                    text.Append(entry.Key).Append('|').Append(entry.Value.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
                }

                File.WriteAllText(baselinePath, text.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                return;
            }

            Dictionary<string, int> baseline = File.ReadAllLines(baselinePath)
                .Where(line => line.Length != 0 && !line.StartsWith("#", StringComparison.Ordinal))
                .Select(line => (Key: line.Substring(0, line.LastIndexOf('|')), Count: int.Parse(
                    line.Substring(line.LastIndexOf('|') + 1), NumberStyles.None, CultureInfo.InvariantCulture)))
                .ToDictionary(entry => entry.Key, entry => entry.Count, StringComparer.Ordinal);

            List<string> grown = current
                .Where(entry => entry.Value > (baseline.TryGetValue(entry.Key, out int allowed) ? allowed : 0))
                .Select(entry => $"  {entry.Key}|{entry.Value}")
                .ToList();
            List<string> shrunk = baseline
                .Where(entry => (current.TryGetValue(entry.Key, out int now) ? now : 0) < entry.Value)
                .Select(entry => $"  {entry.Key}|{(current.TryGetValue(entry.Key, out int now) ? now : 0)}")
                .ToList();

            Assert.True(grown.Count == 0,
                "New Path.Combine calls; use Path.Join for fixed relative segments:" + Environment.NewLine +
                string.Join(Environment.NewLine, grown));
            Assert.True(shrunk.Count == 0,
                $"Fewer Path.Combine calls; lower {PathCombineBaselineFile} to the current counts:" + Environment.NewLine +
                string.Join(Environment.NewLine, shrunk));
        }

        private static IEnumerable<int> DocumentedExitCodes()
        {
            string[] lines = File.ReadAllLines(Path.Join(RepositoryPaths.Root, "docs", "cli.md"));
            int header = Array.FindIndex(lines, line => line.StartsWith("| Exit code | Meaning |", StringComparison.Ordinal));
            Assert.True(header >= 0, "docs/cli.md has no exit code table.");
            return lines.Skip(header + 2)
                .TakeWhile(line => line.StartsWith("|", StringComparison.Ordinal))
                .Select(line => int.Parse(
                    Regex.Match(line, @"^\| *(\d+) *\|").Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture))
                .OrderBy(code => code)
                .ToList();
        }

        private static IEnumerable<MemberUse> ProductUses() =>
            ForbiddenCallRatchetTests.DefaultSources().SelectMany(ForbiddenCallScanner.MemberUses);

        private static Dictionary<string, int> PathCombineCounts()
        {
            IEnumerable<string> sources = new[]
            {
                typeof(PublicUtilities).Assembly.Location,
                typeof(DocumentedRuleTests).Assembly.Location,
            };
            return sources
                .SelectMany(source => ForbiddenCallScanner.MemberUses(source)
                    .Where(use => use.Callee == PathCombine)
                    .Select(use => Path.GetFileName(source) + "|" + use.CallerType))
                .GroupBy(key => key, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        }

        // "Type::member" (accessors for properties) of every [TestSeam] member, mapped to its declaring type.
        private static Dictionary<string, string> SeamMembers(Assembly assembly)
        {
            const BindingFlags All =
                BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
            var seams = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (Type type in assembly.GetTypes())
            {
                IEnumerable<string> names = type.GetMembers(All)
                    .Where(member => member.IsDefined(typeof(TestSeamAttribute), false))
                    .SelectMany(SeamNames);
                foreach (string name in names)
                {
                    seams[type.FullName + "::" + name] = type.FullName;
                }
            }

            return seams;
        }

        private static IEnumerable<string> SeamNames(MemberInfo member) =>
            member is PropertyInfo property
                ? new[] { property.GetMethod, property.SetMethod }.Where(method => method != null).Select(method => method.Name)
                : new[] { member.Name };

        private static bool IsWithin(string callerType, string owner) =>
            callerType == owner || callerType.StartsWith(owner + "+", StringComparison.Ordinal);
    }

    internal sealed class TestSeamFixture
    {
        [TestSeam]
        internal Action Hook { get; set; }

        [TestSeam]
        internal static int Field;

        internal void Run() => Hook?.Invoke();
    }

    internal static class TestSeamFixtureUser
    {
        internal static void Use(TestSeamFixture fixture)
        {
            fixture.Hook = () => { };
            TestSeamFixture.Field = 1;
        }
    }
}
