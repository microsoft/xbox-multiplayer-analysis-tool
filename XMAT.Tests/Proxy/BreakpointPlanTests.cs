// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using XMAT.Operations;
using XMAT.Operations.Captures;
using XMAT.Operations.Matching;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Proxy
{
    public sealed class BreakpointPlanTests
    {
        [Theory]
        [InlineData("Glob", "Native", "https://*.example.test/Case/*",
            "POST", "post", "https://api.example.test/Case/item?x=1", true)]
        [InlineData("Exact", "Native", "https://EXAMPLE.test/Case?x=1",
            "GET", "GET", "https://example.test/Case?x=1", true)]
        [InlineData("Contains", "OrdinalIgnoreCase", "/case?x=",
            "*", "GET", "https://example.test/Case?x=1", true)]
        [InlineData("Not", "Ordinal", "/health",
            "GET", "GET", "https://example.test/api", true)]
        [InlineData("Regex", "Native", @"^https://example\.test/items/\d+\?mode=full$",
            "GET", "GET", "https://example.test/items/42?mode=full", true)]
        [InlineData("Exact", "Native", "https://example.test/items?mode=full",
            "POST", "GET", "https://example.test/items?mode=full", false)]
        public void SharedMatcherPreservesAutoResponderSemantics(
            string modeName,
            string comparisonName,
            string pattern,
            string configuredMethod,
            string requestMethod,
            string requestUrl,
            bool expected)
        {
            HttpRequestMatchMode mode = Enum.Parse<HttpRequestMatchMode>(modeName);
            HttpRequestMatchComparison comparison =
                Enum.Parse<HttpRequestMatchComparison>(comparisonName);
            var spec = new HttpRequestMatcherSpec(pattern, configuredMethod, mode, comparison);
            HttpRequestMatcher matcher = HttpRequestMatcher.Compile(spec);
            var compatibility = new AutoResponderMatcher(
                pattern,
                configuredMethod,
                AutoResponderMode(mode),
                AutoResponderComparison(comparison));
            var url = new Uri(requestUrl);

            Assert.Equal(compatibility.Pattern, matcher.Pattern);
            Assert.Equal(compatibility.Method, matcher.Method);
            Assert.Equal(compatibility.Matches(requestMethod, url), matcher.Matches(requestMethod, url));
            Assert.Equal(expected, matcher.Matches(requestMethod, url));
        }

        [Fact]
        public void SharedMatcherPreservesLimitsAndRejectsUnsupportedRegex()
        {
            Assert.NotNull(HttpRequestMatcher.Compile(new(
                new string('a', 2048),
                "GET",
                HttpRequestMatchMode.Contains,
                HttpRequestMatchComparison.Ordinal)));
            Assert.Throws<ArgumentException>(() => HttpRequestMatcher.Compile(new(
                new string('a', 2049),
                "GET",
                HttpRequestMatchMode.Contains,
                HttpRequestMatchComparison.Ordinal)));
            Assert.NotNull(HttpRequestMatcher.Compile(new(
                new string('a', 512),
                "GET",
                HttpRequestMatchMode.Regex,
                HttpRequestMatchComparison.Native)));
            Assert.Throws<ArgumentException>(() => HttpRequestMatcher.Compile(new(
                new string('a', 513),
                "GET",
                HttpRequestMatchMode.Regex,
                HttpRequestMatchComparison.Native)));
            Assert.Throws<ArgumentException>(() => HttpRequestMatcher.Compile(new(
                @"(?<=unsupported)path",
                "GET",
                HttpRequestMatchMode.Regex,
                HttpRequestMatchComparison.Native)));
            Assert.Throws<ArgumentException>(() => HttpRequestMatcher.Compile(new(
                @"(path)\1",
                "GET",
                HttpRequestMatchMode.Regex,
                HttpRequestMatchComparison.Native)));
        }

        [Fact]
        public async Task PlanCompilationRejectsInvalidVersionsStagesStatusesMatchersAndScopes()
        {
            BreakpointPlanSpec[] invalid =
            [
                Spec(version: 2),
                Spec(stages: BreakpointCheckpointFlags.None),
                Spec(stages: (BreakpointCheckpointFlags)8),
                Spec(statuses: new HashSet<int>()),
                Spec(stages: BreakpointCheckpointFlags.Request, statuses: new HashSet<int> { 200 }),
                Spec(stages: BreakpointCheckpointFlags.MockResponse, statuses: new HashSet<int> { 199 }),
                Spec(stages: BreakpointCheckpointFlags.ForwardedResponse, statuses: new HashSet<int> { 600 }),
                Spec(pattern: "http://user@127.0.0.1/path"),
                Spec(pattern: "http://127.0.0.1/path#fragment"),
                Spec(pattern: "http://localhost/path"),
                Spec(pattern: "http://192.0.2.1/path"),
                Spec(pattern: "(?<=unsupported)", mode: HttpRequestMatchMode.Regex),
                Spec(method: "GET POST"),
                new(1, BreakpointTargetScope.LoopbackOnly, null),
                new(
                    1,
                    BreakpointTargetScope.LoopbackOnly,
                    new(null, BreakpointCheckpointFlags.Request)),
                new(1, (BreakpointTargetScope)7, Spec().Checkpoint),
            ];

            foreach (BreakpointPlanSpec spec in invalid)
            {
                OperationResult<BreakpointPlan> result = await CompileAsync(spec);
                Assert.Equal(OperationOutcome.InvalidInput, result.Outcome);
                Assert.Null(result.Value);
                Assert.NotEmpty(result.Diagnostics);
            }
        }

        [Fact]
        public async Task PlanCompilationAllowsQueriesAnyHttpOriginsAndFreezesStatusCodes()
        {
            var statuses = new HashSet<int> { 200, 429, 599 };
            BreakpointPlanSpec spec = Spec(
                pattern: "https://api.example.test/items?mode=full",
                method: "POST",
                scope: BreakpointTargetScope.AnyHttpOrigin,
                stages: BreakpointCheckpointFlags.Request |
                    BreakpointCheckpointFlags.MockResponse |
                    BreakpointCheckpointFlags.ForwardedResponse,
                statuses: statuses);

            OperationResult<BreakpointPlan> compiled = await CompileAsync(spec);

            Assert.True(compiled.Succeeded);
            Assert.Empty(compiled.Diagnostics);
            BreakpointPlan plan = compiled.Value;
            Assert.Equal(BreakpointTargetScope.AnyHttpOrigin, plan.Scope);
            Assert.Equal(spec.Checkpoint.Stages, plan.Stages);
            Assert.True(plan.Matcher.Matches(
                "POST",
                new Uri("https://api.example.test/items?mode=full"),
                effectiveHttpTarget: true));
            Assert.False(plan.Matcher.Matches(
                "GET",
                new Uri("https://api.example.test/items?mode=full"),
                effectiveHttpTarget: true));
            Assert.False(plan.Matcher.Matches(
                "POST",
                new Uri("https://api.example.test/items?mode=other"),
                effectiveHttpTarget: true));
            Assert.Equal([200, 429, 599], plan.StatusCodes.Order());

            statuses.Clear();
            statuses.Add(503);
            Assert.Equal([200, 429, 599], plan.StatusCodes.Order());

            OperationResult<BreakpointPlan> loopbackQuery = await CompileAsync(
                Spec(pattern: "http://127.0.0.1/items?mode=full"));
            Assert.True(loopbackQuery.Succeeded);
            Assert.Equal(BreakpointTargetScope.LoopbackOnly, loopbackQuery.Value.Scope);
            Assert.Null(loopbackQuery.Value.StatusCodes);
        }

        [Fact]
        public async Task LoopbackOnlyNonExactMatchersStillRequireALiteralLoopbackOrigin()
        {
            OperationResult<BreakpointPlan> compiled = await CompileAsync(Spec(
                pattern: "http://*/items*",
                mode: HttpRequestMatchMode.Glob,
                stages: BreakpointCheckpointFlags.Request));
            Assert.True(compiled.Succeeded);
            await using var coordinator = new BreakpointCoordinator(compiled.Value);

            Assert.Null(coordinator.BeginFlight("GET", new("http://api.example.test/items")));
            Assert.Null(coordinator.BeginFlight("GET", new("http://localhost/items")));
            Assert.NotNull(coordinator.BeginFlight("GET", new("http://127.0.0.1/items")));
        }

        private static BreakpointPlanSpec Spec(
            int version = 1,
            string pattern = "http://127.0.0.1/items?mode=full",
            string method = "GET",
            HttpRequestMatchMode mode = HttpRequestMatchMode.Exact,
            HttpRequestMatchComparison comparison = HttpRequestMatchComparison.Native,
            BreakpointTargetScope scope = BreakpointTargetScope.LoopbackOnly,
            BreakpointCheckpointFlags stages = BreakpointCheckpointFlags.Request |
                BreakpointCheckpointFlags.ForwardedResponse,
            IReadOnlySet<int> statuses = null) =>
            new(
                version,
                scope,
                new(
                    new(pattern, method, mode, comparison),
                    stages,
                    statuses));

        private static Task<OperationResult<BreakpointPlan>> CompileAsync(BreakpointPlanSpec spec) =>
            new CompileBreakpointPlanOperation().ExecuteAsync(
                spec,
                OperationContext.None,
                CancellationToken.None);

        private static AutoResponderMatchMode AutoResponderMode(HttpRequestMatchMode mode) =>
            mode switch
            {
                HttpRequestMatchMode.Glob => AutoResponderMatchMode.LegacyGlob,
                HttpRequestMatchMode.Exact => AutoResponderMatchMode.Exact,
                HttpRequestMatchMode.Contains => AutoResponderMatchMode.Contains,
                HttpRequestMatchMode.Not => AutoResponderMatchMode.Not,
                HttpRequestMatchMode.Regex => AutoResponderMatchMode.Regex,
                _ => throw new ArgumentOutOfRangeException(nameof(mode)),
            };

        private static AutoResponderMatchComparison AutoResponderComparison(
            HttpRequestMatchComparison comparison) =>
            comparison switch
            {
                HttpRequestMatchComparison.Native => AutoResponderMatchComparison.Native,
                HttpRequestMatchComparison.Ordinal => AutoResponderMatchComparison.Ordinal,
                HttpRequestMatchComparison.OrdinalIgnoreCase => AutoResponderMatchComparison.OrdinalIgnoreCase,
                _ => throw new ArgumentOutOfRangeException(nameof(comparison)),
            };
    }
}
