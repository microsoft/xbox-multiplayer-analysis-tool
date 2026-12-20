// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using XMAT.Operations;
using XMAT.Operations.Replay;
using XMAT.Operations.Storage;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;

namespace XMAT.AgentAccess
{
    internal sealed partial class AgentDataApplication
    {
        internal const string ExportRequestCodeKind = "replay.export_code";

        private const int MaxRecordFields = 64;
        private const int MaxRecordPageBytes = 1024 * 1024;
        private const int MaxRecordTextBytes = 1024 * 1024;
        private const int RecordChunkBytes = 64 * 1024;
        private const long MaxRecordBodyChars = 4L * ((RequestCodeExportOperation.MaxInlineBodyBytes + 2) / 3);

        private static readonly UTF8Encoding StrictRecordText =
            new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        [TestSeam]
        internal Action<string> BeforeCodePublication { get; set; }

        internal async Task<Guid> ExportRequestCodePathAsync(
            AgentSession session,
            JsonElement request,
            string language,
            string outputPath,
            string idempotencyKey,
            CancellationToken cancellationToken)
        {
            DemandAccepting();
            if (Runtime.Policy == null || FileExports == null)
                throw new AgentAccessException(AgentAccessError.UnsupportedOperation);
            Runtime.Demand(session);
            if (!RequestCodeExportOperation.TryParse(language, out CodeLanguage parsed) ||
                request.ValueKind != JsonValueKind.Object || string.IsNullOrWhiteSpace(idempotencyKey) ||
                idempotencyKey.Length > 128)
                throw new AgentAccessException(AgentAccessError.InvalidRequest);
            CodeLanguageFeatures features = RequestCodeExportOperation.Features(parsed);
            if (!PrivateFolderPublisher.IsPlainPath(outputPath) ||
                !Path.GetExtension(outputPath).Equals(features.Extension, StringComparison.OrdinalIgnoreCase))
                throw new AgentAccessException(AgentAccessError.InvalidPath);

            string keyed =
                Convert.ToHexString(HMACSHA256.HashData(_cursorKey, Encoding.UTF8.GetBytes(request.GetRawText())));
            string hash = AgentOperationDescriptor.Hash(new { request = keyed, language = features.Name, outputPath });
            Guid? replay = Runtime.FindReplay(session, idempotencyKey, ExportRequestCodeKind, hash);
            if (replay.HasValue)
                return replay.Value;

            CodeSource source = await ReadCodeSourceAsync(session, request, cancellationToken);
            var exportRequest = new CodeExportRequest(
                source.Draft, new ReplayTransportOptions(source.HttpVersion), 0, parsed);
            OperationResult<CodeExport> prepared = await new RequestCodeExportOperation().ExecuteAsync(
                exportRequest, OperationContext.None, cancellationToken);
            if (prepared.Outcome == OperationOutcome.Cancelled)
                throw new OperationCanceledException(cancellationToken);
            if (!prepared.Succeeded)
            {
                string code = (prepared.Diagnostics.Count > 0 ? prepared.Diagnostics[0].Code : null) ??
                    ReplayOperation.RequestInvalidCode;
                throw code == CodeExportCodes.BodyTooLarge
                    ? new AgentAccessException(AgentAccessError.LimitExceeded)
                    : CodeRefusal(
                        code,
                        code == CodeExportCodes.Unsupported
                            ? RequestCodeExportOperation.Unsupported(exportRequest)
                            : null);
            }

            CodeExport export = prepared.Value;
            byte[] program;
            using (var rendered = new MemoryStream())
            {
                RequestCodeRenderer.Write(export, null, rendered, cancellationToken);
                program = rendered.ToArray();
            }

            CaptureLocalDestination destination = await AgentLocalFileRequests.OutputAsync(
                Runtime, session, FileExports, outputPath, features.Extension, overwrite: false,
                cancellationToken: cancellationToken);
            ExportFolderDescriptor folder =
                FileExports.GetFolders().SingleOrDefault(item => item.Id == destination.FolderId) ??
                    throw new AgentAccessException(AgentAccessError.SourceChanged);
            string admitted = Path.Join(folder.Path, destination.FileName);
            PreviewProjected record = source.Record;
            var permissions = new List<AgentPermission>();
            if (record != null)
                permissions.AddRange([Summary(record.SourceId), Raw(record.SourceId), CaptureExport(record.SourceId)]);
            permissions.Add(
                new AgentPermission(AgentCapability.FileWrite, AgentScope.ExportFolder(destination.FolderId)));
            AgentPermission[] requirements = permissions.ToArray();
            Runtime.Demand(session, requirements);
            string httpVersion = ReplayTransportOptions.VersionName(export.HttpVersion);
            var descriptor = new AgentOperationDescriptor(
                ExportRequestCodeKind,
                requirements,
                AgentOperationEffects.StateChange | AgentOperationEffects.SensitiveDataExport,
                hash,
                Localization.GetLocalizedString(
                    "AGENT_CODE_EXPORT_APPROVAL",
                    features.Name,
                    admitted,
                    export.Body.Length,
                    features.Runtime,
                    features.MinimumVersion,
                    httpVersion,
                    record == null
                        ? Localization.GetLocalizedString("AGENT_CODE_EXPORT_SOURCE_CANDIDATE")
                        : Localization.GetLocalizedString(
                            "AGENT_CODE_EXPORT_SOURCE_RECORD", record.RowOffset, record.ResultId, record.SourceId)),
                confirmationRequired: true,
                rawLocalOutput: true);
            DemandAccepting();
            cancellationToken.ThrowIfCancellationRequested();
            return Runtime.Submit(session, descriptor, idempotencyKey, async context =>
            {
                DemandCodeAuthority(session, requirements, record);
                BeforeCodePublication?.Invoke(admitted);
                AgentLimits limits = Runtime.GetResponseLimits(session);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(limits.QueryTimeoutSeconds));
                long length;
                try
                {
                    length = await FileExports.SaveCodeAsync(program, destination, features.Extension, token =>
                    {
                        token.ThrowIfCancellationRequested();
                        DemandCodeAuthority(session, requirements, record);
                        return Task.CompletedTask;
                    }, deadline.Token);
                }
                catch (CaptureFileException exception) when (exception.Failure is CaptureFileFailure.FolderChanged or
                    CaptureFileFailure.InvalidPath or CaptureFileFailure.DestinationExists or
                    CaptureFileFailure.InputChanged or CaptureFileFailure.ProtectedSource)
                {
                    throw new AgentAccessException(AgentAccessError.SourceChanged);
                }
                catch (CaptureFileException exception)
                {
                    throw AgentFileErrors.Translate(exception);
                }
                catch (OperationCanceledException) when (!context.CancellationToken.IsCancellationRequested)
                {
                    throw new AgentAccessException(AgentAccessError.QueryTimeout);
                }

                return AgentJson.Encode(new
                {
                    bodyBytes = (long)export.Body.Length,
                    fileName = destination.FileName,
                    folderId = destination.FolderId,
                    httpVersion,
                    language = features.Name,
                    length,
                    minimumVersion = features.MinimumVersion,
                    published = true,
                    runtime = features.Runtime,
                });
            }, async token =>
            {
                try
                {
                    DemandCodeAuthority(session, requirements, record);
                    await FileExports.ValidateCodeAsync(destination, features.Extension, token);
                    return true;
                }
                catch (Exception exception) when (exception is CaptureFileException or AgentAccessException)
                {
                    return false;
                }
            });
        }

