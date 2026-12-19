// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using XMAT.AgentAccess;
using XMAT.Operations.Capabilities;

namespace XMAT.Cli
{
    internal sealed record CliCommandHelp(
        string Name,
        string Status,
        IReadOnlyList<string> Usage,
        IReadOnlyList<string> Capabilities)
    {
        internal const string SupportedStatus = "supported";
    }

    // xmat help [COMMAND] and --help, generated from the capability registry. The text goes to standard error and the
    // same information to the JSON document on standard output.
    internal static class CliHelp
    {
        internal static CliReport Create(string runId, string topic)
        {
            var report = new CliReport(CliCommands.Help, runId);
            report.SetExitCode(CliExitCodes.Success);
            if (topic == null)
            {
                report.Commands = CliCatalog.Commands().Select(Describe).ToList();
                report.HumanLines.AddRange(Overview(report.Commands));
            }
            else
            {
                CliCommandHelp command = Describe(topic);
                report.Commands = new[] { command };
                report.HumanLines.AddRange(Details(command));
                if (topic == CliCommands.Agent)
                {
                    report.Agent = AgentJson.Encode(new
                    {
                        guide = Path.Combine(AppContext.BaseDirectory, "AGENTS.md"),
                        supportedModes = new[] { "headless", "desktop" },
                        autoLaunchDefault = "headless",
                        disclosure = CliAgentCommand.Disclosure
                    });
                    report.HumanLines.Add("Point the agent to <install-folder>\\AGENTS.md; agents do not automatically scan installed applications.");
                    report.HumanLines.Add("Run doctor --for agent to check installed files. setup requires explicit --accept; connect/start never enables access.");
                    report.HumanLines.Add("Setup options: --enable true|false --data redacted|complete --actions inspect|full --backups true|false --accept.");
                    report.HumanLines.Add("Config: --client copilot|claude|codex|gemini --launch headless|desktop|none [--instance ID].");
                    report.HumanLines.Add("Stop: --instance ID --accept [--save-capture ABS.xmatcap --overwrite | --discard-data] [--discard-sql] [--discard-scripts] [--disable-xbox-proxies].");
                }
            }

            return report;
        }

        // The command's own command lines only: a capability that several commands provide lists each under its command.
        internal static CliCommandHelp Describe(string command)
        {
            IReadOnlyList<Capability> capabilities = CliCatalog.CapabilitiesOf(command);
            return new CliCommandHelp(
                command,
                CliCommandHelp.SupportedStatus,
                capabilities
                    .SelectMany(capability => capability.CliRoutes)
                    .Where(route => CliCatalog.CommandOf(route) == command)
                    .Distinct(StringComparer.Ordinal)
                    .ToList(),
                capabilities.Select(capability => capability.Id).ToList());
        }

        private static IEnumerable<string> Overview(IReadOnlyList<CliCommandHelp> commands)
        {
            yield return $"xmat {CliReport.ToolVersion}: Xbox Multiplayer Analysis Tool command line.";
            yield return string.Empty;
            yield return "Usage:";
            foreach (string usage in commands.SelectMany(command => command.Usage))
            {
                yield return "  xmat " + usage;
            }

            yield return "  xmat help [COMMAND]";
            yield return "  xmat --version";
            yield return string.Empty;
            yield return "Standard output carries one JSON document (schema xmat-cli/1); diagnostics go to standard error.";
            yield return "Exit codes: 0 success, 2 usage error, 3 invalid input, 4 missing prerequisite, 5 conflict, 6 failed,";
            yield return "7 cleanup failed, 10 findings found (--fail-on findings), 11 responses differ (--verify),";
            yield return "12 requests without a response, 70 internal error, 130 cancelled.";
        }

