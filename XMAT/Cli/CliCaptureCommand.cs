// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using XMAT.Operations;
using XMAT.Operations.Captures;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Proxy;
using CaptureGatewayAuthentication = XMAT.SharedInterfaces.CaptureGatewayAuthentication;
using CaptureGatewayKind = XMAT.SharedInterfaces.CaptureGatewayKind;

namespace XMAT.Cli
{
    internal static class CliCaptureCommand
    {
        private const int MaximumProfileBytes = 256 * 1024;

        private static readonly HashSet<string> Options = new(StringComparer.Ordinal)
        {
            "--port", "--duration-seconds", "--out", "--listen", "--root-pfx", "--autoresponder", "--rules",
            "--shape", "--down-kbps", "--up-kbps", "--latency-ms", "--jitter-ms",
            "--body-timeout-seconds", "--shape-profile", "--break-request", "--break-mock-response",
            "--break-origin-response", "--breakpoints",
            "--upstream-proxy", "--upstream-credential", "--gateway-timeout-seconds",
        };

        private static readonly string[] Presets = { "off", "min", "avg", "exc", "broken", "disconnect" };
        private static readonly string[] CustomShapingOptions = { "--down-kbps", "--up-kbps", "--latency-ms", "--jitter-ms" };

        // Each usage error names the option at fault but never repeats its value.
        internal static CliParseResult Parse(IReadOnlyList<string> args)
        {
            const string command = CliCommands.Capture;
            var arguments = new CliArguments();
            CliParseResult error = arguments.Read(args, command, Options);
            if (error != null)
            {
                return error;
            }
            if (arguments.HelpRequested)
            {
                return CliParseResult.Success(new CliRequest(CliCommands.Help, Topic: command));
            }
            if (arguments.Positionals.Count != 0)
            {
                return CliParseResult.UsageError(command, "cli.usage.unexpected-argument", "capture takes no INPUT; use its options.");
            }
            foreach ((string required, string message) in new[]
            {
                ("--port", "capture needs --port N (1-65535)."),
                ("--duration-seconds", "capture needs --duration-seconds N (1-86400)."),
                ("--out", "capture needs --out FILE.xmatcap."),
            })
            {
                if (!arguments.Options.ContainsKey(required))
                {
                    return CliParseResult.UsageError(command, "cli.usage.missing-option", message);
                }
            }
            string output = arguments.Options["--out"];
            if (!string.Equals(Path.GetExtension(output), ".xmatcap", StringComparison.OrdinalIgnoreCase))
            {
                return Invalid("--out must name a .xmatcap file.");
            }
            if (!TryNumber(arguments, "--port", 1, 65535, 0, out int port))
            {
                return Invalid("--port takes a number from 1 to 65535.");
            }
            if (!TryNumber(arguments, "--duration-seconds", 1, 86400, 0, out int duration))
            {
                return Invalid("--duration-seconds takes a number from 1 to 86400.");
            }
            IPAddress address = IPAddress.Loopback;
            if (arguments.Options.TryGetValue("--listen", out string listen) && !IPAddress.TryParse(listen, out address))
            {
                return Invalid("--listen takes an IP address, such as 127.0.0.1 or 0.0.0.0.");
            }
            arguments.Options.TryGetValue("--root-pfx", out string root);
            if (arguments.Options.ContainsKey("--autoresponder") && arguments.Options.ContainsKey("--rules"))
                return Invalid("Choose just one of --autoresponder or --rules.");
            string autoResponderFile = arguments.Options.TryGetValue("--autoresponder", out string autoResponder)
                ? autoResponder
                : arguments.Options.GetValueOrDefault("--rules");
            arguments.Options.TryGetValue("--break-request", out string breakpointUrl);
            arguments.Options.TryGetValue("--break-mock-response", out string mockBreakpointUrl);
            arguments.Options.TryGetValue("--break-origin-response", out string originBreakpointUrl);
            arguments.Options.TryGetValue("--breakpoints", out string breakpointPlanPath);
            if ((breakpointUrl != null && mockBreakpointUrl != null) ||
                (originBreakpointUrl != null && (breakpointUrl ?? mockBreakpointUrl) != null))
                return Invalid("Choose just one of --break-request, --break-mock-response or --break-origin-response.");
            if (breakpointPlanPath != null &&
                (breakpointUrl != null || mockBreakpointUrl != null || originBreakpointUrl != null))
            {
                return Invalid("Choose --breakpoints or one Exact loopback URL option: --break-request, " +
                    "--break-mock-response or --break-origin-response.");
            }
            if (mockBreakpointUrl != null && autoResponderFile == null)
                return Invalid("--break-mock-response requires --autoresponder or --rules.");
            if ((breakpointUrl ?? mockBreakpointUrl ?? originBreakpointUrl ?? breakpointPlanPath) != null &&
                !IPAddress.IsLoopback(address))
            {
                string option =
                    breakpointPlanPath != null ? "--breakpoints" :
                    breakpointUrl != null ? "--break-request" :
                    mockBreakpointUrl != null ? "--break-mock-response" : "--break-origin-response";
                return Invalid($"{option} requires a loopback --listen address.");
            }
            arguments.Options.TryGetValue("--upstream-proxy", out string upstreamProxy);
            arguments.Options.TryGetValue("--upstream-credential", out string credentialText);
            if (credentialText != null && upstreamProxy == null)
            {
                return Invalid("--upstream-credential requires --upstream-proxy.");
            }
            if (upstreamProxy == null && arguments.Options.ContainsKey("--gateway-timeout-seconds"))
            {
                return Invalid("--gateway-timeout-seconds requires --upstream-proxy.");
            }
            if (!TryNumber(
                    arguments,
                    "--gateway-timeout-seconds",
                    UpstreamGatewayConfiguration.MinimumConnectTimeoutSeconds,
                    UpstreamGatewayConfiguration.MaximumConnectTimeoutSeconds,
                    UpstreamGatewayConfiguration.DefaultConnectTimeoutSeconds,
                    out int gatewayTimeout))
            {
                return Invalid("--gateway-timeout-seconds takes a number from 1 to 60.");
            }
            Guid? credentialId = null;
            if (credentialText != null)
            {
                if (!Guid.TryParse(credentialText, out Guid parsedCredential) || parsedCredential == Guid.Empty)
                {
                    return Invalid("--upstream-credential takes a credential reference id.");
                }
                credentialId = parsedCredential;
            }
            CaptureGatewayConfiguration gateway = CaptureGatewayConfiguration.Direct;
            if (upstreamProxy != null)
            {
                if (!UpstreamGatewayConfiguration.TryCreate(
                        upstreamProxy,
                        credentialId.HasValue ? GatewayAuthenticationKind.Basic : GatewayAuthenticationKind.None,
                        credentialId,
                        gatewayTimeout,
                        out UpstreamGatewayConfiguration upstream,
                        out _))
                {
                    return Invalid(
                        "--upstream-proxy needs an explicit http:// or https:// host and port, with no credentials, path, query or fragment; Basic credentials require HTTPS.");
                }
                if (breakpointUrl != null || mockBreakpointUrl != null || originBreakpointUrl != null)
                {
                    return Invalid(
                        "--break-request, --break-mock-response and --break-origin-response use Exact loopback URL " +
                        "and cannot arm through an upstream gateway. Use --breakpoints with anyHttpOrigin.");
                }
                gateway = upstream;
            }
            arguments.Options.TryGetValue("--shape-profile", out string file);
            if (file != null &&
                (arguments.Options.ContainsKey("--shape") || arguments.Options.ContainsKey("--body-timeout-seconds") ||
                 CustomShapingOptions.Any(arguments.Options.ContainsKey)))
            {
                return Invalid("--shape-profile cannot be combined with --shape, --down-kbps, --up-kbps, " +
                    "--latency-ms, --jitter-ms or --body-timeout-seconds.");
            }

            NetworkShapingPlan plan = null;
            if (file == null)
            {
                error = ReadShapingPlan(arguments, out plan);
                if (error != null)
                {
                    return error;
                }
            }
            return CliParseResult.Success(new CliRequest(
                command,
                Output: output,
                Capture: new(port, duration, output, plan, root, address, autoResponderFile, gateway),
                ShapingProfilePath: file, BreakpointUrl: breakpointUrl ?? mockBreakpointUrl ?? originBreakpointUrl,
                BreakpointStage: originBreakpointUrl != null ? BreakpointStage.OriginResponse :
                    mockBreakpointUrl != null ? BreakpointStage.MockResponse : BreakpointStage.Request,
                BreakpointPlanPath: breakpointPlanPath));
        }

