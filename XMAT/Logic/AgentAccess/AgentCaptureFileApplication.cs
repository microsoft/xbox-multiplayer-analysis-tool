// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using XMAT.SharedInterfaces;

namespace XMAT.AgentAccess
{
    internal sealed class AgentCaptureFileApplication(
        AgentRuntime runtime, ICaptureQueries sources, ICaptureFiles files,
        ICaptureFileExports exports, Func<bool> accepting,
        ICaptureFileInputs inputs = null, ICaptureFileLoads loads = null, ICaptureSazImports imports = null,
        ICaptureHarImports harImports = null, ICaptureEtlImports etlImports = null,
        ICaptureReadonlySources readonlySources = null)
    {
        private readonly object _gate = new();
        private readonly Dictionary<AgentSession, int> _running = new();

        internal async Task<Guid> OpenPathAsync(
            AgentSession session, string path, Guid? expectedLoadedSourceId, string idempotencyKey, CancellationToken cancellationToken)
        {
            DemandAccepting();
            runtime.Demand(session, new AgentPermission(AgentCapability.CaptureLoad, AgentScope.Application));
            var hash = AgentOperationDescriptor.Hash(new { path, expectedLoadedSourceId });
            var replay = runtime.FindReplay(session, idempotencyKey, "capture.open_readonly", hash);
            if (replay.HasValue)
                return replay.Value;
            if (readonlySources == null || loads == null)
                throw new AgentAccessException(AgentAccessError.UnsupportedOperation);
            var kind = Path.GetExtension(path)?.ToLowerInvariant() switch
            {
                ".xmatcap" => CaptureInputKind.CaptureDatabase,
                ".saz" => CaptureInputKind.FiddlerSaz,
                ".etl" => CaptureInputKind.NetworkTraceEtl,
                _ => throw new AgentAccessException(AgentAccessError.InvalidPath)
            };
            var input = await AgentLocalFileRequests.InputAsync(runtime, session, inputs, path, kind, cancellationToken);
            var requirements = new[]
            {
                new AgentPermission(AgentCapability.CaptureLoad, AgentScope.Application),
                new AgentPermission(AgentCapability.FileRead, AgentScope.InputFile(input.Id))
            };
            runtime.Demand(session, requirements);
            var state = await loads.GetStateAsync(cancellationToken);
            if (state.LoadedSourceId != expectedLoadedSourceId)
                throw new AgentAccessException(AgentAccessError.SourceChanged);
            var descriptor = new AgentOperationDescriptor("capture.open_readonly", requirements,
                AgentOperationEffects.StateChange | AgentOperationEffects.HumanOwnedResource, hash,
                Localization.GetLocalizedString("AGENT_OPEN_READONLY_WARNING", input.FileName, input.Kind, input.Length, input.Sha256));
            cancellationToken.ThrowIfCancellationRequested();
            return runtime.Submit(session, descriptor, idempotencyKey, async context =>
            {
                var limits = runtime.GetResponseLimits(session);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(limits.QueryTimeoutSeconds));
                try
                {
                    var receipt = await readonlySources.OpenInputAsync(input.Id, state, limits.MaximumQueryResultBytes, token =>
                    {
                        token.ThrowIfCancellationRequested();
                        DemandAccepting();
                        runtime.Demand(session, requirements);
                        return Task.CompletedTask;
                    }, timeout.Token);
                    return AgentJson.Encode(receipt);
                }
                catch (CaptureFileException exception) { throw AgentFileErrors.Translate(exception); }
                catch (QueryException exception) { throw QueryFailure(exception); }
                catch (OperationCanceledException) when (!context.CancellationToken.IsCancellationRequested)
                { throw new AgentAccessException(AgentAccessError.QueryTimeout); }
            }, async token =>
            {
                if (await loads.GetStateAsync(token) != state)
                    return false;
                await ValidateInputAsync(session, input.Id, token);
                return true;
            });
        }