        private void DemandCodeAuthority(AgentSession session, AgentPermission[] requirements, PreviewProjected record)
        {
            DemandAccepting();
            Runtime.Demand(session, requirements);
            if (record == null)
                return;
            if (Runtime.DataPolicy.Redacts)
                throw new AgentAccessException(AgentAccessError.PermissionDenied);
            CheckProjectedRecord(session, record);
        }

        private async Task<CodeSource> ReadCodeSourceAsync(
            AgentSession session, JsonElement request, CancellationToken cancellationToken)
        {
            CodeRequestRead read = new PreviewReader(cancellationToken).ReadCode(request);
            if (read.Raw)
                throw CodeRefusal(CodeExportCodes.Unsupported, CodeUnsupported.Raw);
            if (read.Record is PreviewProjected record)
            {
                if (Runtime.DataPolicy.Redacts)
                    throw new AgentAccessException(AgentAccessError.PermissionDenied);
                Runtime.Demand(session, Summary(record.SourceId), Raw(record.SourceId), CaptureExport(record.SourceId));
                CheckProjectedRecord(session, record);
                RequestReplayDraft draft = await ReadRecordDraftAsync(session, record, cancellationToken);
                return new CodeSource(draft, read.HttpVersion, record);
            }

            PreviewRequest candidate = await ResolveIncludesAsync(
                new PreviewRequest(read.Parsed, null, null, ReplayOptions.Default, false, read.HttpVersion, null),
                cancellationToken);
            if (candidate.Parsed.Code is string unresolved)
                throw CodeRefusal(unresolved, null);
            return new CodeSource(candidate.Parsed.Draft, read.HttpVersion, null);
        }