        private static CliParseResult ReadShapingPlan(CliArguments arguments, out NetworkShapingPlan plan)
        {
            plan = null;
            bool custom = CustomShapingOptions.Any(arguments.Options.ContainsKey);
            NetworkShapingProfile profile = new(custom ? NetworkShapingMode.Shape : NetworkShapingMode.Off);
            if (arguments.Options.TryGetValue("--shape", out string preset))
            {
                if (!Presets.Contains(preset, StringComparer.Ordinal))
                {
                    return Invalid("--shape takes off, min, avg, exc, broken or disconnect.");
                }
                profile = NetworkShapingProfile.Preset(preset);
            }
            if (custom && profile.Mode != NetworkShapingMode.Shape)
            {
                return Invalid("--down-kbps, --up-kbps, --latency-ms and --jitter-ms need --shape min, avg or exc, or no --shape.");
            }
            if (!TryNumber(arguments, "--down-kbps", 0, 1_000_000, profile.DownKbps, out int down) ||
                !TryNumber(arguments, "--up-kbps", 0, 1_000_000, profile.UpKbps, out int up))
            {
                return Invalid("--down-kbps and --up-kbps take a number from 0 (unlimited) to 1000000.");
            }
            if (!TryNumber(arguments, "--latency-ms", 0, 10_000, profile.LatencyMs, out int latency))
            {
                return Invalid("--latency-ms takes a number from 0 to 10000.");
            }
            if (!TryNumber(arguments, "--jitter-ms", 0, latency, profile.JitterMs, out int jitter))
            {
                return Invalid("--jitter-ms takes a number from 0 to the added round-trip latency.");
            }
            if (!TryNumber(arguments, "--body-timeout-seconds", 1, 1800, 120, out int bodyTimeout))
            {
                return Invalid("--body-timeout-seconds takes a number from 1 to 1800.");
            }
            plan = new NetworkShapingPlan(
                1, profile with { DownKbps = down, UpKbps = up, LatencyMs = latency, JitterMs = jitter },
                BodyTimeoutSeconds: bodyTimeout);
            plan.Validate();
            return null;
        }

