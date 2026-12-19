// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using XMAT.Operations;
using XMAT.Operations.Captures;
using XMAT.Operations.Matching;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;

namespace XMAT.Tests
{
    // Plans and a gateway that the breakpoint observer tests apply to captures.
    internal static class BreakpointObserverTestData
    {
        internal const string LoopbackUrl = "http://127.0.0.1:9/plan-canary?mode=full";
        internal const string OriginUrl = "https://api.example.test/plan-canary?mode=full";

        internal const BreakpointCheckpointFlags EveryCheckpoint = BreakpointCheckpointFlags.Request |
            BreakpointCheckpointFlags.MockResponse | BreakpointCheckpointFlags.ForwardedResponse;

        internal static CaptureBreakpointStage[] EveryStage { get; } =
        [
            CaptureBreakpointStage.Request, CaptureBreakpointStage.MockResponse, CaptureBreakpointStage.OriginResponse,
        ];

        // An applied local test setup that pauses under a plan of these stages.
        internal static BreakpointConfiguration Pausing(
            BreakpointCheckpointFlags stages, BreakpointTargetScope scope = BreakpointTargetScope.LoopbackOnly) =>
            new(true, true, null, Plan(stages, scope));

        internal static BreakpointPlan Plan(
            BreakpointCheckpointFlags stages, BreakpointTargetScope scope = BreakpointTargetScope.LoopbackOnly)
        {
            string url = scope == BreakpointTargetScope.AnyHttpOrigin ? OriginUrl : LoopbackUrl;
            var matcher = new HttpRequestMatcherSpec(
                url, "GET", HttpRequestMatchMode.Exact, HttpRequestMatchComparison.Native);
            OperationResult<BreakpointPlan> result = CaptureDeviceTestData.Complete(new CompileBreakpointPlanOperation()
                .ExecuteAsync(new(1, scope, new(matcher, stages)), OperationContext.None, CancellationToken.None));
            Assert.True(result.Succeeded);
            return result.Value;
        }

        internal static UpstreamGatewayConfiguration Gateway()
        {
            Assert.True(UpstreamGatewayConfiguration.TryCreate(
                "http://gateway.test:8080",
                GatewayAuthenticationKind.None,
                null,
                UpstreamGatewayConfiguration.DefaultConnectTimeoutSeconds,
                out UpstreamGatewayConfiguration gateway,
                out GatewayConfigurationFailure failure),
                failure.ToString());
            return gateway;
        }
    }
}
