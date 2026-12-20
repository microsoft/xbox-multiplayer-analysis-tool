// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.Json;
using XMAT.DataAbstractionLayer;
using XMAT.Operations;
using XMAT.Operations.Analysis;
using XMAT.Operations.CaptureFiles;
using XMAT.Operations.Capabilities;
using XMAT.Operations.Captures;
using XMAT.Operations.Export;
using XMAT.Operations.Replay;
using CaptureAnalysisInterpretation = XMAT.SharedInterfaces.CaptureAnalysisInterpretation;
using CaptureAnalysisInterventionCount = XMAT.SharedInterfaces.CaptureAnalysisInterventionCount;

namespace XMAT.Cli
{
    // Writes xmat's JSON field by field, so only allow-listed values reach the output: rule names, levels, counts,
    // service labels, ordinal ids, request numbers, outcomes and status codes, the input kind and SHA-256, the effective
    // limits and options, the validated process selectors of the command line, an export's format and its published
    // file's size and SHA-256, codes and fixed messages. Never AnalysisResult.Legacy, captured content or paths other
    // than artifact paths.
    internal static partial class CliJson
    {
        // summary.json in a published --out folder.
        internal const string SummarySchema = "xmat-analysis/1";
        internal const string MarkCaptureTextSummarySchema =
            "xmat-mark-capture-text/1";

        // summary.json of a published replay or compose run.
        internal const string ReplaySummarySchema = "xmat-replay/1";

        // summary.json of a published save-request run.
        internal const string SaveRequestSummarySchema = "xmat-save-request/1";

        // summary.json of a published curl run.
        internal const string CurlSummarySchema = "xmat-curl/1";

        // The only error of the fallback document (SerializeFallback).
        internal static readonly OperationDiagnostic OutputFailure = new(
            "cli.internal.output",
            OperationDiagnosticSeverity.Error,
            "xmat could not produce its full report; this report keeps only the exit code, the published artifacts and the " +
                "cleanup state.");

        private static readonly JsonWriterOptions Options = new() { Indented = true };

