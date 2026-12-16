// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using XMAT.Operations;
using XMAT.Operations.AutoResponder;
using XMAT.WebServiceCapture;

namespace XMAT.Cli
{
    internal static class CliAutoResponderCommand
    {
        private const string ValidateAction = "validate";
        private const string TestAction = "test";
        private const string ImportAction = "import-saz";
        private const string SazOption = "--saz";
        private const string TestUrlMessage =
            "--url takes an absolute HTTP or HTTPS URL without user information or a fragment.";
        private const string TestMethodMessage = "--method takes an HTTP method such as GET.";

        private static readonly IReadOnlySet<string> NoOptions = new HashSet<string>(StringComparer.Ordinal);
        private static readonly IReadOnlySet<string> ImportOptions = new HashSet<string>(StringComparer.Ordinal)
        {
            CliCommandLine.OutOption, CliCommandLine.IncludeSensitiveSwitch,
        };
        private static readonly IReadOnlySet<string> ImportSwitches = new HashSet<string>(StringComparer.Ordinal)
        {
            CliCommandLine.IncludeSensitiveSwitch,
        };
        private static readonly IReadOnlySet<string> TestOptions = new HashSet<string>(StringComparer.Ordinal)
        {
            CliCommandLine.UrlOption,
            CliCommandLine.MethodOption,
            SazOption,
        };

        internal static CliParseResult Parse(IReadOnlyList<string> args)
        {
            const string command = CliCommands.AutoResponder;
            if (args.Count == 2 && CliCommandLine.IsHelpSwitch(args[1]))
            {
                return CliParseResult.Success(new CliRequest(CliCommands.Help, Topic: command));
            }

            if (args.Count < 2)
            {
                return CliParseResult.UsageError(command, "cli.usage.missing-argument", "Choose validate, test or import-saz.");
            }

            string action = args[1] ?? string.Empty;
            if (action is not (ValidateAction or TestAction or ImportAction))
            {
                return CliParseResult.UsageError(
                    command,
                    "cli.usage.invalid-value",
                    "autoresponder takes validate, test or import-saz. Run xmat help autoresponder.");
            }

            var arguments = new CliArguments();
            CliParseResult error = arguments.Read(args.Skip(1).ToArray(), command,
                action switch { TestAction => TestOptions, ImportAction => ImportOptions, _ => NoOptions },
                switches: action == ImportAction ? ImportSwitches : null);
            if (error != null)
            {
                return error;
            }

            if (arguments.HelpRequested)
            {
                return CliParseResult.Success(new CliRequest(CliCommands.Help, Topic: command));
            }

            if (arguments.Positionals.Count != 1)
            {
                return CliParseResult.UsageError(
                    command,
                    "cli.usage.invalid-argument",
                    action == ImportAction ? "import-saz takes one SAZ file." : $"{command} {action} takes one RULES_FILE.");
            }

            if (action == ImportAction)
            {
                bool write = arguments.Options.TryGetValue(CliCommandLine.OutOption, out string output);
                bool sensitive = arguments.Options.ContainsKey(CliCommandLine.IncludeSensitiveSwitch);
                if (write != sensitive || (write && string.IsNullOrWhiteSpace(output)))
                    return CliParseResult.UsageError(command, "cli.usage.invalid-value",
                        "Preview without options. To save captured content, provide both --out FILE and --include-sensitive.");
                return CliParseResult.Success(new CliRequest(command,
                    AutoResponderImport: new(arguments.Positionals[0], output, sensitive)));
            }

            if (action == ValidateAction)
            {
                return CliParseResult.Success(new CliRequest(
                    command,
                    Input: arguments.Positionals[0],
                    AutoResponderRules: new AutoResponderRulesRequest(arguments.Positionals[0])));
            }

            if (arguments.Options.TryGetValue(SazOption, out string archive))
            {
                if (string.IsNullOrWhiteSpace(archive) || arguments.Options.ContainsKey(CliCommandLine.UrlOption) ||
                    arguments.Options.ContainsKey(CliCommandLine.MethodOption))
                    return CliParseResult.UsageError(command, "cli.usage.invalid-value",
                        "Use --saz FILE on its own, or --url URL with an optional --method.");
                return CliParseResult.Success(new CliRequest(command, Input: arguments.Positionals[0],
                    AutoResponderRules: new(arguments.Positionals[0], SazPath: archive)));
            }

            if (!arguments.Options.TryGetValue(CliCommandLine.UrlOption, out string urlText) ||
                urlText.Contains('#') ||
                !RequestReplayDraft.IsValidRequestFileUrl(urlText) ||
                !Uri.TryCreate(urlText, UriKind.Absolute, out Uri url))
            {
                return CliParseResult.UsageError(command, "cli.usage.invalid-value", TestUrlMessage);
            }

            string method = arguments.Options.TryGetValue(CliCommandLine.MethodOption, out string suppliedMethod)
                ? suppliedMethod
                : "GET";
            if (!AutoResponderRulesOperation.IsValidTestMethod(method))
            {
                return CliParseResult.UsageError(command, "cli.usage.invalid-value", TestMethodMessage);
            }

            return CliParseResult.Success(new CliRequest(
                command,
                Input: arguments.Positionals[0],
                AutoResponderRules: new AutoResponderRulesRequest(arguments.Positionals[0], url, method)));
        }