        private static bool TryNumber(CliArguments arguments, string name, int minimum, int maximum, int fallback, out int value)
        {
            value = fallback;
            return !arguments.Options.TryGetValue(name, out string text) ||
                (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) &&
                 value >= minimum && value <= maximum);
        }

        private static CliParseResult Invalid(string message) =>
            CliParseResult.UsageError(CliCommands.Capture, "cli.usage.invalid-value", message);

        // Mirrors analyze's --out checks, so output mistakes fail before a listener or profile is opened.
        private static CliFailure CheckOutput(string output)
        {
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(output);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or SecurityException)
            {
                return new CliFailure(CliExitCodes.Usage, "cli.usage.invalid-value", "--out is not a valid file path.");
            }
            if (Path.Exists(fullPath))
            {
                return new CliFailure(
                    CliExitCodes.Conflict, "cli.output.exists", "The --out file already exists; xmat never overwrites output.");
            }
            string parent = Path.GetDirectoryName(fullPath);
            return string.IsNullOrEmpty(parent) || !Directory.Exists(parent)
                ? new CliFailure(
                    CliExitCodes.Usage, "cli.output.parent-missing", "The folder that should contain the --out file does not exist.")
                : null;
        }

        private static async Task<(CliFailure Failure, NetworkShapingPlan Plan)> ReadProfileAsync(
            string path, CancellationToken cancellationToken)
        {
            byte[] bytes;
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length > MaximumProfileBytes)
                {
                    return (Profile("The --shape-profile file exceeds 256 KiB."), null);
                }
                bytes = new byte[(int)stream.Length];
                await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (
                ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or SecurityException)
            {
                return (new CliFailure(
                    CliExitCodes.InvalidInput, "capture.profile.unreadable", "The --shape-profile file could not be read."), null);
            }
            try
            {
                return (null, NetworkShapingPlan.Parse(Encoding.UTF8.GetString(bytes)));
            }
            catch (JsonException)
            {
                return (Profile(
                    "The --shape-profile file is not valid shaping profile JSON; check its syntax and property names."), null);
            }
            catch (ArgumentException)
            {
                return (Profile(
                    "The --shape-profile values are invalid; check the version, value ranges and schedule order."), null);
            }

            static CliFailure Profile(string message) =>
                new(CliExitCodes.InvalidInput, "capture.profile.invalid", message);
        }

        internal static async Task<CliReport> RunAsync(
            CliRequest request, string runId, CliConsole console, CancellationToken cancellationToken)
        {
            var report = new CliReport(CliCommands.Capture, runId);
            CaptureProxyRequest capture = request.Capture;
            report.CaptureGateway = capture.GatewayConfiguration switch
            {
                UpstreamGatewayConfiguration upstream => new(
                    CaptureGatewayKind.Upstream,
                    upstream.Endpoint.Display,
                    upstream.Authentication == GatewayAuthenticationKind.Basic
                        ? CaptureGatewayAuthentication.Basic
                        : CaptureGatewayAuthentication.None,
                    upstream.CredentialId,
                    upstream.ConnectTimeoutSeconds),
                _ => new(CaptureGatewayKind.Direct),
            };
            CliFailure failure = CheckOutput(capture.OutputPath);
            if (failure == null && request.ShapingProfilePath != null)
            {
                NetworkShapingPlan plan;
                try
                {
                    (failure, plan) = await ReadProfileAsync(
                        request.ShapingProfilePath, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    report.Cancel();
                    return report;
                }
                capture = capture with { Shaping = plan };
            }
            if (failure == null && capture.Shaping.Schedule?.Any(change => change.AfterSeconds >= capture.DurationSeconds) == true)
            {
                failure = new CliFailure(
                    CliExitCodes.InvalidInput, "capture.profile.invalid",
                    "Scheduled shaping changes in --shape-profile must occur before --duration-seconds ends.");
            }
            if (failure != null)
            {
                report.Fail(failure.ExitCode, failure.Code, failure.Message);
                return report;
            }
            bool usesBreakpoints = request.BreakpointUrl != null || request.BreakpointPlanPath != null;
            string breakpointOption = request.BreakpointPlanPath != null
                ? "--breakpoints"
                : request.BreakpointStage switch
                {
                    BreakpointStage.Request => "--break-request",
                    BreakpointStage.MockResponse => "--break-mock-response",
                    BreakpointStage.OriginResponse => "--break-origin-response",
                    _ => throw new ArgumentOutOfRangeException(nameof(request)),
                };
            if (usesBreakpoints && console.ReadOperatorCommand == null)
            {
                report.Fail(CliExitCodes.Usage, "capture.breakpoint.terminal-required",
                    $"{breakpointOption} requires a local interactive terminal for both input and standard error.");
                return report;
            }
            BreakpointPlan breakpointPlan = null;
            if (request.BreakpointPlanPath != null)
            {
                OperationResult<BreakpointPlan> loaded;
                try
                {
                    loaded = await Task.Run(
                        () => BreakpointPlanFileReader.Read(request.BreakpointPlanPath, cancellationToken),
                        cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    report.Cancel();
                    return report;
                }
                if (!loaded.Succeeded)
                {
                    report.ApplyOutcome(
                        loaded,
                        "capture.breakpoint.plan.invalid",
                        "The Match rule could not be loaded.");
                    return report;
                }
                breakpointPlan = loaded.Value;
                if (capture.GatewayConfiguration is UpstreamGatewayConfiguration &&
                    breakpointPlan.Scope != BreakpointTargetScope.AnyHttpOrigin)
                {
                    report.Fail(
                        CliExitCodes.InvalidInput,
                        CompileBreakpointPlanOperation.InvalidCode,
                        "An upstream gateway requires a Match rule that explicitly allows any HTTP origin.");
                    return report;
                }
            }
            OperationResult<CaptureProxyResult> result;
            if (!usesBreakpoints)
            {
                var context = new OperationContext(progress: new ReadyProgress(console.Error));
                result = await new CaptureProxyOperation().ExecuteAsync(capture, context, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                BreakpointTarget breakpoint = null;
                if (request.BreakpointUrl != null &&
                    !BreakpointTarget.TryCreate(request.BreakpointUrl, request.BreakpointStage, out breakpoint))
                {
                    report.Fail(CliExitCodes.Usage, "cli.usage.invalid-value",
                        $"{breakpointOption} requires an exact HTTP(S) loopback IP URL without credentials, " +
                        "query or fragment.");
                    return report;
                }
                var queue = breakpointPlan != null
                    ? new BreakpointCoordinator(breakpointPlan)
                    : new BreakpointCoordinator(breakpoint);
                await using (queue)
                using (var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    await using var target = new BreakpointOperator(queue, Guid.NewGuid());
                    var captureOperation = new CaptureProxyOperation(queue, target);
                    var breakpointSummary = new CliBreakpointSummary(target);
                    var context = new OperationContext(progress: new ReadyProgress(console.Error, lifetime));
                    Task terminal = CliBreakpointOperator.RunAsync(
                        target,
                        console,
                        lifetime,
                        breakpointSummary,
                        () => captureOperation.EditTarget);
                    try
                    {
                        result = await captureOperation
                            .ExecuteAsync(capture, context, lifetime.Token)
                            .ConfigureAwait(false);
                    }
                    finally
                    {
                        await lifetime.CancelAsync().ConfigureAwait(false);
                        await terminal.ConfigureAwait(false);
                    }
                    report.Breakpoints = breakpointSummary.Snapshot();
                }
            }
            report.Capture = result.Value;
            report.ApplyOutcome(result, "capture.failed", "Capture did not complete.");
            report.CleanupState = result.Outcome == OperationOutcome.CleanupFailed
                ? CliCleanupStates.Failed : CliCleanupStates.Completed;
            if (result.Succeeded)
            {
                report.HumanLines.Add($"xmat: captured {result.Value.Records} session(s) to the requested file.");
            }
            return report;
        }

        private sealed class ReadyProgress(TextWriter error, CancellationTokenSource requiredTerminal = null) : IProgress<OperationProgress>
        {
            public void Report(OperationProgress progress)
            {
                if (progress.Phase == "capture.listening")
                {
                    try
                    {
                        error.WriteLine("xmat: explicit proxy listening; capture ends at the requested duration.");
                        error.Flush();
                    }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException ||
                        requiredTerminal != null && ex is InvalidOperationException)
                    {
                        requiredTerminal?.Cancel();
                    }
                }
            }
        }
    }
}