        internal async Task<Guid> LoadPathAsync(
            AgentSession session, string path, Guid? expectedLoadedSourceId, string idempotencyKey, CancellationToken cancellationToken)
        {
            DemandAccepting();
            runtime.Demand(session, new AgentPermission(AgentCapability.CaptureLoad, AgentScope.Application));
            var hash = AgentOperationDescriptor.Hash(new { path, expectedLoadedSourceId });
            var replay = runtime.FindReplay(session, idempotencyKey, "capture.load_file", hash);
            if (replay.HasValue)
                return replay.Value;
            var input = await AgentLocalFileRequests.InputAsync(runtime, session, inputs, path, CaptureInputKind.CaptureDatabase, cancellationToken);
            return await LoadAsync(session, input.Id, expectedLoadedSourceId, idempotencyKey, cancellationToken, hash);
        }

        internal async Task<Guid> ImportPathAsync(
            AgentSession session,
            string path,
            Guid sourceId,
            string idempotencyKey,
            CaptureInputKind kind,
            CancellationToken cancellationToken)
        {
            DemandAccepting();
            runtime.Demand(session, new AgentPermission(AgentCapability.CaptureImport, AgentScope.Source(sourceId)));
            string action = ImportAction(kind);
            var hash = AgentOperationDescriptor.Hash(new { path, sourceId });
            var replay = runtime.FindReplay(session, idempotencyKey, action, hash);
            if (replay.HasValue)
                return replay.Value;
            var input = await AgentLocalFileRequests.InputAsync(
                runtime,
                session,
                inputs,
                path,
                kind,
                cancellationToken);
            return await ImportAsync(session, input.Id, sourceId, idempotencyKey, kind, cancellationToken, hash);
        }

        internal Task<Guid> ImportSazAsync(
            AgentSession session, Guid inputId, Guid sourceId, string idempotencyKey, CancellationToken cancellationToken) =>
            ImportAsync(
                session,
                inputId,
                sourceId,
                idempotencyKey,
                CaptureInputKind.FiddlerSaz,
                cancellationToken);

        internal Task<Guid> ImportHarAsync(
            AgentSession session,
            Guid inputId,
            Guid sourceId,
            string idempotencyKey,
            CancellationToken cancellationToken) =>
            ImportAsync(session, inputId, sourceId, idempotencyKey, CaptureInputKind.Har, cancellationToken);

        internal Task<Guid> ImportEtlAsync(
            AgentSession session, Guid inputId, Guid sourceId, string idempotencyKey, CancellationToken cancellationToken) =>
            ImportAsync(
                session,
                inputId,
                sourceId,
                idempotencyKey,
                CaptureInputKind.NetworkTraceEtl,
                cancellationToken);

