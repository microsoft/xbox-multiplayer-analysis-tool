// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text.Json;
using XMAT.Operations;
using XMAT.Operations.Analysis;
using XMAT.Operations.CaptureFiles;
using XMAT.Operations.Capabilities;
using XMAT.Operations.Captures;
using XMAT.Operations.Export;
using XMAT.Operations.Processes;
using XMAT.Operations.Replay;
using XMAT.Operations.AutoResponder;
using CaptureAnalysisInterpretation = XMAT.SharedInterfaces.CaptureAnalysisInterpretation;
using CaptureGatewaySettings = XMAT.SharedInterfaces.CaptureGatewaySettings;

namespace XMAT.Cli
{
    internal static class CliCleanupStates
    {
        // The run created nothing that needed cleaning up.
        internal const string NotNeeded = "notNeeded";

        // The staging folder was published as --out or removed.
        internal const string Completed = "completed";

        // The staging folder could not be removed (exit code 7).
        internal const string Failed = "failed";
    }

    internal sealed record CliArtifact(string Kind, string Path);

    internal sealed record CliFailure(int ExitCode, string Code, string Message);

    internal sealed record CliCheck(string Id, bool Passed, string Code = null);

    internal sealed record CliBreakpointPhaseReport(string Stage, int Paused, int Resumed, int Aborted);

    internal sealed record CliBreakpointReport(
        string Scope,
        IReadOnlyList<CliBreakpointPhaseReport> Phases,
        int Skipped,
        int RefusedEdits = 0);

    // The storedText that a replay, save-request or curl summary reports for an input without stored text to classify: a
    // request file or a --url request (Q).
    internal static class CliStoredText
    {
        internal static StoredTextSummary NotApplicable { get; } = new("notApplicable", "notNeeded");
    }

    // The allow-listed results of an analysis, copied from AnalysisSummary; never AnalysisResult.Legacy.
    internal sealed class CliAnalysisReport
    {
        internal string InputKind { get; set; }

        internal string InputSha256 { get; set; }

        // The effective limits of the run, once its command line was valid.
        internal CliLimits Limits { get; set; }

        internal StoredTextSummary StoredText { get; set; }

        internal IReadOnlyList<DeviceSummary> Devices { get; set; } = Array.Empty<DeviceSummary>();

        internal int TotalCalls { get; set; }

        internal int TotalFindings { get; set; }
        internal NetworkShapingMetadata Shaping { get; set; }
        internal CaptureAnalysisInterpretation Interpretation { get; set; }

        // The validated process selectors of a run whose command line was valid; null otherwise, and then the JSON has no
        // processFilter. ProcessScope holds the counts once session selection completed.
        internal ProcessFilterSpec ProcessFilter { get; set; }

        internal ProcessFilterScope ProcessScope { get; set; }
    }

    // The allow-listed facts of an export: its validated command line and the operation's result. Never a path or a
    // captured value; the JSON writes counts for host, status and method values.
    internal sealed class CliExportReport
    {
        internal CaptureExportFormat? Format { get; set; }

        internal CliLimits Limits { get; set; }

        internal string DeviceId { get; set; }

        internal CaptureSelectionSpec Selection { get; set; }

        internal HarTimingPolicy HarTimingPolicy { get; set; }

        internal ExportCaptureResult Result { get; set; }

        // The block of a run whose command line was valid, before the operation runs.
        internal static CliExportReport From(CliRequest request) => new()
        {
            Format = request.Format,
            Limits = request.Limits ?? CliLimits.Default,
            DeviceId = request.DeviceId,
            Selection = request.Selection,
            HarTimingPolicy = request.HarTimingPolicy,
        };
    }

    internal sealed class CliMarkCaptureTextReport
    {
        internal CaptureTextInterpretation Interpretation { get; set; }

        internal int MaxInputMib { get; set; }

        internal string InputKind { get; set; }