        internal static async Task<CliReport> RunAsync(
            CliRequest request,
            string runId,
            CancellationToken cancellationToken)
        {
            var report = new CliReport(CliCommands.AutoResponder, runId)
            {
                AutoResponder = CliAutoResponderReport.From(request),
            };
            if (request.AutoResponderImport != null)
            {
                var imported = await new AutoResponderSazImportOperation().ExecuteAsync(
                    request.AutoResponderImport, OperationContext.None, cancellationToken).ConfigureAwait(false);
                report.ApplyOutcome(imported, "autoresponder.import.failed", "AutoResponder import failed.");
                if (imported.Succeeded)
                {
                    report.AutoResponder.Result = new(imported.Value, null, null);
                    report.HumanLines.Add(request.AutoResponderImport.Output == null
                        ? $"Preview: {imported.Value} disabled rule(s); nothing written."
                        : $"Saved {imported.Value} disabled rule(s); nothing activated.");
                }
                return report;
            }
            OperationResult<AutoResponderRulesResult> result =
                await new AutoResponderRulesOperation().ExecuteAsync(
                    request.AutoResponderRules,
                    OperationContext.None,
                    cancellationToken).ConfigureAwait(false);
            report.ApplyOutcome(
                result,
                "autoresponder.rules.failed",
                "AutoResponder rule processing failed.");

            if (result.Succeeded)
            {
                report.AutoResponder.Result = result.Value;
                if (result.Value.Sessions != null)
                {
                    report.HumanLines.Add($"Tested {result.Value.Sessions.Count} archived request(s); nothing sent or activated.");
                }
                else if (report.AutoResponder.Operation == TestAction)
                {
                    if (result.Value.MatchedRuleIndex is int index)
                    {
                        report.HumanLines.Add(result.Value.Action switch
                        {
                            "drop" => $"Matched first rule ({index}); it would close without an HTTP response.",
                            "reset" => $"Matched first rule ({index}); it would reset the connection or request stream.",
                            _ => $"Matched first rule ({index}); it would return HTTP {result.Value.ResponseStatus}.",
                        });
                    }
                    else
                    {
                        report.HumanLines.Add(result.Value.Action == "local404"
                            ? "No rule matched; the policy would return a local HTTP 404."
                            : "No rule matched; the request would pass through.");
                    }
                }
                else
                {
                    report.HumanLines.Add($"Validated {result.Value.RuleCount} AutoResponder rule(s).");
                }
            }

            return report;
        }
    }
}