        private async Task<RequestReplayDraft> ReadRecordDraftAsync(
            AgentSession session, PreviewProjected projected, CancellationToken cancellationToken)
        {
            Entry entry = GetEntry(session, projected.ResultId);
            await EnsureRawAsync(session, entry);
            using IDisposable lease = Use(entry, true);
            using var reading =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, entry.RawCancellation.Token);
            CaptureRecordSummary summary = entry.Result.Records[projected.RowOffset];
            var target = new CaptureDetailTarget(CaptureDetailKind.Record, summary.RecordId);
            QueryExecutionOptions options = Options(Runtime.GetResponseLimits(session));
            try
            {
                QueryPage page = await entry.Result.Details.ReadPageAsync(
                    target, 0, MaxRecordFields, MaxRecordPageBytes, options, reading.Token);
                var fields = new Dictionary<string, QueryRow>(StringComparer.Ordinal);
                foreach (QueryRow row in page.Rows)
                {
                    if (row.Cells.Count == 2 && row.Cells[0].Value is string name)
                        fields[name] = row;
                }

                async Task<string> TextAsync(string name, long maximum)
                {
                    if (!fields.TryGetValue(name, out QueryRow row) || row.Cells[1].Kind == QueryValueKind.Null)
                        return string.Empty;
                    QueryCell cell = row.Cells[1];
                    if (cell.Kind != QueryValueKind.Text)
                        throw new AgentAccessException(AgentAccessError.InvalidRequest);
                    if (cell.ByteLength > maximum)
                        throw new AgentAccessException(AgentAccessError.LimitExceeded);
                    if (!cell.IsTruncated && cell.Value is string complete)
                        return complete;
                    using var bytes = new MemoryStream();
                    while (true)
                    {
                        QueryValueChunk chunk = await entry.Result.Details.ReadValueAsync(
                            target, row.Ordinal, 1, bytes.Length, RecordChunkBytes, options, reading.Token);
                        if (chunk.TotalBytes > maximum)
                            throw new AgentAccessException(AgentAccessError.LimitExceeded);
                        bytes.Write(chunk.Bytes);
                        if (!chunk.HasMore)
                            break;
                        if (chunk.Bytes.Length == 0)
                            throw new AgentAccessException(AgentAccessError.SourceChanged);
                    }

                    return StrictRecordText.GetString(bytes.GetBuffer(), 0, checked((int)bytes.Length));
                }

                string scheme = await TextAsync(WebServiceCaptureMethod.FieldKey_RequestScheme, MaxRecordTextBytes);
                string host = await TextAsync(WebServiceCaptureMethod.FieldKey_RequestHost, MaxRecordTextBytes);
                string port = await TextAsync(WebServiceCaptureMethod.FieldKey_RequestPort, MaxRecordTextBytes);
                string method = await TextAsync(WebServiceCaptureMethod.FieldKey_RequestMethod, MaxRecordTextBytes);
                string path = await TextAsync(WebServiceCaptureMethod.FieldKey_RequestPath, MaxRecordTextBytes);
                string head =
                    await TextAsync(WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders, MaxRecordTextBytes);
                string encoded = await TextAsync(WebServiceCaptureMethod.FieldKey_RequestBody, MaxRecordBodyChars);
                byte[] body = Convert.FromBase64String(encoded);
                var capture = new ProxyConnectionModel(
                    summary.RecordId, string.Empty, DateTime.MinValue, TimeSpan.Zero, scheme, string.Empty, method,
                    path, head, body, string.Empty, Array.Empty<byte>(), string.Empty);
                capture.SetImportedAuthority(host, port);
                if (!RequestReplayDraft.CanReplay(capture))
                    throw new AgentAccessException(AgentAccessError.InvalidRequest);
                RequestReplayDraft draft = RequestReplayDraft.FromCapture(capture, 0, reading.Token);
                Runtime.Demand(session, Summary(projected.SourceId), Raw(projected.SourceId));
                DemandAccepting();
                return draft;
            }
            catch (Exception exception) when (exception is FormatException or DecoderFallbackException)
            {
                throw new AgentAccessException(AgentAccessError.InvalidRequest);
            }
            catch (Exception exception) when (exception is CaptureDataException or QueryException or
                ObjectDisposedException or ArgumentException)
            {
                throw DetailFailure(exception);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new AgentAccessException(AgentAccessError.QueryTimeout);
            }
        }

        private static AgentAccessException CodeRefusal(string code, CodeUnsupported? reason) =>
            new(AgentAccessError.InvalidRequest, reason is CodeUnsupported unsupported
                ? AgentJson.Encode(new
                {
                    error = AgentAccessError.InvalidRequest,
                    code,
                    reason = JsonNamingPolicy.CamelCase.ConvertName(unsupported.ToString()),
                })
                : AgentJson.Encode(new { error = AgentAccessError.InvalidRequest, code }));

        private static AgentPermission CaptureExport(Guid sourceId) =>
            new(AgentCapability.CaptureExport, AgentScope.Source(sourceId));

        private sealed record CodeSource(
            RequestReplayDraft Draft, ReplayHttpVersion HttpVersion, PreviewProjected Record);

        private sealed record CodeRequestRead(
            PreviewParsed Parsed, bool Raw, PreviewProjected Record, ReplayHttpVersion HttpVersion);

        private sealed partial class PreviewReader
        {
            internal CodeRequestRead ReadCode(JsonElement value)
            {
                try
                {
                    Dictionary<string, JsonElement> members =
                        Members(value, "candidate", "projectedRecord", "httpVersion");
                    JsonElement? candidate = Optional(members, "candidate");
                    JsonElement? reference = Optional(members, "projectedRecord");
                    if (candidate.HasValue == reference.HasValue)
                        throw Invalid();
                    ReplayHttpVersion version = ReplayHttpVersion.Auto;
                    if (Optional(members, "httpVersion") is JsonElement asked &&
                        !ReplayTransportOptions.TryParseVersion(ReadText(asked), out version))
                        throw Invalid();
                    if (reference is JsonElement record)
                        return new CodeRequestRead(null, false, Projected(record), version);
                    Dictionary<string, JsonElement> kinds = Members(candidate.Value, "parsed", "raw");
                    JsonElement? composed = Optional(kinds, "parsed");
                    JsonElement? prepared = Optional(kinds, "raw");
                    if (composed.HasValue == prepared.HasValue)
                        throw Invalid();
                    if (prepared is JsonElement raw)
                    {
                        _ = Raw(raw);
                        return new CodeRequestRead(null, true, null, version);
                    }

                    return new CodeRequestRead(Parsed(composed.Value), false, null, version);
                }
                catch (InvalidOperationException exception) when (exception is not AgentAccessException)
                {
                    throw Invalid();
                }
            }
        }
    }
}