        internal string InputSha256 { get; set; }

        internal string OutputSha256 { get; set; }

        internal MarkCaptureTextCounts Counts { get; set; }
    }

    // Data-free allow-listed summary of offline AutoResponder validation/testing.
    internal sealed class CliAutoResponderReport
    {
        internal static CliAutoResponderReport From(CliRequest request) =>
            new() { Operation = request.AutoResponderImport != null
                ? (request.AutoResponderImport.Output == null ? "preview-saz" : "import-saz")
                : request.AutoResponderFarx != null
                ? (request.AutoResponderFarx.Output == null ? "preview-" : string.Empty) +
                  (request.AutoResponderFarx.Direction == AutoResponderFarxDirection.Import ? "import-farx" : "export-farx")
                : request.AutoResponderRules.SazPath != null ? "test-saz"
                : request.AutoResponderRules.TestUrl != null ? "test" : "validate" };

        internal string Operation { get; private init; }

        internal AutoResponderRulesResult Result { get; set; }

        internal AutoResponderFarxSummary Farx { get; set; }
    }

    internal sealed class CliDoctorReport
    {
        internal CliDoctorReport(string target)
        {
            Target = target;
        }

        internal string Target { get; }

        internal List<CliCheck> Checks { get; } = new();

        internal IReadOnlyList<Capability> Capabilities { get; set; } = Array.Empty<Capability>();

        internal string Framework { get; set; }

        internal string Architecture { get; set; }
    }

    // The allow-listed results of a replay or compose run: numbers, ordinal ids, outcomes and codes from
    // ReplayItemResult, and the run's options without the URL, method, headers or body file it was given.
    internal sealed class CliReplayReport
    {
        internal CliReplayReport(CliReplay options, CliLimits limits)
        {
            Options = options ?? CliReplay.Default;
            Limits = limits;
            HttpVersion = CliReplayCommand.RequestedHttpVersion(Options, file: null);
        }

        internal CliReplay Options { get; }

        // The input limits of a replay run; null for compose.
        internal CliLimits Limits { get; }

        internal string InputKind { get; set; }

        internal string InputSha256 { get; set; }

        // The HTTP version that the run asks for (CliReplayCommand.RequestedHttpVersion): the options', and, once a request
        // file was read, the file's unless --http-version says otherwise.
        internal ReplayHttpVersion HttpVersion { get; set; }

        internal ManagedReplayRouteInfo ManagedProxyRoute { get; set; }

        // How a replay run used its capture's stored text (ReplayResult.StoredText), once it sent; null for compose.
        internal StoredTextSummary StoredText { get; set; }

        internal IReadOnlyList<ReplayItemResult> Items { get; set; } = Array.Empty<ReplayItemResult>();

        // With --verify-diff, the state of each send's verification detail by send id, for each diff.json written. Only the
        // state: the details themselves are in the files.
        internal Dictionary<int, VerifyDiffState> Details { get; } = new();
    }

    // The allow-listed results of save-request: the source's kind and hash, its limits for a capture, and for each saved
    // request its ordinal id, where it came from, its profile, what its file leaves out and how many recognized secret names
    // and body bytes it keeps. Never a name, value, URL or body.
    internal sealed class CliSaveRequestReport
    {
        internal CliSaveRequestReport(CliReplay options, CliLimits limits)
        {
            Options = options ?? CliReplay.Default;
            Limits = limits;
        }

        internal CliReplay Options { get; }

        // The input limits when the source is a capture file; null otherwise.
        internal CliLimits Limits { get; }

        internal string InputKind { get; set; }

        internal string InputSha256 { get; set; }

        // How the run used its source's stored text, once the requests were prepared (ReplayExport.StoredText, or
        // CliStoredText.NotApplicable for a request file or a --url request).
        internal StoredTextSummary StoredText { get; set; }

        internal List<CliSavedRequest> Requests { get; } = new();
    }