        private static IEnumerable<string> Details(CliCommandHelp command)
        {
            string titles = string.Join("; ", CliCatalog.CapabilitiesOf(command.Name).Select(item => item.Title));
            yield return $"xmat {command.Name}: {titles}.";
            yield return string.Empty;
            yield return "Usage:";
            foreach (string usage in command.Usage)
            {
                yield return "  xmat " + usage;
            }

            if (command.Name == CliCommands.Analyze)
            {
                yield return string.Empty;
                yield return "Process filters choose the sessions to analyze; the input is never changed:";
                yield return "  --process NAME_OR_PID          analyze only the sessions of these processes";
                yield return "  --exclude-process NAME_OR_PID  never analyze the sessions of these processes; wins over --process";
                yield return "Both are repeatable (at most 64 of each, 260 characters each). A name is an image name such as";
                yield return "game*.exe: case-insensitive, * and ? are wildcards and .exe is optional. A number is a process id.";
                yield return "Sessions without process information (older captures, Fiddler archives without x-ProcessInfo,";
                yield return "Xbox or other remote devices) never match --process; the JSON counts them as unknown.";
            }
            else if (command.Name == CliCommands.Capture)
            {
                yield return string.Empty;
                yield return "Runs a foreground explicit proxy and publishes a new private .xmatcap file when its duration ends.";
                yield return "The port is required; --listen defaults to 127.0.0.1. Configure the client proxy separately.";
                yield return "No system proxy, trust-store, firewall or console settings are changed. TLS is opaque unless";
                yield return "--root-pfx supplies a private, passwordless RSA or ECDSA CA PFX trusted by the client. Protect that private key.";
                yield return "Rates are shared across this listener's connections; latency/jitter are added RTT in milliseconds.";
                yield return "Ranges: rates 0-1000000 kbps (0 = unlimited), latency 0-10000 ms, jitter 0 to the latency.";
                yield return "A version-1 JSON --shape-profile can schedule live changes. Do not mix it with shaping flags.";
                yield return "--autoresponder RULES_FILE (or --rules RULES_FILE) loads validated first-match mock rules before the listener starts.";
                yield return "--break-request URL uses one Exact loopback URL and pauses requests after mock rules.";
                yield return "It requires a local terminal and loopback listener.";
                yield return "Type resume ID, abort ID, resume-all or abort-all.";
                yield return "EOF cancels capture without publishing.";
                yield return "Only request numbers, stages and body sizes are shown.";
                yield return "Each pause expires after 30 seconds.";
                yield return "Alternatively, --break-mock-response URL pauses only replies produced by --autoresponder, before";
                yield return "writing to the client. Resume sends the unchanged mock; a passthrough request is not paused.";
                yield return "--break-origin-response URL holds a buffered Forwarded response after response policy.";
                yield return "The request was already sent: abort replaces only the reply. Streams are not paused.";
                yield return "--breakpoints FILE loads a version-1 Match rule with request and response stages,";
                yield return "optional final response statuses, and loopback-only or explicit any-HTTP-origin scope.";
                yield return "It is mutually exclusive with Exact loopback URL --break-* options.";
                yield return "Snapshot resume-all and abort-all commands exclude later pauses.";
                yield return "Only intercepted traffic is matched; HTTPS inspection still requires the explicit trusted --root-pfx.";
                yield return "Duration is 1-86400 seconds. The 120-second upload deadline can be explicitly set to 1-1800.";
                yield return "Ctrl+C cancels and publishes nothing, like analyze/export; normal duration expiry saves the capture.";
                yield return "Recording is bounded to 100000 sessions and 512 MiB of projected data; a limit failure publishes nothing.";
                yield return "--upstream-proxy URL routes HTTP, intercepted HTTPS, WS/WSS and opaque CONNECT through that";
                yield return "explicit HTTP(S) gateway. There is no Direct fallback and HTTP/3 is disabled. A credential";
                yield return "reference from gateway credentials add can be selected with --upstream-credential.";
            }
            else if (command.Name == CliCommands.Gateway)
            {
                yield return string.Empty;
                yield return "Gets or changes one stopped desktop/headless capture through authenticated local Agent Access.";
                yield return "Set requires the capture's exact revision and --accept. It never enables policy, launches a host,";
                yield return "starts or stops a capture, changes machine/device proxy settings, or falls back to Direct.";
                yield return "Credential add reads the user name and a non-echoing password locally, or two bounded";
                yield return "strict UTF-8 standard-input lines (with one optional leading BOM) using --credential-stdin.";
                yield return "JSON and human output contain metadata only.";
            }
            else if (command.Name == CliCommands.Export)
            {
                yield return string.Empty;
                yield return "Writes selected sessions to a new FILE; it never replaces a file or changes INPUT.";
                yield return "The format follows .xmatcap, .saz or .har; sanitized formats must be asked for.";
                yield return "--process, --host, --status and --method select as in the capture list;";
                yield return "each is repeatable and exclusions win.";
                yield return "An empty --status=, --method= or (with --host-mode exact) --host= selects sessions without one.";
                yield return "--match-none selects nothing, so the JSON shows the counts without writing FILE.";
                yield return "--allow-lossy-har-timings permits marked zero phase placeholders only for HAR output.";
                yield return "Only your Windows account can open FILE; where that cannot be ensured, nothing is written (exit 6).";
            }
            else if (command.Name == CliCommands.AutoResponder)
            {
                yield return string.Empty;
                yield return "These offline commands do not enable rules, start a listener, or send network requests.";
                yield return "import-saz previews a local archive without writing. --out FILE --include-sensitive saves disabled rules in a new private file.";
                yield return "import converts FARX to native JSON; export converts native JSON to FARX. Without --out they only preview counts and reasons.";
                yield return "Publishing converted rule content requires both --out FILE and --include-sensitive and never replaces an existing file.";
                yield return "--rules RULES_FILE aliases the positional rules file for validate, test and export; giving both is an error.";
                yield return "The test reports only whether the first rule matched and its response status; it never echoes the URL or rule contents.";
                yield return "test RULES_FILE --saz INPUT.saz reports one match result per archived HTTP request, in frame order.";
            }
        }
    }
}
