// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using XMAT.DataAbstractionLayer;
using XMAT.Operations.Captures;
using XMAT.Operations.Export;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;

namespace XMAT.ApplicationServices
{
    internal sealed class CaptureFiles(CaptureQueries sources) : ICaptureFiles
    {
        public async Task SaveDesktopAsync(
            Guid sourceId,
            CaptureArchiveFormat format,
            string path,
            bool allowLossyHarTimings = false,
            CancellationToken cancellationToken = default)
        {
            await using var archive = await CreateArchiveAsync(
                sourceId,
                format,
                long.MaxValue,
                allowLossyHarTimings,
                cancellationToken);
            var temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)), $".xmat-{Guid.NewGuid():N}.tmp");
            try
            {
                await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    4096, FileOptions.Asynchronous))
                {
                    await archive.CopyToAsync(file, long.MaxValue, cancellationToken);
                    await file.FlushAsync(cancellationToken);
                }
                cancellationToken.ThrowIfCancellationRequested();
                using (DataAbstractionLayer.LoadedCaptureDatabaseRegistry.AcquireSaveDestination(path))
                {
                    try
                    { File.Move(temporary, path, overwrite: true); }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        throw new DataAbstractionLayer.CaptureSaveException(
                            DataAbstractionLayer.CaptureSaveFailure.DestinationLocked, exception);
                    }
                }
            }
            finally { File.Delete(temporary); }
        }

        public Task<ICaptureArchive> CreateArchiveAsync(
            Guid sourceId, CaptureArchiveFormat format, long maximumBytes,
            bool allowLossyHarTimings = false, CancellationToken cancellationToken = default)
        {
            DemandHarTimingPolicy(format, allowLossyHarTimings);
            return format == CaptureArchiveFormat.CaptureDatabase
                ? sources.ReadSourceAsync<ICaptureArchive>(sourceId, database =>
                    StageAsync(sourceId, format, null, maximumBytes, path =>
                    {
                        try
                        {
                            ((ICaptureDatabaseBackup)database).SaveToFile(path, maximumBytes, cancellationToken);
                        }
                        catch (CaptureSaveException exception) when (exception.InnerException is CaptureBackupLimitException)
                        {
                            throw new QueryException(QueryError.ResultLimit, "The capture archive exceeds the approved output limit.");
                        }
                        return new ArchiveWriteSummary();
                    }, cancellationToken), cancellationToken)
                : CreateWebArchiveAsync(
                    sourceId,
                    format,
                    null,
                    maximumBytes,
                    allowLossyHarTimings,
                    cancellationToken);
        }

        public Task<ICaptureArchive> CreateWebArchiveAsync(
            Guid sourceId, CaptureArchiveFormat format, string deviceName, long maximumBytes,
            bool allowLossyHarTimings = false,
            CancellationToken cancellationToken = default)
        {
            DemandHarTimingPolicy(format, allowLossyHarTimings);
            return sources.ReadSourceAsync<ICaptureArchive>(sourceId, database =>
            {
                if (format is not (
                        CaptureArchiveFormat.FiddlerSaz or
                        CaptureArchiveFormat.SanitizedFiddlerSaz or
                        CaptureArchiveFormat.Har or
                        CaptureArchiveFormat.SanitizedHar) ||
                    deviceName != null && (string.IsNullOrWhiteSpace(deviceName) || deviceName.Length > 255))
                    throw new CaptureFileException(CaptureFileFailure.InvalidPath);
                var dataset = database switch
                {
                    IDatabase writable => writable.TableByName(WebServiceCaptureMethod.TableName)?.Dataset,
                    IReadonlyDatabase loaded => loaded.TableByName(WebServiceCaptureMethod.TableName)?.Dataset,
                    _ => null
                } ?? throw new CaptureFileException(CaptureFileFailure.Unavailable);
                bool sanitized =
                    format is CaptureArchiveFormat.SanitizedFiddlerSaz or CaptureArchiveFormat.SanitizedHar;
                if (sanitized && CaptureTextSource.Of(dataset).Semantics != CaptureTextSemantics.Literal)
                    throw new CaptureFileException(CaptureFileFailure.InvalidCapture);
                if (dataset is not IRawCaptureDataset rawDataset)
                    throw new CaptureFileException(CaptureFileFailure.Unavailable);
                var devices = database switch
                {
                    IDatabase writable when writable.TableNames().Contains("CaptureDevices") =>
                        writable.TableByName("CaptureDevices").Dataset,
                    IReadonlyDatabase loaded when loaded.TableNames().Contains("CaptureDevices") =>
                        loaded.TableByName("CaptureDevices").Dataset,
                    _ => null
                };
                using var deviceDataset = devices as IDisposable;
                if (devices != null && devices is not IRawCaptureDataset)
                    throw new CaptureFileException(CaptureFileFailure.Unavailable);
                var deviceRows = devices is IRawCaptureDataset rawDevices
                    ? devices.DataRecords.Select(record => new RawExportRow(default, record.RowId, 0,
                        CaptureRawValues.Read(record, rawDevices.Columns))).ToArray()
                    : [];
                return StageAsync(sourceId, format, deviceName, maximumBytes, path =>
                {
                    CaptureExportFormat exportFormat = format switch
                    {
                        CaptureArchiveFormat.FiddlerSaz => CaptureExportFormat.Saz,
                        CaptureArchiveFormat.SanitizedFiddlerSaz => CaptureExportFormat.SanitizedSaz,
                        CaptureArchiveFormat.Har => CaptureExportFormat.Har,
                        CaptureArchiveFormat.SanitizedHar => CaptureExportFormat.SanitizedHar,
                        _ => throw new CaptureFileException(CaptureFileFailure.InvalidPath),
                    };
                    using ICaptureExportWriter writer = CaptureExportFormats.IsHar(exportFormat)
                        ? ExportCaptureSessionsOperation.CreateHarWriter(
                            path,
                            exportFormat,
                            allowLossyHarTimings
                                ? HarTimingPolicy.ZeroPlaceholder
                                : HarTimingPolicy.PreserveOrRefuse)
                        : ExportCaptureSessionsOperation.CreateSazWriter(
                            path,
                            sanitized,
                            expectedRows: 1,
                            deviceRows);
                    var records = deviceName == null ? dataset.DataRecords : dataset.DataRecordsWhen(
                        new FieldValue<string>(WebServiceCaptureMethod.FieldKey_DeviceName, deviceName));
                    foreach (var record in records)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        HarCaptureReader.MetadataFacts harFacts;
                        var harReference = new HarCaptureReader.MetadataReference(
                            WebProxyCaptureSchema.ReadHarMetadata(record));
                        try
                        {
                            harFacts = harReference.GetFacts();
                        }
                        catch (HarCaptureException exception)
                        {
                            if (exception.Failure == HarCaptureFailure.Limit)
                            {
                                throw new QueryException(
                                    QueryError.ResultLimit,
                                    "Stored HAR metadata exceeds the approved data limit.");
                            }
                            throw new CaptureFileException(CaptureFileFailure.InvalidCapture);
                        }
                        if (exportFormat is CaptureExportFormat.Saz or CaptureExportFormat.SanitizedSaz &&
                            harFacts.HasUnavailableResponse)
                        {
                            continue;
                        }
                        writer.Write(new RawExportRow(default, record.RowId, 0,
                            CaptureRawValues.Read(record, rawDataset.Columns), harReference), cancellationToken);
                    }
                    ExportWriteSummary written = writer.Complete(cancellationToken);
                    SanitizedExportSummary summary = written.Sanitization;
                    CaptureSanitization sanitization = summary == null
                        ? null
                        : new CaptureSanitization(
                            summary.Sessions,
                            summary.RedactedValues,
                            summary.OmittedBodies,
                            summary.OmittedHeaders,
                            summary.WorkBudgetOmissions);
                    return new ArchiveWriteSummary(
                        sanitization,
                        written.HarTimingCompatibilitySessions,
                        written.HarPrivateRequestBodies,
                        written.SyntheticHttpVersionSessions);
                }, cancellationToken);
            }, cancellationToken);
        }

        public Task<ICaptureArchive> CreateSazArchiveAsync(
            Guid sourceId, CaptureArchiveFormat format, string deviceName, long maximumBytes,
            CancellationToken cancellationToken = default) =>
            CreateWebArchiveAsync(
                sourceId,
                format,
                deviceName,
                maximumBytes,
                allowLossyHarTimings: false,
                cancellationToken: cancellationToken);

        private static async Task<ICaptureArchive> StageAsync(
            Guid sourceId, CaptureArchiveFormat format, string deviceName, long maximumBytes,
            Func<string, ArchiveWriteSummary> serialize, CancellationToken cancellationToken)
        {
            if (!Enum.IsDefined(format) || maximumBytes <= 0)
                throw new CaptureFileException(CaptureFileFailure.InvalidPath);
            var directory = Path.Combine(Path.GetTempPath(), $"XMAT.CaptureExport.{Guid.NewGuid():N}");
            string extension = format switch
            {
                CaptureArchiveFormat.CaptureDatabase => ".xmatcap",
                CaptureArchiveFormat.FiddlerSaz or CaptureArchiveFormat.SanitizedFiddlerSaz => ".saz",
                CaptureArchiveFormat.Har or CaptureArchiveFormat.SanitizedHar => ".har",
                _ => throw new CaptureFileException(CaptureFileFailure.InvalidPath),
            };
            var path = Path.Join(directory, "capture" + extension);
            var published = false;
            try
            {
                var capturedAt = DateTimeOffset.UtcNow;
                ArchiveWriteSummary summary = await Task.Run(() =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    Directory.CreateDirectory(directory);
                    var result = serialize(path);
                    cancellationToken.ThrowIfCancellationRequested();
                    return result;
                }, cancellationToken);
                var length = new FileInfo(path).Length;
                if (length > maximumBytes)
                    throw new QueryException(QueryError.ResultLimit, "The capture archive exceeds the approved output limit.");
                var archive = new Archive(directory, path, new(
                    sourceId,
                    format,
                    capturedAt,
                    length,
                    deviceName,
                    summary.Sanitization,
                    summary.HarTimingCompatibilitySessions,
                    summary.HarPrivateRequestBodies,
                    summary.SyntheticHttpVersionSessions));
                published = true;
                return archive;
            }
            finally
            {
                if (!published)
                    await Task.Run(() =>
                    {
                        if (Directory.Exists(directory))
                            Directory.Delete(directory, recursive: true);
                    }, CancellationToken.None);
            }
        }

        private sealed record ArchiveWriteSummary(
            CaptureSanitization Sanitization = null,
            int HarTimingCompatibilitySessions = 0,
            int HarPrivateRequestBodies = 0,
            int SyntheticHttpVersionSessions = 0);

        private static void DemandHarTimingPolicy(CaptureArchiveFormat format, bool allowLossyHarTimings)
        {
            if (allowLossyHarTimings &&
                format is not (CaptureArchiveFormat.Har or CaptureArchiveFormat.SanitizedHar))
            {
                throw new CaptureFileException(CaptureFileFailure.InvalidPath);
            }
        }

        private sealed class Archive(string directory, string path, CaptureArchiveReceipt receipt) : ICaptureArchive
        {
            private readonly FileStream _source = new(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                4096, FileOptions.Asynchronous);
            public CaptureArchiveReceipt Receipt { get; } = receipt;
            public async Task CopyToAsync(Stream destination, long maximumBytes, CancellationToken cancellationToken = default)
            {
                if (Receipt.Length > maximumBytes)
                    throw new QueryException(QueryError.ResultLimit, "The capture archive exceeds the approved output limit.");
                _source.Position = 0;
                var buffer = new byte[65536];
                long total = 0;
                int read;
                while ((read = await _source.ReadAsync(buffer, cancellationToken)) != 0)
                {
                    total += read;
                    if (total > maximumBytes)
                        throw new QueryException(QueryError.ResultLimit, "The capture archive exceeds the approved output limit.");
                    await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
            }
            public async ValueTask DisposeAsync()
            {
                await _source.DisposeAsync();
                await Task.Run(() => Directory.Delete(directory, recursive: true));
            }
        }
    }
}