        // The one JSON document that xmat writes to standard output.
        internal static byte[] Serialize(CliReport report)
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, Options))
            {
                writer.WriteStartObject();
                writer.WriteString("schema", CliReport.Schema);
                writer.WriteString("command", report.Command);
                writer.WriteString("runId", report.RunId);
                writer.WriteString("status", report.Status);
                writer.WriteNumber("exitCode", report.ExitCode);
                if (report.Version != null)
                {
                    writer.WriteString("version", report.Version);
                }

                if (report.Analysis != null)
                {
                    WriteAnalysis(writer, report.Analysis);
                }

                if (report.Export != null)
                {
                    WriteExport(writer, report.Export);
                }
                if (report.Capture != null)
                {
                    writer.WriteStartObject("capture");
                    writer.WriteNumber("records", report.Capture.Records);
                    writer.WriteNumber("bytes", report.Capture.Publication.Bytes);
                    writer.WriteString("sha256", report.Capture.Publication.Sha256);
                    writer.WriteBoolean("protected", report.Capture.Publication.Protected);
                    if (report.Capture.Shaping != null)
                    {
                        writer.WritePropertyName("networkShaping");
                        writer.WriteRawValue(NetworkShapingMetadata.Serialize(report.Capture.Shaping));
                    }
                    if (report.CaptureGateway != null)
                    {
                        writer.WriteStartObject("gateway");
                        writer.WriteString("kind", report.CaptureGateway.Kind.ToString());
                        writer.WriteString("endpoint", report.CaptureGateway.Endpoint);
                        writer.WriteString("authentication", report.CaptureGateway.Authentication.ToString());
                        if (report.CaptureGateway.CredentialId.HasValue)
                        {
                            writer.WriteString("credentialId", report.CaptureGateway.CredentialId.Value);
                        }
                        else
                        {
                            writer.WriteNull("credentialId");
                        }
                        writer.WriteNumber("connectTimeoutSeconds", report.CaptureGateway.ConnectTimeoutSeconds);
                        writer.WriteEndObject();
                    }
                    if (report.Breakpoints != null)
                    {
                        writer.WriteStartObject("breakpoints");
                        writer.WriteString("scope", report.Breakpoints.Scope);
                        writer.WriteStartArray("phases");
                        foreach (CliBreakpointPhaseReport phase in report.Breakpoints.Phases)
                        {
                            writer.WriteStartObject();
                            writer.WriteString("stage", phase.Stage);
                            writer.WriteNumber("paused", phase.Paused);
                            writer.WriteNumber("resumed", phase.Resumed);
                            writer.WriteNumber("aborted", phase.Aborted);
                            writer.WriteEndObject();
                        }
                        writer.WriteEndArray();
                        writer.WriteNumber("skipped", report.Breakpoints.Skipped);
                        writer.WriteNumber("refusedEdits", report.Breakpoints.RefusedEdits);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndObject();
                }

                if (report.Replay != null)
                {
                    WriteReplay(writer, report.Replay, includeFiles: report.Artifacts.Count != 0);
                }

                if (report.SaveRequest != null)
                {
                    WriteSaveRequest(writer, report.SaveRequest, includeFiles: report.Artifacts.Count != 0);
                }

                if (report.Curl != null)
                {
                    WriteCurl(writer, report.Curl, includeFiles: report.Artifacts.Count != 0);
                }

                if (report.Code != null)
                {
                    WriteCode(writer, report.Code, includeFiles: report.Artifacts.Count != 0);
                }

                if (report.Doctor != null)
                {
                    WriteDoctor(writer, report.Doctor);
                }

                if (report.MarkCaptureText != null)
                {
                    writer.WriteStartObject(
                        "markCaptureText");
                    WriteMarkCaptureText(
                        writer,
                        report.MarkCaptureText,
                        report.Artifacts.Count != 0);
                    writer.WriteEndObject();
                }

                if (report.AutoResponder != null)
                {
                    WriteAutoResponder(writer, report.AutoResponder);
                }

                if (report.Commands != null)
                {
                    WriteCommands(writer, report.Commands);
                }
                if (report.Agent.HasValue)
                {
                    writer.WritePropertyName("agent");
                    report.Agent.Value.WriteTo(writer);
                }
                if (report.Gateway.HasValue)
                {
                    writer.WritePropertyName("gateway");
                    report.Gateway.Value.WriteTo(writer);
                }

                if (report.ManagedReplayRoutes != null)
                {
                    writer.WriteStartArray("managedReplayRoutes");
                    foreach (ManagedReplayRouteInfo route in report.ManagedReplayRoutes)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("instanceId", route.InstanceId);
                        writer.WriteString("captureId", route.CaptureId);
                        writer.WriteString("runId", route.RunId);
                        writer.WriteString("proxyUrl", route.ProxyUrl);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                }

                writer.WriteStartArray("artifacts");
                foreach (CliArtifact artifact in report.Artifacts)
                {
                    writer.WriteStartObject();
                    writer.WriteString("kind", artifact.Kind);
                    writer.WriteString("path", artifact.Path);
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteStartObject("cleanup");
                writer.WriteString("state", report.CleanupState);
                writer.WriteEndObject();
                WriteDiagnostics(writer, "warnings", report.Warnings);
                WriteDiagnostics(writer, "errors", report.Errors);
                writer.WriteEndObject();
            }

            return stream.ToArray();
        }

        // Replaces the document when Serialize fails: only values that xmat fixed itself (the schema, the command name, the
        // run id, the status and exit code, the published artifacts and the cleanup state) and the error OutputFailure. A
        // value that is not printable ASCII is written as null, so this document cannot fail the same way.
        internal static byte[] SerializeFallback(CliReport report)
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, Options))
            {
                writer.WriteStartObject();
                writer.WriteString("schema", CliReport.Schema);
                writer.WriteString("command", FixedOrNull(report.Command));
                writer.WriteString("runId", FixedOrNull(report.RunId));
                writer.WriteString("status", report.Status);
                writer.WriteNumber("exitCode", report.ExitCode);
                writer.WriteStartArray("artifacts");
                foreach (CliArtifact artifact in
                    report.Artifacts.Where(
                        static artifact =>
                            artifact != null))
                {
                    writer.WriteStartObject();
                    writer.WriteString("kind", FixedOrNull(artifact.Kind));
                    writer.WriteString("path", FixedOrNull(artifact.Path));
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteStartObject("cleanup");
                writer.WriteString("state", FixedOrNull(report.CleanupState));
                writer.WriteEndObject();
                writer.WriteStartArray("warnings");
                writer.WriteEndArray();
                WriteDiagnostics(writer, "errors", new[] { OutputFailure });
                writer.WriteEndObject();
            }

            return stream.ToArray();
        }

        // summary.json: the analysis results and warnings of one run, without its status (a published folder always
        // succeeded).
        internal static byte[] SerializeSummary(CliReport report)
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, Options))
            {
                writer.WriteStartObject();
                writer.WriteString("schema", SummarySchema);
                writer.WriteString("command", report.Command);
                writer.WriteString("runId", report.RunId);
                writer.WriteString("version", CliReport.ToolVersion);
                WriteAnalysis(writer, report.Analysis ?? new CliAnalysisReport());
                WriteDiagnostics(writer, "warnings", report.Warnings);
                writer.WriteEndObject();
            }

            return stream.ToArray();
        }

        // summary.json of replay and compose: the results of every send, the run's status and its warnings and errors. The
        // results are published whatever the responses were, and a raw run cancelled after a send began publishes the sends
        // that began, with the status cancelled and its errors (compose --raw).
        internal static byte[] SerializeReplaySummary(CliReport report)
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, Options))
            {
                writer.WriteStartObject();
                writer.WriteString("schema", ReplaySummarySchema);
                writer.WriteString("command", report.Command);
                writer.WriteString("runId", report.RunId);
                writer.WriteString("version", CliReport.ToolVersion);
                writer.WriteString("status", report.Status);
                WriteReplay(writer, report.Replay ?? new CliReplayReport(null, null), includeFiles: true);
                WriteDiagnostics(writer, "warnings", report.Warnings);
                WriteDiagnostics(writer, "errors", report.Errors);
                writer.WriteEndObject();
            }

            return stream.ToArray();
        }

        internal static byte[] SerializeMarkCaptureTextSummary(
            CliReport report)
        {
            using var stream =
                new MemoryStream();
            using (var writer =
                new Utf8JsonWriter(
                    stream,
                    Options))
            {
                writer.WriteStartObject();
                writer.WriteString(
                    "schema",
                    MarkCaptureTextSummarySchema);
                writer.WriteString(
                    "command",
                    report.Command);
                writer.WriteString(
                    "runId",
                    report.RunId);
                writer.WriteString(
                    "version",
                    CliReport.ToolVersion);
                WriteMarkCaptureText(
                    writer,
                    report.MarkCaptureText ??
                        new CliMarkCaptureTextReport(),
                    includePublishedResults: true);
                WriteDiagnostics(
                    writer,
                    "warnings",
                    report.Warnings);
                writer.WriteEndObject();
            }

            return stream.ToArray();
        }
        // summary.json of save-request: what each saved request file holds, without its status (a published folder always
        // succeeded).
        internal static byte[] SerializeSaveRequestSummary(CliReport report)
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, Options))
            {
                writer.WriteStartObject();
                writer.WriteString("schema", SaveRequestSummarySchema);
                writer.WriteString("command", report.Command);
                writer.WriteString("runId", report.RunId);
                writer.WriteString("version", CliReport.ToolVersion);
                WriteSaveRequest(writer, report.SaveRequest ?? new CliSaveRequestReport(null, null), includeFiles: true);
                WriteDiagnostics(writer, "warnings", report.Warnings);
                writer.WriteEndObject();
            }

            return stream.ToArray();
        }

        // Whether --expand-includes was given and how many files --allow-include allowed, never their paths.
        private static void WriteIncludes(Utf8JsonWriter writer, CliReplay options)
        {
            writer.WriteBoolean("expandIncludes", options.ExpandIncludes);
            writer.WriteNumber("allowIncludes", options.AllowIncludes?.Count ?? 0);
        }

        // Only kinds, hashes, numbers, ordinal ids, profiles, omitted kinds and counts: never a URL, method, header name or
        // value, or body, which are in the request files.
        private static void WriteSaveRequest(Utf8JsonWriter writer, CliSaveRequestReport save, bool includeFiles)
        {
            if (save.InputKind != null)
            {
                writer.WriteStartObject("input");
                writer.WriteString("kind", save.InputKind);
                writer.WriteString("sha256", save.InputSha256);
                writer.WriteEndObject();
            }

            if (save.Limits != null)
            {
                WriteLimits(writer, save.Limits);
            }

            if (includeFiles && save.StoredText != null)
            {
                WriteStoredText(writer, save.StoredText);
            }

            CliReplay options = save.Options;
            writer.WriteStartObject("options");
            writer.WriteBoolean("includeSensitive", options.IncludeSensitive);
            writer.WriteBoolean("allowOriginChange", options.AllowOriginChange);
            writer.WriteBoolean("acceptStoredText", options.AcceptStoredText);
            writer.WriteBoolean("unconditional", options.Unconditional);
            writer.WriteString(
                "httpVersion", options.HttpVersionSet ? ReplayTransportOptions.VersionName(options.HttpVersion) : null);
            WriteIncludes(writer, options);
            writer.WriteEndObject();

            writer.WriteStartArray("requests");
            foreach (CliSavedRequest saved in save.Requests)
            {
                writer.WriteStartObject();
                writer.WriteNumber("id", saved.Id);
                writer.WriteString("device", saved.DeviceId);
                if (saved.RequestNumber is long request)
                {
                    writer.WriteNumber("request", request);
                }
                else
                {
                    writer.WriteNull("request");
                }

                writer.WriteString("profile", saved.Profile);
                WriteStrings(writer, "omitted", saved.Omitted);
                writer.WriteStartObject("recognized");
                writer.WriteNumber("headers", saved.Recognized.HeaderNames.Count);
                writer.WriteNumber("queryParameters", saved.Recognized.QueryParameterNames.Count);
                writer.WriteNumber("bodyBytesNotInspected", saved.Recognized.BodyBytesNotInspected);
                writer.WriteEndObject();
                writer.WriteString("file", includeFiles ? CliSaveRequestCommand.FileOf(saved.Id) : null);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        // summary.json of curl: what each script asks for, without its status (a published folder always succeeded).
        internal static byte[] SerializeCurlSummary(CliReport report)
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, Options))
            {
                writer.WriteStartObject();
                writer.WriteString("schema", CurlSummarySchema);
                writer.WriteString("command", report.Command);
                writer.WriteString("runId", report.RunId);
                writer.WriteString("version", CliReport.ToolVersion);
                WriteCurl(writer, report.Curl ?? new CliCurlReport(null, null), includeFiles: true);
                WriteDiagnostics(writer, "warnings", report.Warnings);
                writer.WriteEndObject();
            }

            return stream.ToArray();
        }

        // Only kinds, hashes, numbers, ordinal ids, versions and counts: never a URL, method, header name or value, or body,
        // which are in the scripts and body files.
        private static void WriteCurl(Utf8JsonWriter writer, CliCurlReport curl, bool includeFiles)
        {
            if (curl.InputKind != null)
            {
                writer.WriteStartObject("input");
                writer.WriteString("kind", curl.InputKind);
                writer.WriteString("sha256", curl.InputSha256);
                writer.WriteEndObject();
            }

            if (curl.Limits != null)
            {
                WriteLimits(writer, curl.Limits);
            }

            if (includeFiles && curl.StoredText != null)
            {
                WriteStoredText(writer, curl.StoredText);
            }

            CliReplay options = curl.Options;
            writer.WriteStartObject("options");
            writer.WriteBoolean("includeSensitive", options.IncludeSensitive);
            writer.WriteBoolean("allowOriginChange", options.AllowOriginChange);
            writer.WriteBoolean("acceptStoredText", options.AcceptStoredText);
            writer.WriteBoolean("unconditional", options.Unconditional);
            writer.WriteString(
                "httpVersion", options.HttpVersionSet ? ReplayTransportOptions.VersionName(options.HttpVersion) : null);
            WriteIncludes(writer, options);
            writer.WriteEndObject();

            writer.WriteStartArray("scripts");
            foreach (CliCurlScript script in curl.Scripts)
            {
                writer.WriteStartObject();
                writer.WriteNumber("id", script.Id);
                writer.WriteString("device", script.DeviceId);
                if (script.RequestNumber is long request)
                {
                    writer.WriteNumber("request", request);
                }
                else
                {
                    writer.WriteNull("request");
                }

                writer.WriteNumber("bodyBytes", script.BodyBytes);
                writer.WriteString("httpVersion", ReplayTransportOptions.VersionName(script.HttpVersion));
                writer.WriteBoolean("unicodeCurl", script.UnicodeCurl);
                writer.WriteStartObject("recognized");
                writer.WriteNumber("headers", script.Recognized.HeaderNames.Count);
                writer.WriteNumber("queryParameters", script.Recognized.QueryParameterNames.Count);
                writer.WriteEndObject();
                writer.WriteString("script", includeFiles ? CliCurlCommand.ScriptOf(script.Id) : null);
                writer.WriteString("body", includeFiles && script.BodyBytes > 0 ? CliCurlCommand.BodyOf(script.Id) : null);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        // Only numbers, ordinal ids, outcome names, codes and the artifact paths of each send: never the URL, method,
        // headers or bodies, which are in the request and response files.
        private static void WriteReplay(Utf8JsonWriter writer, CliReplayReport replay, bool includeFiles)
        {
            // A capture file's kind and hash with its limits, a request file's kind and hash (compose --request-file), or a
            // raw request file's (compose --raw).
            if (replay.Limits != null || replay.InputKind is CliReplayCommand.RequestFileInputKind or CliReplayCommand.RawFileInputKind)
            {
                writer.WriteStartObject("input");
                writer.WriteString("kind", replay.InputKind);
                writer.WriteString("sha256", replay.InputSha256);
                writer.WriteEndObject();
            }

            if (replay.Limits != null)
            {
                WriteLimits(writer, replay.Limits);
            }

            // A replay run's capture (compose has none to classify), once the run published.
            if (includeFiles && replay.StoredText != null)
            {
                WriteStoredText(writer, replay.StoredText);
            }

            CliReplay options = replay.Options;
            writer.WriteStartObject("options");
            writer.WriteNumber("repeat", options.Repeat);
            writer.WriteNumber("parallel", options.Parallel);
            writer.WriteNumber("timeoutSeconds", options.TimeoutSeconds);
            writer.WriteNumber("maxResponseMib", options.MaxResponseMib);
            writer.WriteNumber("followRedirects", options.FollowRedirects);
            writer.WriteBoolean("unconditional", options.Unconditional);
            writer.WriteBoolean("verify", options.Verify);
            writer.WriteBoolean("verifyDiff", options.VerifyDiff);
            writer.WriteBoolean("allowUnsafeMethods", options.AllowUnsafeMethods);
            writer.WriteBoolean("allowOriginChange", options.AllowOriginChange);

            // --accept-stored-text as given: replay takes it, compose (whose report has no input limits) does not.
            if (replay.Limits != null)
            {
                writer.WriteBoolean("acceptStoredText", options.AcceptStoredText);
            }

            // The version that the run asks for, a request file's included, which a run with Windows authentication makes
            // exactly HTTP/1.1 when it is Automatic (CliReplayReport.HttpVersion); HTTP/2 only stays as asked, and is refused.
            writer.WriteString("httpVersion", ReplayTransportOptions.VersionName(replay.HttpVersion));

            // Whether --connect-to, --proxy, --client-cert, --allow-client-cert, --windows-auth and --allow-windows-auth
            // were given, never their address, URL, thumbprint or origin: the output names no endpoint, no certificate and
            // no identity.
            writer.WriteBoolean("connectTo", options.ConnectTo != null);
            writer.WriteBoolean("allowConnectTo", options.AllowConnectTo);
            writer.WriteBoolean("proxy", options.Proxy != null);
            writer.WriteBoolean("allowProxy", options.AllowProxy);
            writer.WriteBoolean("managedProxy", options.ManagedProxyCaptureId.HasValue);
            writer.WriteBoolean("allowManagedProxy", options.AllowManagedProxy);
            writer.WriteBoolean("clientCertificate", options.ClientCertificate != null);
            writer.WriteBoolean("allowClientCertificate", options.AllowClientCertificate != null);
            writer.WriteBoolean("windowsAuth", options.WindowsAuth);
            writer.WriteBoolean("allowWindowsAuth", options.AllowWindowsAuth != null);
            writer.WriteBoolean("saveSaz", options.SaveSaz);

            // Whether --raw, --allow-raw and --fix-content-length were given, never the file or the --target origin.
            writer.WriteBoolean("raw", options.RawFile != null);
            writer.WriteBoolean("allowRaw", options.AllowRaw);
            writer.WriteBoolean("fixContentLength", options.FixContentLength);
            WriteIncludes(writer, options);
            writer.WriteEndObject();

            if (replay.ManagedProxyRoute != null)
            {
                writer.WriteStartObject("managedProxyRoute");
                writer.WriteString("instanceId", replay.ManagedProxyRoute.InstanceId);
                writer.WriteString("captureId", replay.ManagedProxyRoute.CaptureId);
                writer.WriteString("runId", replay.ManagedProxyRoute.RunId);
                writer.WriteString("proxyUrl", replay.ManagedProxyRoute.ProxyUrl);
                writer.WriteEndObject();
            }

            writer.WriteStartArray("replays");
            foreach (ReplayItemResult item in replay.Items)
            {
                writer.WriteStartObject();
                writer.WriteNumber("id", item.Id);
                writer.WriteString("device", item.DeviceId);
                if (item.RequestNumber is long request)
                {
                    writer.WriteNumber("request", request);
                }
                else
                {
                    writer.WriteNull("request");
                }

                if (item.Sequence is long sequence)
                {
                    writer.WriteNumber("sequence", sequence);
                }
                else
                {
                    writer.WriteNull("sequence");
                }

                writer.WriteNumber("iteration", item.Iteration);
                writer.WriteString("outcome", OutcomeName(item.Outcome));
                if (item.StatusCode != 0)
                {
                    writer.WriteNumber("status", item.StatusCode);
                }
                else
                {
                    writer.WriteNull("status");
                }

                writer.WriteNumber("durationMs", (long)item.Duration.TotalMilliseconds);
                writer.WriteNumber("responseBytes", item.ResponseBytes);
                writer.WriteNumber("redirects", item.Redirects);
                writer.WriteString("transport", item.Transport);
                writer.WriteString("httpVersion", item.HttpVersion);
                writer.WriteString("responseVersion", item.ResponseVersion);

                // The Authorization label that a Windows-authentication send's final request carried ("Negotiate" or
                // "NTLM"), null otherwise: a header label only, never a token, the package or an identity.
                writer.WriteString("authHeaderSchemeObserved", item.AuthHeaderSchemeObserved);

                // A raw send's write state, how much of its image XMAT handed to the connection, and its response's framing:
                // none of them proves what the server received. Null for other sends.
                writer.WriteBoolean("raw", item.Raw);
                writer.WriteString("requestWrite", item.RequestWrite);
                if (item.RequestBytesWritten is long written)
                {
                    writer.WriteNumber("requestBytesWritten", written);
                }
                else
                {
                    writer.WriteNull("requestBytesWritten");
                }

                writer.WriteString("responseFraming", item.ResponseFraming);

                // Managed send identity and the fixed refusal reason for its last hop; null for other sends.
                writer.WriteString("managedSendId", item.ManagedSendId?.ToString("N"));
                writer.WriteString("managedRefusal", item.ManagedRefusal);
                writer.WriteString("code", item.Code);
                if (item.Verification == null)
                {
                    writer.WriteNull("verify");
                }
                else
                {
                    writer.WriteStartObject("verify");
                    writer.WriteString("result", item.Verification.Matches ? "match" : "mismatch");
                    WriteStrings(writer, "differences", item.Verification.Differences);

                    // The state of the send's diff.json, never its content, which can hold captured data; null without
                    // --verify-diff.
                    if (options.VerifyDiff && replay.Details.TryGetValue(item.Id, out VerifyDiffState state))
                    {
                        writer.WriteStartObject("detail");
                        writer.WriteString("state", JsonNamingPolicy.CamelCase.ConvertName(state.ToString()));
                        writer.WriteString(
                            "file",
                            includeFiles ? CliReplayCommand.FolderOf(item.Id) + "/" + CliReplayCommand.DiffFile : null);
                        writer.WriteEndObject();
                    }
                    else
                    {
                        writer.WriteNull("detail");
                    }

                    writer.WriteEndObject();
                }

                // Fixed verification state and reason, including why comparison was skipped.
                ReplayVerificationDisposition disposition = ReplayResultProjection.DispositionOf(item, options.Verify);
                writer.WriteStartObject("verification");
                writer.WriteString("state", ReplayResultProjection.StateName(disposition.State));
                writer.WriteString("reason", ReplayResultProjection.ReasonName(disposition.Reason));
                writer.WriteEndObject();

                if (includeFiles)
                {
                    string folder = CliReplayCommand.FolderOf(item.Id);
                    writer.WriteStartObject("files");
                    writer.WriteString("request", folder + "/" + CliReplayCommand.RequestFile);
                    writer.WriteString(
                        "response",
                        item.Outcome is ReplayOutcome.Completed or ReplayOutcome.TooLarge
                            ? folder + "/" + CliReplayCommand.ResponseFile
                            : null);
                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            int completed = replay.Items.Count(item => item.Outcome == ReplayOutcome.Completed);
            writer.WriteStartObject("totals");
            writer.WriteNumber("replays", replay.Items.Count);
            writer.WriteNumber("completed", completed);
            writer.WriteNumber("failed", replay.Items.Count - completed);
            writer.WriteNumber("matched", replay.Items.Count(item => item.Verification?.Matches == true));
            writer.WriteNumber("mismatched", replay.Items.Count(item => item.Verification is { Matches: false }));
            writer.WriteEndObject();
        }

        private static string OutcomeName(ReplayOutcome outcome) => outcome switch
        {
            ReplayOutcome.Completed => "completed",
            ReplayOutcome.TimedOut => "timedOut",
            ReplayOutcome.TooLarge => "tooLarge",
            _ => "failed",
        };

        // How a run that published used its input's stored text (Q): the object that analyze reports too.
        private static void WriteStoredText(Utf8JsonWriter writer, StoredTextSummary storedText)
        {
            writer.WriteStartObject("storedText");
            writer.WriteString("semantics", storedText.Semantics);
            writer.WriteString("policy", storedText.Policy);
            writer.WriteEndObject();
        }

        private static void WriteAnalysis(Utf8JsonWriter writer, CliAnalysisReport analysis)
        {
            writer.WriteStartObject("input");
            writer.WriteString("kind", analysis.InputKind);
            writer.WriteString("sha256", analysis.InputSha256);
            writer.WriteEndObject();
            WriteLimits(writer, analysis.Limits);
            if (analysis.Shaping != null)
            {
                writer.WritePropertyName("networkShaping");
                writer.WriteRawValue(NetworkShapingMetadata.Serialize(analysis.Shaping));
            }

            if (analysis.StoredText != null)
            {
                writer.WriteStartObject(
                    "storedText");
                writer.WriteString(
                    "semantics",
                    analysis.StoredText.Semantics);
                writer.WriteString(
                    "policy",
                    analysis.StoredText.Policy);
                writer.WriteEndObject();
            }

            if (analysis.ProcessFilter != null)
            {
                writer.WritePropertyName("processFilter");
                ProcessScopeJson.Write(writer, analysis.ProcessFilter, analysis.ProcessScope);
            }

            WriteAnalysisInterpretation(writer, analysis.Interpretation);
            writer.WriteStartArray("devices");
            foreach (DeviceSummary device in analysis.Devices)
            {
                writer.WriteStartObject();
                writer.WriteString("id", device.Id);
                writer.WriteStartArray("consoles");
                foreach (ConsoleSummary console in device.Consoles)
                {
                    writer.WriteStartObject();
                    writer.WriteString("id", console.Id);
                    writer.WriteNumber("calls", console.Calls);
                    writer.WriteStartArray("findings");
                    foreach (FindingSummary finding in console.Findings)
                    {
                        writer.WriteStartObject();
                        writer.WriteString("rule", finding.Rule);
                        writer.WriteString("service", finding.Service);
                        writer.WriteString("level", finding.Level);
                        writer.WriteNumber("count", finding.Count);
                        writer.WriteEndObject();
                    }

                    writer.WriteEndArray();
                    writer.WriteEndObject();
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteStartObject("totals");
            writer.WriteNumber("calls", analysis.TotalCalls);
            writer.WriteNumber("findings", analysis.TotalFindings);
            writer.WriteEndObject();
        }

        private static void WriteAnalysisInterpretation(
            Utf8JsonWriter writer, CaptureAnalysisInterpretation interpretation)
        {
            if (interpretation == null)
            {
                return;
            }
            writer.WriteStartObject("analysisInterpretation");
            writer.WriteNumber("selectedSessions", interpretation.SelectedSessions);
            WriteInterventionCounts(writer, "byIntervention", interpretation.ByIntervention);
            writer.WriteNumber("convertedSessions", interpretation.ConvertedSessions);
            writer.WriteNumber("skippedConversionSessions", interpretation.SkippedConversionSessions);
            writer.WriteStartObject("durationSamples");
            writer.WriteString("meaning", interpretation.DurationSamples.Meaning);
            writer.WriteNumber("measured", interpretation.DurationSamples.Measured);
            writer.WriteNumber("missingOrInvalid", interpretation.DurationSamples.MissingOrInvalid);
            WriteInterventionCounts(
                writer, "measuredByIntervention", interpretation.DurationSamples.MeasuredByIntervention);
            WriteInterventionCounts(
                writer, "missingOrInvalidByIntervention",
                interpretation.DurationSamples.MissingOrInvalidByIntervention);
            writer.WriteEndObject();
            writer.WriteNumber("managedObservationSessions", interpretation.ManagedObservationSessions);
            writer.WriteNumber("distinctManagedSendIds", interpretation.DistinctManagedSendIds);
            writer.WriteString("interventionExclusion", interpretation.InterventionExclusion);
            writer.WriteEndObject();
        }

        private static void WriteInterventionCounts(
            Utf8JsonWriter writer, string name, IReadOnlyList<CaptureAnalysisInterventionCount> counts)
        {
            writer.WriteStartArray(name);
            foreach (CaptureAnalysisInterventionCount count in counts)
            {
                writer.WriteStartObject();
                writer.WriteString("kind", count.Kind);
                writer.WriteNumber("sessions", count.Sessions);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        // The export block: counts instead of the host, status and method values, the validated process selectors, and the
        // publication. Null counts and output fields mean that the run ended before they were known.
        private static void WriteExport(Utf8JsonWriter writer, CliExportReport export)
        {
            ExportCaptureResult result = export.Result;
            CaptureSelectionSpec selection = export.Selection;
            writer.WriteStartObject("export");
            writer.WriteString("format", export.Format is { } format ? CliCommandLine.FormatName(format) : null);
            if (export.Format is { } effective && CaptureExportFormats.IsHar(effective))
            {
                writer.WriteString(
                    "harTimingPolicy",
                    export.HarTimingPolicy == HarTimingPolicy.ZeroPlaceholder
                        ? "zeroPlaceholder"
                        : "preserveOrRefuse");
            }
            writer.WriteStartObject("input");
            writer.WriteString("kind", result?.InputKind);
            writer.WriteString("sha256", result?.InputSha256);
            writer.WriteEndObject();
            WriteLimits(writer, export.Limits);
            writer.WriteStartObject("selection");
            writer.WriteString("device", export.DeviceId);
            writer.WriteStartObject("host");
            writer.WriteString("mode", selection?.Host.Mode == HostMatchMode.Exact ? "exact" : "glob");
            WriteCount(writer, "include", selection?.Host.Include);
            WriteCount(writer, "exclude", selection?.Host.Exclude ?? ImmutableArray<string>.Empty);
            writer.WriteEndObject();
            WriteCount(writer, "statuses", selection?.Statuses);
            WriteCount(writer, "methods", selection?.Methods);
            writer.WriteBoolean("matchNone", selection?.MatchNone ?? false);
            writer.WriteEndObject();
            writer.WritePropertyName("processFilter");
            ProcessScopeJson.Write(writer, selection?.Process, result?.ProcessScope);
            if (result == null)
            {
                writer.WriteNull("syntheticHttpVersionSessions");
                writer.WriteNull("syntheticHttpVersionReason");
            }
            else
            {
                writer.WriteNumber(
                    "syntheticHttpVersionSessions",
                    result.SyntheticHttpVersionSessions);
                writer.WriteString(
                    "syntheticHttpVersionReason",
                    result.SyntheticHttpVersionSessions == 0 ? null : "sourceHarVersionUnknown");
            }
            if (result?.Counts == null)
            {
                writer.WriteNull("counts");
            }
            else
            {
                writer.WriteStartObject("counts");
                WriteCounts(writer, result.Counts);
                writer.WriteEndObject();
            }

            writer.WriteStartArray("devices");
            foreach (KeyValuePair<string, CaptureExportCounts> device in
                (result?.Devices ?? ImmutableDictionary<string, CaptureExportCounts>.Empty)
                    .OrderBy(entry => entry.Key.Length)
                    .ThenBy(entry => entry.Key, StringComparer.Ordinal))
            {
                writer.WriteStartObject();
                writer.WriteString("id", device.Key);
                WriteCounts(writer, device.Value);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            if (export.Format is { } outputFormat &&
                CaptureExportFormats.IsSanitized(outputFormat) &&
                result?.Sanitization is { } sanitization)
            {
                writer.WriteStartObject("sanitization");
                writer.WriteNumber("redactedValues", sanitization.RedactedValues);
                writer.WriteNumber("omittedBodies", sanitization.OmittedBodies);
                writer.WriteNumber("omittedHeaders", sanitization.OmittedHeaders);
                writer.WriteNumber("unknownHeaderProvenanceSessions", sanitization.UnknownHeaderProvenanceSessions);
                writer.WriteEndObject();
            }
            if (export.Format is { } harFormat && CaptureExportFormats.IsHar(harFormat))
            {
                writer.WriteStartObject("har");
                if (result == null)
                {
                    writer.WriteNull("timingCompatibilitySessions");
                    writer.WriteNull("privateRequestBodies");
                }
                else
                {
                    writer.WriteNumber(
                        "timingCompatibilitySessions",
                        result.HarTimingCompatibilitySessions);
                    writer.WriteNumber("privateRequestBodies", result.HarPrivateRequestBodies);
                }
                writer.WriteEndObject();
            }

            writer.WriteStartObject("output");
            writer.WriteBoolean("published", result?.Published ?? false);
            if (result?.OutputBytes is long bytes)
            {
                writer.WriteNumber("bytes", bytes);
            }
            else
            {
                writer.WriteNull("bytes");
            }

            writer.WriteString("sha256", result?.OutputSha256);
            writer.WriteEndObject();
            writer.WriteEndObject();
        }

        private static void WriteCount(Utf8JsonWriter writer, string name, ImmutableArray<string>? values)
        {
            if (values is { IsDefault: false } given)
            {
                writer.WriteNumber(name, given.Length);
            }
            else
            {
                writer.WriteNull(name);
            }
        }

        private static void WriteCounts(Utf8JsonWriter writer, CaptureExportCounts counts)
        {
            writer.WriteNumber("total", counts.Total);
            writer.WriteNumber("matched", counts.Matched);
            writer.WriteNumber("selected", counts.Selected);
            writer.WriteNumber("eligible", counts.Eligible);
            writer.WriteNumber("exported", counts.Exported);
            writer.WriteNumber("unavailable", counts.Unavailable);
            writer.WriteNumber("skippedIncomplete", counts.SkippedIncomplete);
            writer.WriteNumber("noRecordedResponse", counts.NoRecordedResponse);
        }

        private static void WriteLimits(Utf8JsonWriter writer, CliLimits limits)
        {
            if (limits != null)
            {
                writer.WriteStartObject("limits");
                writer.WriteNumber("maxInputMib", limits.MaxInputMib);
                writer.WriteNumber("maxDataMib", limits.MaxDataMib);
                writer.WriteNumber("maxRecordMib", limits.MaxRecordMib);
                writer.WriteNumber("maxRecords", limits.MaxRecords);
                writer.WriteEndObject();
            }
        }

        private static void WriteMarkCaptureText(
            Utf8JsonWriter writer,
            CliMarkCaptureTextReport report,
            bool includePublishedResults)
        {
            if (report.InputKind != null ||
                report.InputSha256 != null)
            {
                writer.WriteStartObject(
                    "input");
                writer.WriteString(
                    "kind",
                    report.InputKind);
                writer.WriteString(
                    "sha256",
                    report.InputSha256);
                writer.WriteEndObject();
            }

            writer.WriteStartObject(
                "limits");
            writer.WriteNumber(
                "maxInputMib",
                report.MaxInputMib);
            writer.WriteEndObject();
            writer.WriteString(
                "interpretation",
                report.Interpretation ==
                    CaptureTextInterpretation.LegacyOneLayer
                    ? "legacyOneLayer"
                    : "asStored");
            if (!includePublishedResults ||
                report.OutputSha256 == null ||
                report.Counts == null)
            {
                return;
            }

            writer.WriteStartObject(
                "source");
            writer.WriteNumber(
                "userVersion",
                CaptureTextFormat.AmbiguousUserVersion);
            writer.WriteString(
                "semantics",
                "ambiguousUnmarked");
            writer.WriteEndObject();
            writer.WriteStartObject(
                "output");
            writer.WriteString(
                "file",
                CliMarkCaptureTextCommand.CapturePath);
            writer.WriteString(
                "sha256",
                report.OutputSha256);
            writer.WriteNumber(
                "userVersion",
                CaptureTextFormat.LiteralUserVersion);
            writer.WriteEndObject();
            writer.WriteStartObject(
                "counts");
            writer.WriteNumber(
                "tables",
                report.Counts.Tables);
            writer.WriteNumber(
                "rows",
                report.Counts.Rows);
            writer.WriteNumber(
                "valuesExamined",
                report.Counts.ValuesExamined);
            writer.WriteNumber(
                "valuesChanged",
                report.Counts.ValuesChanged);
            writer.WriteEndObject();
        }

        private static void WriteAutoResponder(Utf8JsonWriter writer, CliAutoResponderReport report)
        {
            writer.WriteStartObject("autoResponder");
            writer.WriteString("operation", report.Operation);
            if (report.Result == null)
            {
                writer.WriteNull("ruleCount");
                writer.WriteNull("matchedRuleIndex");
                writer.WriteNull("responseStatus");
                writer.WriteNull("action");
                writer.WriteNull("verdict");
            }
            else
            {
                writer.WriteNumber("ruleCount", report.Result.RuleCount);
                WriteNullableNumber(writer, "matchedRuleIndex", report.Result.MatchedRuleIndex);
                WriteNullableNumber(writer, "responseStatus", report.Result.ResponseStatus);
                WriteNullableString(writer, "action", report.Result.Action);
                WriteNullableString(writer, "verdict", report.Result.Verdict);
                if (report.Result.Sessions is { } sessions)
                {
                    writer.WriteStartArray("sessions");
                    foreach (var session in sessions)
                    {
                        writer.WriteStartObject();
                        WriteNullableNumber(writer, "matchedRuleIndex", session.MatchedRuleIndex);
                        WriteNullableNumber(writer, "responseStatus", session.ResponseStatus);
                        WriteNullableString(writer, "action", session.Action);
                        WriteNullableString(writer, "verdict", session.Verdict);
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                }
            }
            if (report.Farx is { } farx)
            {
                writer.WriteStartObject("farx");
                writer.WriteNumber("entryCount", farx.EntryCount);
                writer.WriteNumber("converted", farx.Converted);
                writer.WriteNumber("approximated", farx.Approximated);
                writer.WriteNumber("unsupported", farx.Unsupported);
                writer.WriteBoolean("indeterminate", farx.Indeterminate);
                writer.WriteBoolean("published", farx.Published);
                writer.WriteStartObject("reasons");
                foreach (var reason in farx.Reasons.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                    writer.WriteNumber(reason.Key, reason.Value);
                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        private static void WriteNullableString(Utf8JsonWriter writer, string name, string value)
        {
            if (value is null)
                writer.WriteNull(name);
            else
                writer.WriteString(name, value);
        }

        private static void WriteNullableNumber(Utf8JsonWriter writer, string name, int? value)
        {
            if (value is int number)
            {
                writer.WriteNumber(name, number);
            }
            else
            {
                writer.WriteNull(name);
            }
        }

        private static void WriteDoctor(Utf8JsonWriter writer, CliDoctorReport doctor)
        {
            writer.WriteString("target", doctor.Target);
            writer.WriteStartArray("checks");
            foreach (CliCheck check in doctor.Checks)
            {
                writer.WriteStartObject();
                writer.WriteString("id", check.Id);
                writer.WriteString("status", check.Passed ? "pass" : "fail");
                if (!check.Passed && check.Code != null)
                {
                    writer.WriteString("code", check.Code);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteStartObject("environment");
            writer.WriteString("framework", doctor.Framework);
            writer.WriteString("architecture", doctor.Architecture);
            writer.WriteEndObject();
            writer.WriteStartArray("capabilities");
            foreach (Capability capability in doctor.Capabilities)
            {
                writer.WriteStartObject();
                writer.WriteString("id", capability.Id);
                writer.WriteString("status", StatusName(capability.Status));
                writer.WriteString("slice", capability.Slice);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        private static void WriteCommands(Utf8JsonWriter writer, IReadOnlyList<CliCommandHelp> commands)
        {
            writer.WriteStartArray("commands");
            foreach (CliCommandHelp command in commands)
            {
                writer.WriteStartObject();
                writer.WriteString("name", command.Name);
                writer.WriteString("status", command.Status);
                WriteStrings(writer, "usage", command.Usage);
                WriteStrings(writer, "capabilities", command.Capabilities);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        private static void WriteStrings(Utf8JsonWriter writer, string name, IReadOnlyList<string> values)
        {
            writer.WriteStartArray(name);
            foreach (string value in values)
            {
                writer.WriteStringValue(value);
            }

            writer.WriteEndArray();
        }

        private static void WriteDiagnostics(Utf8JsonWriter writer, string name, IReadOnlyList<OperationDiagnostic> diagnostics)
        {
            writer.WriteStartArray(name);
            foreach (OperationDiagnostic diagnostic in diagnostics)
            {
                writer.WriteStartObject();
                writer.WriteString("code", diagnostic.Code);
                writer.WriteString("message", diagnostic.Message);
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        private static string FixedOrNull(string value)
        {
            if (value == null)
            {
                return null;
            }

            if (value.Any(static character =>
                    character < ' ' ||
                    character > '~'))
            {
                return null;
            }

            return value;
        }

        private static string StatusName(CapabilityStatus status) => status switch
        {
            CapabilityStatus.Supported => "supported",
            CapabilityStatus.Planned => "planned",
            CapabilityStatus.PolicyException => "policyException",
            _ => "guiOnly",
        };
    }
}
