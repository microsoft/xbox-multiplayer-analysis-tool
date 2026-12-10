// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using XMAT.AgentConnection;
using XMAT.Operations.Replay;

namespace XMAT.Cli
{
    internal static class CliReplayRoutesCommand
    {
        internal static async Task<CliReport> RunAsync(
            CliRequest request, string runId, CancellationToken cancellationToken)
        {
            var report = new CliReport(CliCommands.ReplayRoutes, runId)
            {
                ManagedReplayRoutes = Array.Empty<ManagedReplayRouteInfo>(),
            };
            try
            {
                var instances = new AgentInstanceDirectory(
                    Path.Combine(AppContext.BaseDirectory, "XboxMultiplayerAnalysisTool.exe"));
                report.ManagedReplayRoutes = await ManagedReplayRouteClient.ListAsync(
                    instances, request.ReplayRouteInstanceId, cancellationToken).ConfigureAwait(false);
                foreach (ManagedReplayRouteInfo route in report.ManagedReplayRoutes)
                {
                    report.HumanLines.Add(
                        $"capture {route.CaptureId:D} via {route.ProxyUrl} (desktop {route.InstanceId:D})");
                }
            }
            catch (ManagedReplayRouteException exception)
            {
                report.Fail(
                    CliExitCodes.Prerequisite,
                    exception.Code,
                    "xmat could not safely discover the active desktop replay routes.");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                report.Cancel();
            }
            catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
            {
                report.Fail(
                    CliExitCodes.Prerequisite,
                    "replay.route-discovery-failed",
                    "xmat could not safely discover the active desktop replay routes.");
            }

            return report;
        }
    }
}
