// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using XMAT.Operations;
using XMAT.Operations.Analysis;
using XMAT.Operations.Replay;

namespace XMAT.Cli
{
    internal static class CliCodeCommand
    {
        internal const string SummaryPath = "summary.json";
        internal const string CodePath = "code";
        internal const string BodiesPath = "bodies";
        internal const string SummarySchema = "xmat-code/1";

        internal static string CodeOf(int id, CodeLanguage language) =>
            CodePath + "/" + Ordinal(id) + RequestCodeExportOperation.Features(language).Extension;

        internal static string BodyOf(int id) => BodiesPath + "/" + Ordinal(id) + ".bin";

        internal static async Task<CliReport> RunAsync(
            CliRequest request, string runId, CancellationToken cancellationToken)
        {
            CliReplay options = request.Replay;
            if (request.Language is not CodeLanguage language)
            {
                var usage = new CliReport(request.Command, runId);
                usage.Fail(
                    CliExitCodes.Usage,
                    "cli.usage.missing-option",
                    "code needs --language powershell, csharp or python.");
                return usage;
            }

            var report = new CliReport(request.Command, runId)
            {
                Code = new CliCodeReport(
                    options, language, request.Input != null ? request.Limits ?? CliLimits.Default : null),
            };
            CliFailure targetFailure = CliOutputFolder.CheckTarget(request.Output, out CliOutputTarget target);
            if (targetFailure != null)
            {
                report.Fail(targetFailure.ExitCode, targetFailure.Code, targetFailure.Message);
                return report;
            }

            if (!options.IncludeSensitive)
            {
                report.Fail(
                    CliExitCodes.InvalidInput,
                    CodeExportCodes.ConsentRequired,
                    "A program holds its request as captured, credentials, cookies and body included; pass " +
                        "--include-sensitive to export it. Nothing was read or written.");
                return report;
            }

            CliRequestBody requestBody;
            RequestFileReadResult file = null;
            PreparedCode prepared;
            try
            {
                (requestBody, CliFailure bodyFailure) =
                    await CliRequestBody.PrepareAsync(options, cancellationToken).ConfigureAwait(false);
                if (bodyFailure != null)
                {
                    report.Fail(bodyFailure.ExitCode, bodyFailure.Code, bodyFailure.Message);
                    return report;
                }

                if (options.RequestFile != null)
                {
                    file = await RequestFileReader.ReadFileAsync(options.RequestFile, cancellationToken)
                        .ConfigureAwait(false);
                    report.Code.InputKind = CliReplayCommand.RequestFileInputKind;
                    if (file.Code != null)
                    {
                        report.Fail(
                            CliExitCodes.InvalidInput, file.Code, CliReplayCommand.RequestFileMessage(file.Code));
                        return report;
                    }

                    report.Code.InputSha256 = file.Sha256;
                }

                prepared = await PrepareAsync(request, language, requestBody, file, report, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                report.Cancel();
                return report;
            }

            if (prepared == null)
            {
                return report;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                report.Cancel();
                return report;
            }

            CliOutputFolder output;
            try
            {
                CliFailure refused = CliOutputFolder.TryReserve(target, runId, out output);
                if (refused != null)
                {
                    report.Fail(refused.ExitCode, refused.Code, refused.Message);
                    return report;
                }
            }
            catch (Exception ex) when (CliOutputFolder.IsFileSystemFailure(ex))
            {
                report.Fail(
                    CliExitCodes.Failed,
                    "cli.output.unavailable",
                    "xmat could not create its private staging folder next to the --out folder.");
                return report;
            }

            using (output)
            {
                await CliStagedRun.CompleteAsync(
                    report,
                    output,
                    token => Task.FromResult(Export(prepared, output, report, token)),
                    null,
                    cancellationToken).ConfigureAwait(false);
            }

            if (report.Artifacts.Count != 0)
            {
                CodeLanguageFeatures features = RequestCodeExportOperation.Features(language);
                report.HumanLines.Add(
                    $"xmat: exported {report.Code.Programs.Count} {features.Name} program(s) to {CodePath} in the " +
                    "--out folder with their captured requests, which can hold credentials and cookies. Each needs " +
                    $"{features.Runtime} {features.MinimumVersion} or later; nothing was sent or run.");
            }

            return report;
        }

        private static string Ordinal(int id) => id.ToString("D5", CultureInfo.InvariantCulture);

        private static async Task<PreparedCode> PrepareAsync(
            CliRequest request,
            CodeLanguage language,
            CliRequestBody requestBody,
            RequestFileReadResult file,
            CliReport report,
            CancellationToken cancellationToken)
        {
            CliReplay options = request.Replay;
            OperationResult<ReplayExport> result = new ReplayOperation().PrepareForExport(
                CliSaveRequestCommand.CreateRequest(request, requestBody, file?.Content, options.AcceptStoredText),
                cancellationToken);
            foreach (OperationDiagnostic diagnostic in result.Diagnostics)
            {
                if (diagnostic.Severity == OperationDiagnosticSeverity.Warning)
                {
                    report.Warnings.Add(diagnostic);
                }
                else if (diagnostic.Severity == OperationDiagnosticSeverity.Error || !result.Succeeded)
                {
                    report.Errors.Add(diagnostic);
                }
            }

            if (!result.Succeeded)
            {
                report.SetExitCode(CliExitCodes.FromOutcome(result.Outcome));
                if (report.Errors.Count == 0)
                {
                    report.Errors.Add(new OperationDiagnostic(
                        "cli.code.failed", OperationDiagnosticSeverity.Error, "The requests could not be exported."));
                }

                return null;
            }

            if (file == null)
            {
                report.Code.InputKind = result.Value.InputKind;
                report.Code.InputSha256 = result.Value.InputSha256;
            }

            report.Code.StoredText = result.Value.StoredText ?? CliStoredText.NotApplicable;
            foreach (ReplayExportItem item in result.Value.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (RequestCodeExportOperation.DestinationRefusal(item.Draft) is string destination)
                {
                    Refuse(report, destination, ReplayDestination.ScopedIpv6Message);
                    return null;
                }
            }

            if (!options.AllowOriginChange && result.Value.Items.Any(item => item.Draft.ChangesOrigin))
            {
                report.Fail(
                    CliExitCodes.InvalidInput,
                    "replay.policy.origin-change",
                    "A request would be exported with its captured content for another origin than the one it was " +
                        "captured or saved for, and origin changes are not allowed; nothing was exported.");
                return null;
            }

            ReplayHttpVersion httpVersion = file != null && !options.HttpVersionSet
                ? file.Content.HttpVersion
                : options.HttpVersion;
            var transport = new ReplayTransportOptions(httpVersion);
            var operation = new RequestCodeExportOperation();
            var items = new List<PreparedCodeItem>(result.Value.Items.Count);
            foreach (ReplayExportItem item in result.Value.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                OperationResult<CodeExport> prepared = await operation.ExecuteAsync(
                    new CodeExportRequest(item.Draft, transport, 0, language, Inline: false),
                    OperationContext.None,
                    cancellationToken).ConfigureAwait(false);
                if (prepared.Outcome == OperationOutcome.Cancelled)
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                if (!prepared.Succeeded)
                {
                    OperationDiagnostic refusal = prepared.Diagnostics.Count > 0 ? prepared.Diagnostics[0] : null;
                    Refuse(report, refusal?.Code ?? ReplayOperation.RequestInvalidCode, refusal?.Message);
                    return null;
                }

                items.Add(new PreparedCodeItem(item, prepared.Value));
            }

            return new PreparedCode(language, httpVersion, items.AsReadOnly());
        }

        private static void Refuse(CliReport report, string code, string message)
        {
            string words = code switch
            {
                RequestFileCodes.RequestIncomplete =>
                    "A request still has parts that its request file left out (its method, URL, headers or body); " +
                        "supply them before exporting it. Nothing was exported.",
                ReplayDestination.ScopedIpv6Code => ReplayDestination.ScopedIpv6Message,
                CodeExportCodes.Unsupported or CodeExportCodes.HeadBody or CodeExportCodes.BodyTooLarge or
                    ReplayControlHeaders.Code or ReplayOperation.Http2HttpsCode => message + " Nothing was exported.",
                _ => "A request is not valid as code, such as an invalid method, URL, header or body, or a header " +
                    "value that is not ASCII; nothing was exported.",
            };
            report.Fail(CliExitCodes.InvalidInput, code, words);
        }

        private static IReadOnlyList<CliStagedFile> Export(
            PreparedCode prepared,
            CliOutputFolder output,
            CliReport report,
            CancellationToken cancellationToken)
        {
            HeadlessStorage.Configure(output.WorkPath);
            bool anyBody = false;
            int id = 0;
            foreach (PreparedCodeItem item in prepared.Items)
            {
                cancellationToken.ThrowIfCancellationRequested();
                id++;
                CodeExport export = item.Export;

                CodeBodyFile bodyFile = null;
                if (!export.Body.IsEmpty)
                {
                    output.WriteFile(BodyOf(id), stream => stream.Write(export.Body.Span));
                    bodyFile = new CodeBodyFile(id);
                    anyBody = true;
                }

                output.WriteFile(
                    CodeOf(id, prepared.Language),
                    stream => RequestCodeRenderer.Write(export, bodyFile, stream, cancellationToken));
                report.Code.Programs.Add(new CliCodeProgram(
                    id,
                    item.Item.DeviceId,
                    item.Item.RequestNumber,
                    export.Body.Length,
                    prepared.HttpVersion,
                    RequestFileWriter.Recognize(item.Item.Draft)));
            }

            var files = new List<CliStagedFile>
            {
                new("summary", SummaryPath, CliJson.SerializeCodeSummary(report)),
                new("code", CodePath, null),
            };
            if (anyBody)
            {
                files.Add(new CliStagedFile("bodies", BodiesPath, null));
            }

            return files;
        }

        private sealed record PreparedCode(
            CodeLanguage Language, ReplayHttpVersion HttpVersion, IReadOnlyList<PreparedCodeItem> Items);

        private sealed record PreparedCodeItem(ReplayExportItem Item, CodeExport Export);
    }

    internal sealed class CliCodeReport
    {
        internal CliCodeReport(CliReplay options, CodeLanguage language, CliLimits limits)
        {
            Options = options ?? CliReplay.Default;
            Language = language;
            Limits = limits;
        }

        internal CliReplay Options { get; }

        internal CodeLanguage Language { get; }

        internal CliLimits Limits { get; }

        internal string InputKind { get; set; }

        internal string InputSha256 { get; set; }

        internal StoredTextSummary StoredText { get; set; }

        internal List<CliCodeProgram> Programs { get; } = new();
    }

    internal sealed record CliCodeProgram(
        int Id,
        string DeviceId,
        long? RequestNumber,
        long BodyBytes,
        ReplayHttpVersion HttpVersion,
        RequestFileRecognized Recognized);
}