    internal sealed record CliSavedRequest(
        int Id,
        string DeviceId,
        long? RequestNumber,
        string Profile,
        IReadOnlyList<string> Omitted,
        RequestFileRecognized Recognized);

    // The allow-listed results of curl: the source's kind and hash, its limits for a capture, and for each script its
    // ordinal id, where its request came from, the size of its body, the HTTP version that it asks for, whether it needs a
    // curl.exe with Unicode, and how many recognized secret names it holds. Never a name, value, URL or body.
    internal sealed class CliCurlReport
    {
        internal CliCurlReport(CliReplay options, CliLimits limits)
        {
            Options = options ?? CliReplay.Default;
            Limits = limits;
        }

        internal CliReplay Options { get; }

        // The input limits when the source is a capture file; null otherwise.
        internal CliLimits Limits { get; }

        internal string InputKind { get; set; }

        internal string InputSha256 { get; set; }

        // How the run used its source's stored text, once the requests were prepared (ReplayExport.StoredText, or
        // CliStoredText.NotApplicable for a request file or a --url request).
        internal StoredTextSummary StoredText { get; set; }

        internal List<CliCurlScript> Scripts { get; } = new();
    }

    internal sealed record CliCurlScript(
        int Id,
        string DeviceId,
        long? RequestNumber,
        long BodyBytes,
        ReplayHttpVersion HttpVersion,
        bool UnicodeCurl,
        RequestFileRecognized Recognized);

    // Everything one xmat run reports: the JSON document on standard output (CliJson) and the text on standard error.
    internal sealed class CliReport
    {
        internal const string Schema = "xmat-cli/1";

        internal CliReport(string command, string runId)
        {
            Command = command;
            RunId = runId;
        }

        // The version of xmat: the version of the XMAT assembly that holds the command line.
        internal static string ToolVersion { get; } = typeof(CliReport).Assembly.GetName().Version?.ToString() ?? "0.0.0.0";

        internal string Command { get; }

        internal string RunId { get; }

        // Changed only through SetExitCode and Fail, which never replace exit code 7.
        internal int ExitCode { get; private set; }

        internal string Status => CliExitCodes.Status(ExitCode);

        internal string CleanupState { get; set; } = CliCleanupStates.NotNeeded;

        internal List<CliArtifact> Artifacts { get; } = new();

        internal List<OperationDiagnostic> Warnings { get; } = new();

        internal List<OperationDiagnostic> Errors { get; } = new();

        // Lines for people on standard error. Never captured data, exception messages or paths.
        internal List<string> HumanLines { get; } = new();

        internal CliAnalysisReport Analysis { get; set; }

        internal CliExportReport Export { get; set; }
        internal CaptureProxyResult Capture { get; set; }
        internal CaptureGatewaySettings CaptureGateway { get; set; }
        internal CliBreakpointReport Breakpoints { get; set; }

        internal CliReplayReport Replay { get; set; }

        internal IReadOnlyList<ManagedReplayRouteInfo> ManagedReplayRoutes { get; set; }

        internal CliSaveRequestReport SaveRequest { get; set; }

        internal CliCurlReport Curl { get; set; }

        internal CliCodeReport Code { get; set; }

        internal CliDoctorReport Doctor { get; set; }

        internal CliMarkCaptureTextReport MarkCaptureText { get; set; }

        internal CliAutoResponderReport AutoResponder { get; set; }

        internal IReadOnlyList<CliCommandHelp> Commands { get; set; }

        internal string Version { get; set; }
        internal JsonElement? Agent { get; set; }
        internal JsonElement? Gateway { get; set; }

        // Records an error and its exit code. A cleanup failure (exit code 7) wins over every other outcome, so a later
        // failure or cancellation never replaces it.
        internal void Fail(int exitCode, string code, string message)
        {
            SetExitCode(exitCode);
            Errors.Add(new OperationDiagnostic(code, OperationDiagnosticSeverity.Error, message));
        }