        private async Task<Guid> ImportAsync(
            AgentSession session, Guid inputId, Guid sourceId, string idempotencyKey, CaptureInputKind kind,
            CancellationToken cancellationToken,
            string requestHash = null)
        {
            ICaptureFileImports service = kind switch
            {
                CaptureInputKind.FiddlerSaz => imports,
                CaptureInputKind.Har => harImports,
                CaptureInputKind.NetworkTraceEtl => etlImports,
                _ => null,
            };
            string action = ImportAction(kind);
            DemandAccepting();
            var requirements = new[]
            {
                new AgentPermission(AgentCapability.CaptureImport, AgentScope.Source(sourceId)),
                new AgentPermission(AgentCapability.FileRead, AgentScope.InputFile(inputId))
            };
            runtime.Demand(session, requirements);
            var hash = requestHash ?? AgentOperationDescriptor.Hash(new { inputId, sourceId });
            var replay = runtime.FindReplay(session, idempotencyKey, action, hash);
            if (replay.HasValue)
                return replay.Value;
            if (service == null || inputs == null)
                throw new AgentAccessException(AgentAccessError.UnsupportedOperation);
            var input = inputs.GetInputs().SingleOrDefault(item => item.Id == inputId);
            if (input?.Kind != kind)
                throw new AgentAccessException(AgentAccessError.InvalidPath);
            await ValidateInputAsync(session, inputId, cancellationToken);
            CaptureImportTarget target;
            try
            { target = await service.GetTargetAsync(input.FileName, cancellationToken); }
            catch (QueryException exception) { throw QueryFailure(exception); }
            catch (CaptureFileException exception) { throw FileError(exception); }
            if (target.SourceId != sourceId)
                throw new AgentAccessException(AgentAccessError.SourceChanged);
            var descriptor = new AgentOperationDescriptor(action, requirements,
                AgentOperationEffects.StateChange | AgentOperationEffects.HumanOwnedResource |
                    (runtime.Policy == null || target.ReplacesStoredRows ? AgentOperationEffects.DataDeletion : AgentOperationEffects.None),
                hash,
                Localization.GetLocalizedString(
                    kind switch
                    {
                        CaptureInputKind.NetworkTraceEtl => "ETL_IMPORT_APPROVAL",
                        CaptureInputKind.Har => "AGENT_HAR_IMPORT_APPROVAL",
                        _ => "AGENT_SAZ_IMPORT_APPROVAL",
                    },
                    input.FileName,
                    input.Length,
                    input.Sha256,
                    sourceId,
                    target.DeviceName,
                    target.CaptureId?.ToString() ?? "-"));
            DemandAccepting();
            runtime.Demand(session, requirements);
            cancellationToken.ThrowIfCancellationRequested();
            return runtime.Submit(session, descriptor, idempotencyKey, async context =>
            {
                DemandAccepting();
                runtime.Demand(session, requirements);
                var limits = runtime.GetResponseLimits(session);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(limits.QueryTimeoutSeconds));
                try
                {
                    var receipt = await service.ImportInputAsync(inputId, target, limits.MaximumQueryResultBytes, token =>
                    {
                        token.ThrowIfCancellationRequested();
                        DemandAccepting();
                        runtime.Demand(session, requirements);
                        return Task.CompletedTask;
                    }, deadline.Token);
                    return AgentJson.Encode(new
                    {
                        inputId,
                        inputHash = input.Sha256,
                        receipt.SourceId,
                        receipt.CaptureId,
                        receipt.DeviceName,
                        receipt.RecordCount,
                        receipt.AddedContext,
                        receipt.Published,
                        receipt.ViewsNotified,
                        receipt.HarPagesDropped,
                        receipt.HarNormalizedEntries,
                        receipt.HarTimingUnavailableEntries,
                        receipt.HarSkippedWebSocketEntries,
                        sourceGrantsAdded = false,
                        existingSourceGrantsCoverImportedData = true,
                        selectedTabChanged = false
                    });
                }

                catch (CaptureFileException exception) { throw FileError(exception); }
                catch (QueryException exception) { throw QueryFailure(exception); }
                catch (OperationCanceledException) when (!context.CancellationToken.IsCancellationRequested)
                { throw new AgentAccessException(AgentAccessError.QueryTimeout); }
            }, async token =>
            {
                try
                {
                    if (await service.GetTargetAsync(input.FileName, token) != target)
                        return false;
                    await ValidateInputAsync(session, inputId, token);
                    return true;
                }
                catch (QueryException) { return false; }
                catch (AgentAccessException exception) when (exception.Error == AgentAccessError.SourceChanged)
                { return false; }
            });
        }

        private static string ImportAction(CaptureInputKind kind) => kind switch
        {
            CaptureInputKind.FiddlerSaz => "capture.import_saz",
            CaptureInputKind.Har => "capture.import_har",
            CaptureInputKind.NetworkTraceEtl => "capture.import_etl",
            _ => throw new AgentAccessException(AgentAccessError.InvalidRequest),
        };

        private static AgentAccessException QueryFailure(QueryException exception) => new(exception.Error switch
        {
            QueryError.SourceBusy => AgentAccessError.OperationUnavailable,
            QueryError.SourceChanged => AgentAccessError.SourceChanged,
            QueryError.ResultLimit => AgentAccessError.LimitExceeded,
            _ => AgentAccessError.ExecutionFailed
        });

        internal async Task<Guid> LoadAsync(
            AgentSession session, Guid inputId, Guid? expectedLoadedSourceId,
            string idempotencyKey, CancellationToken cancellationToken, string requestHash = null)
        {
            DemandAccepting();
            var requirements = new[]
            {
                new AgentPermission(AgentCapability.CaptureLoad, AgentScope.Application),
                new AgentPermission(AgentCapability.FileRead, AgentScope.InputFile(inputId))
            };
            runtime.Demand(session, requirements);
            var hash = requestHash ?? AgentOperationDescriptor.Hash(new { inputId, expectedLoadedSourceId });
            var replay = runtime.FindReplay(session, idempotencyKey, "capture.load_file", hash);
            if (replay.HasValue)
                return replay.Value;
            if (loads == null || inputs == null)
                throw new AgentAccessException(AgentAccessError.UnsupportedOperation);
            var input = inputs.GetInputs().SingleOrDefault(item => item.Id == inputId);
            if (input?.Kind != CaptureInputKind.CaptureDatabase)
                throw new AgentAccessException(AgentAccessError.InvalidPath);
            await ValidateInputAsync(session, inputId, cancellationToken);
            var state = await loads.GetStateAsync(cancellationToken);
            if (state.LoadedSourceId != expectedLoadedSourceId)
                throw new AgentAccessException(AgentAccessError.SourceChanged);
            var descriptor = new AgentOperationDescriptor("capture.load_file", requirements,
                AgentOperationEffects.StateChange | AgentOperationEffects.HumanOwnedResource, hash,
                Localization.GetLocalizedString("AGENT_CAPTURE_LOAD_APPROVAL", input.FileName, input.Length,
                    input.Sha256, expectedLoadedSourceId?.ToString() ?? "-"));
            DemandAccepting();
            runtime.Demand(session, requirements);
            cancellationToken.ThrowIfCancellationRequested();
            return runtime.Submit(session, descriptor, idempotencyKey, async context =>
            {
                DemandAccepting();
                runtime.Demand(session, requirements);
                var limits = runtime.GetResponseLimits(session);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(limits.QueryTimeoutSeconds));
                try
                {
                    var receipt = await loads.LoadInputAsync(inputId, state, limits.MaximumQueryResultBytes, token =>
                    {
                        token.ThrowIfCancellationRequested();
                        DemandAccepting();
                        runtime.Demand(session, requirements);
                        return Task.CompletedTask;
                    }, deadline.Token);
                    return AgentJson.Encode(new
                    {
                        inputId,
                        inputHash = input.Sha256,
                        receipt.SourceId,
                        receipt.AddedContexts,
                        receipt.UpdatedContexts,
                        receipt.Published,
                        receipt.ViewsNotified,
                        sourceGrantsAdded = false,
                        activeDataReplaced = false,
                        selectedTabChanged = false
                    });
                }
                catch (CaptureFileException exception) { throw FileError(exception); }
                catch (QueryException exception)
                {
                    throw new AgentAccessException(exception.Error switch
                    {
                        QueryError.SourceBusy => AgentAccessError.OperationUnavailable,
                        QueryError.SourceChanged => AgentAccessError.SourceChanged,
                        QueryError.ResultLimit => AgentAccessError.LimitExceeded,
                        _ => AgentAccessError.ExecutionFailed
                    });
                }
                catch (OperationCanceledException) when (!context.CancellationToken.IsCancellationRequested)
                { throw new AgentAccessException(AgentAccessError.QueryTimeout); }
            }, async token =>
            {
                if (await loads.GetStateAsync(token) != state)
                    return false;
                try
                { await ValidateInputAsync(session, inputId, token); return true; }
                catch (AgentAccessException exception) when (exception.Error == AgentAccessError.SourceChanged)
                { return false; }
            });
        }

        private async Task ValidateInputAsync(AgentSession session, Guid inputId, CancellationToken cancellationToken)
        {
            var limits = runtime.GetResponseLimits(session);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(limits.QueryTimeoutSeconds));
            try
            { await inputs.ValidateAsync(inputId, limits.MaximumQueryResultBytes, deadline.Token); }
            catch (CaptureFileException exception) { throw FileError(exception); }
            catch (QueryException exception) when (exception.Error == QueryError.ResultLimit)
            { throw new AgentAccessException(AgentAccessError.LimitExceeded); }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            { throw new AgentAccessException(AgentAccessError.QueryTimeout); }
        }

        internal async Task<Guid> SavePathAsync(
            AgentSession session, Guid sourceId, CaptureArchiveFormat format, string path,
            string idempotencyKey, string deviceName, bool overwrite, bool allowLossyHarTimings,
            CancellationToken cancellationToken)
        {
            DemandAccepting();
            runtime.Demand(session, new AgentPermission(AgentCapability.CaptureExport, AgentScope.Source(sourceId)));
            var hash = AgentOperationDescriptor.Hash(
                new { sourceId, format, path, deviceName, overwrite, allowLossyHarTimings });
            var replay = runtime.FindReplay(session, idempotencyKey, "capture.export_file", hash);
            if (replay.HasValue)
                return replay.Value;
            if (!Enum.IsDefined(format))
                throw new AgentAccessException(AgentAccessError.InvalidRequest);
            DemandHarTimingPolicy(format, allowLossyHarTimings);
            var destination = await AgentLocalFileRequests.OutputAsync(runtime, session, exports, path,
                CaptureExtension(format), overwrite, cancellationToken);
            return await SaveAsync(session, sourceId, format, destination.FolderId, destination.FileName, idempotencyKey,
                runtime.DataPolicy.Resolve("device", deviceName), allowLossyHarTimings, cancellationToken,
                destination.Overwrite, hash);
        }

        internal async Task<Guid> SaveAsync(
            AgentSession session, Guid sourceId, CaptureArchiveFormat format,
            Guid folderId, string fileName, string idempotencyKey, string deviceName,
            bool allowLossyHarTimings, CancellationToken cancellationToken,
            FileOverwriteState overwrite = null, string requestHash = null)
        {
            DemandAccepting();
            var requirements = new[]
            {
                new AgentPermission(AgentCapability.RawDataRead, AgentScope.Source(sourceId)),
                new AgentPermission(AgentCapability.CaptureExport, AgentScope.Source(sourceId)),
                new AgentPermission(AgentCapability.FileWrite, AgentScope.ExportFolder(folderId))
            };
            runtime.Demand(session, requirements);
            DemandHarTimingPolicy(format, allowLossyHarTimings);
            if (format == CaptureArchiveFormat.CaptureDatabase && deviceName != null)
                throw new AgentAccessException(AgentAccessError.InvalidRequest);
            var hash = requestHash ?? AgentOperationDescriptor.Hash(
                new { sourceId, format, folderId, fileName, deviceName, allowLossyHarTimings });
            var replay = runtime.FindReplay(session, idempotencyKey, "capture.export_file", hash);
            if (replay.HasValue)
                return replay.Value;
            var source = (await sources.GetSourcesAsync(cancellationToken)).SingleOrDefault(item => item.Id == sourceId);
            if (source == null)
                throw new AgentAccessException(AgentAccessError.UnsupportedOperation);
            var destination = new CaptureFileDestination(folderId, fileName, format, overwrite);
            await ValidateAsync(destination, cancellationToken);
            var folder = exports.GetFolders().Single(item => item.Id == folderId);
            var descriptor = new AgentOperationDescriptor("capture.export_file", requirements,
                AgentOperationEffects.SensitiveDataExport | AgentOperationEffects.StateChange |
                    (overwrite == null ? AgentOperationEffects.None : AgentOperationEffects.FileOverwrite), hash,
                Localization.GetLocalizedString("AGENT_CAPTURE_FILE_SCOPE_APPROVAL", sourceId, source.Kind, format,
                    folder.Path, fileName, deviceName ?? "*", IsSanitized(format)) +
                    (allowLossyHarTimings
                        ? Environment.NewLine + Environment.NewLine +
                            Localization.GetLocalizedString("AGENT_HAR_LOSSY_TIMING_APPROVAL")
                        : string.Empty) +
                    AgentLocalFileRequests.Warning(overwrite),
                confirmationRequired: overwrite != null || allowLossyHarTimings,
                rawLocalOutput: !IsSanitized(format));
            DemandAccepting();
            cancellationToken.ThrowIfCancellationRequested();
            return runtime.Submit(session, descriptor, idempotencyKey, async context =>
            {
                DemandAccepting();
                runtime.Demand(session, requirements);
                var limits = runtime.GetResponseLimits(session);
                lock (_gate)
                {
                    if (_running.GetValueOrDefault(session) >= limits.MaximumQueryResults)
                        throw new AgentAccessException(AgentAccessError.LimitExceeded);
                    _running[session] = _running.GetValueOrDefault(session) + 1;
                }
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
                deadline.CancelAfter(TimeSpan.FromSeconds(limits.QueryTimeoutSeconds));
                try
                {
                    await using var archive = deviceName == null
                        ? await files.CreateArchiveAsync(
                            sourceId,
                            format,
                            limits.MaximumQueryResultBytes,
                            allowLossyHarTimings,
                            deadline.Token)
                        : await files.CreateWebArchiveAsync(
                            sourceId,
                            format,
                            deviceName,
                            limits.MaximumQueryResultBytes,
                            allowLossyHarTimings,
                            deadline.Token);
                    var receipt = archive.Receipt;
                    var length = await exports.SaveCaptureAsync(archive, destination, limits.MaximumQueryResultBytes, token =>
                    {
                        token.ThrowIfCancellationRequested();
                        DemandAccepting();
                        runtime.Demand(session, requirements);
                        return Task.CompletedTask;
                    }, deadline.Token);
                    return AgentJson.Encode(new
                    {
                        sourceId,
                        format,
                        folderId,
                        fileName,
                        length,
                        receipt.CapturedAt,
                        published = true,
                        sanitized = IsSanitized(format),
                        allowLossyHarTimings,
                        receipt.HarTimingCompatibilitySessions,
                        receipt.HarPrivateRequestBodies,
                        receipt.SyntheticHttpVersionSessions,
                        syntheticHttpVersionReason = receipt.SyntheticHttpVersionSessions == 0
                            ? null
                            : "sourceHarVersionUnknown",
                        deviceName = receipt.DeviceName,
                        sanitization = receipt.Sanitization,
                        scope = receipt.DeviceName == null ? "all-source-records" : "exact-device-in-source"
                    });
                }

                catch (CaptureFileException exception) { throw FileError(exception); }
                catch (QueryException exception)
                {
                    throw new AgentAccessException(exception.Error switch
                    {
                        QueryError.SourceBusy => AgentAccessError.OperationUnavailable,
                        QueryError.SourceChanged => AgentAccessError.SourceChanged,
                        QueryError.ResultLimit => AgentAccessError.LimitExceeded,
                        _ => AgentAccessError.ExecutionFailed
                    });
                }
                catch (OperationCanceledException) when (!context.CancellationToken.IsCancellationRequested)
                { throw new AgentAccessException(AgentAccessError.QueryTimeout); }
                finally
                {
                    lock (_gate)
                    {
                        if (--_running[session] == 0)
                            _running.Remove(session);
                    }
                }
            }, async token =>
            {
                if (!(await sources.GetSourcesAsync(token)).Any(item => item.Id == sourceId))
                    return false;
                try
                {
                    await exports.ValidateCaptureAsync(destination, token);
                    return true;
                }
                catch (CaptureFileException) { return false; }
            });
        }

        private static void DemandHarTimingPolicy(CaptureArchiveFormat format, bool allowLossyHarTimings)
        {
            if (allowLossyHarTimings &&
                format is not (CaptureArchiveFormat.Har or CaptureArchiveFormat.SanitizedHar))
            {
                throw new AgentAccessException(AgentAccessError.InvalidRequest);
            }
        }

        private static bool IsSanitized(CaptureArchiveFormat format) =>
            format is CaptureArchiveFormat.SanitizedFiddlerSaz or CaptureArchiveFormat.SanitizedHar;

        private static string CaptureExtension(CaptureArchiveFormat format) => format switch
        {
            CaptureArchiveFormat.CaptureDatabase => ".xmatcap",
            CaptureArchiveFormat.FiddlerSaz or CaptureArchiveFormat.SanitizedFiddlerSaz => ".saz",
            CaptureArchiveFormat.Har or CaptureArchiveFormat.SanitizedHar => ".har",
            _ => throw new AgentAccessException(AgentAccessError.InvalidRequest),
        };

        private async Task ValidateAsync(CaptureFileDestination destination, CancellationToken cancellationToken)
        {
            try
            { await exports.ValidateCaptureAsync(destination, cancellationToken); }
            catch (CaptureFileException exception) { throw FileError(exception); }
        }

        private static AgentAccessException FileError(CaptureFileException exception) => AgentFileErrors.Translate(exception);

        private void DemandAccepting()
        {
            if (!accepting())
                throw new AgentAccessException(AgentAccessError.OperationUnavailable);
        }
    }
}
