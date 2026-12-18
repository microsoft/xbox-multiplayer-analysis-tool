// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace XMAT.Tests.HeadlessParity
{
    public sealed class AgentMcpIntegrationTestHygieneTests
    {
        [Fact]
        public void AgentMcpIntegrationPartialsUseDispatcherPumpingHelpers()
        {
            string directory = Path.Join(RepositoryPaths.Root, "XMAT.Tests");
            string[] files = Directory.GetFiles(
                directory,
                "AgentMcpIntegrationTests*.cs",
                SearchOption.TopDirectoryOnly);

            Assert.NotEmpty(files);
            string integrationType = typeof(AgentMcpIntegrationTests).FullName;
            string[] blockingMembers = ForbiddenCallScanner
                .MemberUses(typeof(AgentMcpIntegrationTests).Assembly.Location)
                    .Where(use =>
                        (use.CallerType == integrationType ||
                            use.CallerType.StartsWith(integrationType + "+", StringComparison.Ordinal)) &&
                        ForbiddenCallScanner.IsBlockingTaskWait(use) &&
                        !IsReviewedBlockingWait(use))
                    .Select(use => use.Caller + " -> " + use.Callee)
                    .Distinct()
                    .Order(StringComparer.Ordinal)
                    .ToArray();
            string[] explicitAwaiterWaits = files
                .SelectMany(file => ExplicitAwaiterGetResultLines(File.ReadAllText(file))
                    .Select(line => Path.GetFileName(file) + ":" + line))
                    .Order(StringComparer.Ordinal)
                    .ToArray();

            Assert.True(
                blockingMembers.Length == 0 && explicitAwaiterWaits.Length == 0,
                "Agent MCP integration tests must use Complete/Finish pumping helpers, not blocking task waits:" +
                Environment.NewLine +
                string.Join(Environment.NewLine, blockingMembers.Concat(explicitAwaiterWaits)));
        }

        [Fact]
        public void ScannerResolvesTaskWaitsAndRecognizesOnlyExplicitAwaiterSyntax()
        {
            string fixture = typeof(TaskWaitScannerFixture).FullName;
            string[] blocking = ForbiddenCallScanner.MemberUses(typeof(TaskWaitScannerFixture).Assembly.Location)
                    .Where(use => use.CallerType == fixture && ForbiddenCallScanner.IsBlockingTaskWait(use))
                    .Select(use => use.Caller)
                    .Distinct()
                    .Order(StringComparer.Ordinal)
                    .ToArray();

            Assert.Equal(
                new[]
                {
                    fixture + "::TaskResult",
                    fixture + "::TaskWait",
                    fixture + "::TaskWaitAll",
                    fixture + "::TaskWaitAny",
                    fixture + "::ValueTaskResult",
                },
                blocking);
            Assert.True(IsReviewedBlockingWait(new(
                typeof(AgentMcpIntegrationTests).FullName + "+Gate",
                typeof(AgentMcpIntegrationTests).FullName + "+Gate::Pass",
                "System.Threading.Tasks.Task::Wait")));
            Assert.False(IsReviewedBlockingWait(new(
                typeof(AgentMcpIntegrationTests).FullName + "+GateUnexpected",
                typeof(AgentMcpIntegrationTests).FullName + "+GateUnexpected::Pass",
                "System.Threading.Tasks.Task::Wait")));
            Assert.Equal(2, ExplicitAwaiterGetResultLines(
                """
                    using System.Threading.Tasks;
                    internal sealed class Fixture
                    {
                        internal async Task<int> Await(Task<int> task) => await task;
                        internal int Block(Task<int> task) => task.GetAwaiter().GetResult();
                        internal int Split(Task<int> task)
                        {
                            var awaiter = task.GetAwaiter();
                            return awaiter.GetResult();
                        }
                        internal string Text => "task.GetAwaiter().GetResult()";
                        // task.GetAwaiter().GetResult()
                    }
                """).Count);
        }

        private static IReadOnlyList<int> ExplicitAwaiterGetResultLines(string source)
        {
            var root = CSharpSyntaxTree.ParseText(source).GetRoot();
            HashSet<string> awaiters = root.DescendantNodes().OfType<VariableDeclaratorSyntax>().Where(variable =>
                    variable.Initializer?.Value is InvocationExpressionSyntax invocation &&
                    invocation.Expression is MemberAccessExpressionSyntax member &&
                    member.Name.Identifier.ValueText == "GetAwaiter")
                .Select(variable => variable.Identifier.ValueText)
                .ToHashSet(StringComparer.Ordinal);
            return root.DescendantNodes().OfType<InvocationExpressionSyntax>().Where(invocation =>
                    IsExplicitAwaiterGetResult(invocation) || IsSplitAwaiterGetResult(invocation, awaiters))
                .Select(invocation => invocation.GetLocation().GetLineSpan().StartLinePosition.Line + 1)
                .ToArray();
        }

        private static bool IsExplicitAwaiterGetResult(InvocationExpressionSyntax invocation)
        {
            if (invocation.Expression is not MemberAccessExpressionSyntax result ||
                result.Name.Identifier.ValueText != "GetResult" ||
                result.Expression is not InvocationExpressionSyntax awaiter ||
                awaiter.Expression is not MemberAccessExpressionSyntax getAwaiter)
            {
                return false;
            }
            return getAwaiter.Name.Identifier.ValueText == "GetAwaiter";
        }

        private static bool IsSplitAwaiterGetResult(
            InvocationExpressionSyntax invocation,
            IReadOnlySet<string> awaiters) =>
            invocation.Expression is MemberAccessExpressionSyntax
            {
                Expression: IdentifierNameSyntax identifier,
            } result &&
            result.Name.Identifier.ValueText == "GetResult" &&
            awaiters.Contains(identifier.Identifier.ValueText);

        private static bool IsReviewedBlockingWait(MemberUse use) =>
            use.Caller == typeof(AgentMcpIntegrationTests).FullName + "+Gate::Pass" &&
            use.Callee == "System.Threading.Tasks.Task::Wait";
    }

    internal static class TaskWaitScannerFixture
    {
        internal static int TaskResult(Task<int> task) => task.Result;

        internal static void TaskWait(Task task) => task.Wait();

        internal static void TaskWaitAll(Task task) => Task.WaitAll(task);

        internal static int TaskWaitAny(Task task) => Task.WaitAny(task);

        internal static int ValueTaskResult(ValueTask<int> task) => task.Result;

        internal static async Task<int> OrdinaryAwait(Task<int> task) => await task;

        internal static int DtoResult(TaskWaitScannerDto value) => value.Result;

        internal static void DtoWait(TaskWaitScannerDto value) => value.Wait();
    }

    internal sealed class TaskWaitScannerDto
    {
        internal int Result => 1;

        internal void Wait()
        {
        }
    }
}