        // Cancellation before the results were published (exit code 130, unless cleanup failed).
        internal void Cancel() =>
            Fail(CliExitCodes.Cancelled, "cli.cancelled", "The run was cancelled before its results were published; nothing was published.");

        internal void SetExitCode(int exitCode)
        {
            if (ExitCode != CliExitCodes.CleanupFailed)
            {
                ExitCode = exitCode;
            }
        }

        // Reports an operation's diagnostics in their order: warnings as warnings; errors, and on failure every other
        // diagnostic, as errors. Maps the outcome to the exit code and, when a failure gave no error, adds the command's
        // own fallback error.
        internal void ApplyOutcome<T>(OperationResult<T> result, string fallbackCode, string fallbackMessage)
        {
            bool failed = !result.Succeeded;
            foreach (OperationDiagnostic diagnostic in result.Diagnostics)
            {
                if (diagnostic.Severity == OperationDiagnosticSeverity.Warning)
                {
                    Warnings.Add(diagnostic);
                }
                else if (diagnostic.Severity == OperationDiagnosticSeverity.Error || failed)
                {
                    Errors.Add(diagnostic);
                }
            }

            SetExitCode(CliExitCodes.FromOutcome(result.Outcome));
            if (failed && Errors.Count == 0)
            {
                Errors.Add(new OperationDiagnostic(fallbackCode, OperationDiagnosticSeverity.Error, fallbackMessage));
            }
        }

        internal static CliReport ForParseError(string runId, CliParseResult parsed)
        {
            var report = new CliReport(parsed.Command, runId) { ExitCode = CliExitCodes.Usage };
            if (parsed.Command == CliCommands.Analyze)
            {
                report.Analysis = new CliAnalysisReport();
            }
            else if (parsed.Command == CliCommands.Export)
            {
                report.Export = new CliExportReport();
            }

            report.Errors.Add(parsed.Error);
            return report;
        }

        internal static CliReport ForVersion(string runId)
        {
            var report = new CliReport(CliCommands.Version, runId) { ExitCode = CliExitCodes.Success, Version = ToolVersion };
            report.HumanLines.Add("xmat " + ToolVersion);
            return report;
        }

        // parsed is null when the error happened while the command line was parsed. A parsed command keeps its public
        // option fields even when an internal failure prevented the command adapter from constructing its full report.
        internal static CliReport ForInternalError(string runId, CliParseResult parsed, Exception exception)
        {
            var report = new CliReport(parsed?.Command, runId);
            if (parsed is { Succeeded: true, Request.Command: CliCommands.Analyze })
            {
                report.Analysis = new CliAnalysisReport
                {
                    Limits = parsed.Request.Limits ?? CliLimits.Default,
                    ProcessFilter = parsed.Request.ProcessFilter ?? ProcessFilterSpec.Empty,
                };
            }
            else if (parsed is { Succeeded: true, Request.Command: CliCommands.Export })
            {
                report.Export = CliExportReport.From(parsed.Request);
            }
            else if (parsed is
                {
                    Succeeded: true,
                    Request.Command:
                        CliCommands.MarkCaptureText,
                })
            {
                report.MarkCaptureText =
                    new CliMarkCaptureTextReport
                    {
                        Interpretation =
                            parsed.Request.Interpretation.Value,
                        MaxInputMib =
                            parsed.Request.MaxInputMib,
                    };
            }
            else if (parsed is { Succeeded: true, Request.Command: CliCommands.AutoResponder })
            {
                report.AutoResponder = CliAutoResponderReport.From(parsed.Request);
            }

            report.Fail(CliExitCodes.Internal, "cli.internal", "xmat stopped because of an internal error.");

            // The exception type helps a bug report; its message can hold paths or captured data, so it is never shown.
            report.HumanLines.Add($"xmat: internal error ({exception.GetType().FullName}).");
            return report;
        }
    }
}
