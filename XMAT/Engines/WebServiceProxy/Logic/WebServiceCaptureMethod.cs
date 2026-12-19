// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using XMAT.DataAbstractionLayer;
using XMAT.Operations.Analysis;
using XMAT.Operations.Captures;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.WebServiceCapture
{
    public class WebServiceCaptureMethod : ICaptureMethod
    {
        private ICaptureAppModel _captureAppModel;

        public static ICaptureMethod Method { get { return MethodInstance; } }

        internal static readonly WebServiceCaptureMethod MethodInstance = new();

        internal IDataTable WebProxyConnectionsTable { get; private set; }

        public const string TableName = @"WebProxyConnections";
        public const string FieldKey_DeviceName = @"DeviceName";
        public const string FieldKey_RequestNumber = @"RequestNumber";
        public const string FieldKey_ConnectionId = @"ConnectionId";
        public const string FieldKey_RequestTimestamp = @"RequestTimestamp";
        public const string FieldKey_ResponseTimestamp = @"ResponseTimestamp";
        public const string FieldKey_RequestScheme = @"RequestScheme";
        public const string FieldKey_RequestHost = @"RequestHost";
        public const string FieldKey_RequestPort = @"RequestPort";
        public const string FieldKey_RequestMethod = @"RequestMethod";
        public const string FieldKey_RequestPath = @"RequestPath";
        public const string FieldKey_RequestStatus = @"RequestStatus";
        public const string FieldKey_RequestLineAndHeaders = @"RequestLineAndHeaders";
        public const string FieldKey_RequestBody = @"RequestBody";
        public const string FieldKey_ResponseLineAndHeaders = @"ResponseLineAndHeaders";
        public const string FieldKey_ResponseBody = @"ResponseBody";
        public const string FieldKey_ClientIP = @"ClientIP";

        public ICaptureMethodParameters PreferencesModel { get; }

        public void Initialize(ICaptureAppModel appModel)
        {
            InitializeData(appModel);

            if (!WebServiceProxy.Initialize(PublicUtilities.StorageDirectoryPath))
            {
                MessageWindow.Show(@"Failed to initialize WebServiceProxy!");
            }
        }

        internal void InitializeData(ICaptureAppModel appModel)
        {
            _captureAppModel = appModel;
            InitializeDataTables();
        }

        public void Shutdown()
        {
            // Undo only this process's own, unchanged Local PC proxy; never a proxy XMAT did not set.
            if (PcProxyRecovery.Current.RestoreOnShutdown() == RecoveryResult.Failed)
            {
                PublicUtilities.AppLog(LogLevel.ERROR, "Could not restore the Windows proxy settings during shutdown.");
            }
        }

        public bool OwnsDataTable(string tableName)
        {
            return !string.IsNullOrEmpty(tableName) && tableName.Equals(TableName);
        }

        private WebServiceCaptureMethod()
        {
            PreferencesModel = new PreferencesModel();
        }

        private void InitializeDataTables()
        {
            WebProxyConnectionsTable = CreateDataTable(_captureAppModel.ActiveDatabase);
        }

        internal static IDataTable CreateDataTable(IDatabase database) =>
            database.CreateTable(
                TableName,
                WebProxyCaptureSchema.CreateFields());

        public async Task ImportFromFiddlerAsync(string fromFilePath, ICaptureDeviceContext context)
        {
            using (PublicUtilities.BlockingOperation())
            {
                await ImportFromFiddlerAsync(fromFilePath, context, WebProxyConnectionsTable);
            }
        }

        internal async Task ImportFromFiddlerAsync(
            string fromFilePath,
            ICaptureDeviceContext context,
            IDataTable dataTable,
            Action<string> logError = null)
        {
            var captureController = context.CaptureController as WebServiceDeviceCaptureController;

            if (captureController == null)
            {
                throw new InvalidOperationException("WebServiceCaptureMethod does not have a corresponding WebServiceDeviceCaptureController.");
            }

            if (dataTable is not IImportedCaptureTable)
            {
                throw new InvalidOperationException("The capture table does not support atomic imports.");
            }

            captureController.CancelExistingFiddlerImport();

            var imported = await Task.Run(() =>
            {
                var prepared = PrepareFiddlerImport(fromFilePath, captureController, long.MaxValue, CancellationToken.None);
                PersistFiddlerImport(prepared, dataTable, captureController.DeviceName, long.MaxValue, CancellationToken.None);
                return prepared;
            });

            captureController.ApplyImportedCaptures(imported, dataTable);
            NotifyFiddlerImport(captureController, logError);
        }

        internal static WebServiceDeviceCaptureController.ImportedCaptures PrepareFiddlerImport(
            string path, WebServiceDeviceCaptureController controller, long maximumBytes, CancellationToken cancellationToken)
        {
            FiddlerSazImportResult result;
            try
            { result = FiddlerSazHandler.ImportSazFileWithDiagnostics(path, maximumBytes, cancellationToken); }
            catch (FiddlerSazHeaderLimitException exception)
            { throw new InvalidDataException(Localization.GetLocalizedString("WEBCAP_IMPORT_HEADER_LIMIT"), exception); }
            catch (SazArchiveException exception)
            {
                throw new InvalidDataException(Localization.GetLocalizedString(
                    exception.Failure == SazArchiveFailure.Malformed ? "WEBCAP_IMPORT_ARCHIVE_INVALID" :
                        "WEBCAP_IMPORT_ARCHIVE_LIMIT"), exception);
            }
            var connections = result.Records;
            controller?.EnsureRoomForImportedShaping(result.Shaping);
            return new(connections,
                controller?.UpdateFilter(connections.Select(connection => connection.Host).Distinct().ToList()),
                controller?.UpdateFilter(connections.Select(connection => connection.Status).Distinct().ToList()),
                controller?.UpdateFilter(connections.Select(connection => connection.Method).Distinct().ToList()),
                result.SkippedIncompleteFrames, result.SkippedMalformedHeaderLines, result.Source, result.Shaping);
        }

        internal static WebServiceDeviceCaptureController.ImportedCaptures PrepareHarImport(
            string path,
            WebServiceDeviceCaptureController controller,
            long maximumBytes,
            CancellationToken cancellationToken)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
            AnalysisLimits defaults = AnalysisLimits.Default;
            var limits = new AnalysisLimits(
                Math.Min(maximumBytes, defaults.MaxInputBytes),
                Math.Min(maximumBytes, defaults.MaxEntryBytes),
                Math.Min(maximumBytes, defaults.MaxTotalRetainedBytes),
                defaults.MaxRecords);
            try
            {
                using var input = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    64 * 1024,
                    FileOptions.SequentialScan);
                if (input.Length > limits.MaxInputBytes)
                {
                    throw new QueryException(
                        QueryError.ResultLimit,
                        "The HAR input exceeds the approved data limit.");
                }
                HarCaptureReadResult result = HarCaptureReader.Read(input, limits, cancellationToken);
                ProxyConnectionsCollection connections = result.Records;
                return new(
                    connections,
                    controller?.UpdateFilter(connections.Select(connection => connection.Host).Distinct().ToList()),
                    controller?.UpdateFilter(connections.Select(connection => connection.Status).Distinct().ToList()),
                    controller?.UpdateFilter(connections.Select(connection => connection.Method).Distinct().ToList()),
                    Source: new ImportedCaptureSource(Path.GetFullPath(path), SqLtFileIdentity.FromPath(path)),
                    HarPagesDropped: result.PagesDropped,
                    HarNormalizedEntries: result.NormalizedEntries,
                    HarTimingUnavailableEntries: result.TimingUnavailableEntries,
                    HarSkippedWebSocketEntries: result.SkippedWebSocketEntries);
            }
            catch (HarCaptureException exception) when (exception.Failure == HarCaptureFailure.Limit)
            {
                throw new QueryException(
                    QueryError.ResultLimit,
                    "The HAR input exceeds the approved data limit.");
            }
            catch (HarCaptureException exception) when (exception.Failure == HarCaptureFailure.Unsupported)
            {
                throw new CaptureFileException(CaptureFileFailure.UnsupportedVersion);
            }
            catch (HarCaptureException exception)
            {
                throw new InvalidDataException("The HAR input is malformed.", exception);
            }
        }

        internal static void PersistFiddlerImport(
            WebServiceDeviceCaptureController.ImportedCaptures prepared, IDataTable table, string deviceName,
            long maximumBytes, CancellationToken cancellationToken)
        {
            IDataset dataset = table.Dataset;
            IFieldDefinition[] fields;
            using (dataset as IDisposable)
            {
                fields = dataset.FieldDefs.ToArray();
            }

            IEnumerable<object[]> Rows()
            {
                var remaining = maximumBytes;
                foreach (var connection in prepared.Connections)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var row = connection.ToDataTableValues(deviceName, fields);
                    long size = 64;
                    foreach (var value in row)
                        size += value is string text ? Encoding.UTF8.GetByteCount(text) + (long)text.Count(c => c == '"') + 16 : 24;
                    if (size > remaining)
                        throw new QueryException(QueryError.ResultLimit, "The imported rows exceed the approved data limit.");
                    remaining -= size;
                    yield return row;
                }
            }
            var ids = ((IImportedCaptureTable)table).ReplaceImportedRows(
                CaptureTextSource.Literal,
                new FieldValue<string>(FieldKey_DeviceName, deviceName),
                Rows(),
                cancellationToken);
            for (var index = 0; index < prepared.Connections.Count; index++)
                prepared.Connections[index].RecordRowId = ids[index];
        }

        internal static bool NotifyFiddlerImport(WebServiceDeviceCaptureController controller, Action<string> logError = null)
        {
            var notified = true;
            notified &= TryNotifyCaptureReplacement(() => controller.SetImportNotice(HarImportNotice(
                controller.LastImportHarPagesDropped,
                controller.LastImportHarNormalizedEntries,
                controller.LastImportHarTimingUnavailableEntries,
                controller.LastImportHarSkippedWebSocketEntries,
                controller.LastImportSkippedData)), logError);
            foreach (var property in new[]
            {
                nameof(WebServiceDeviceCaptureController.HostFilterList),
                nameof(WebServiceDeviceCaptureController.StatusFilterList),
                nameof(WebServiceDeviceCaptureController.MethodFilterList),
                nameof(WebServiceDeviceCaptureController.ProcessFilter),
                nameof(WebServiceDeviceCaptureController.ShapingStatusText),
                nameof(WebServiceDeviceCaptureController.SelectedConnectionModel),
                nameof(WebServiceDeviceCaptureController.ProxyConnections)
            })
                notified &= TryNotifyCaptureReplacement(() => controller.RaisePropertyChange(property), logError);
            return notified;
        }

        internal static string HarImportNotice(
            bool pagesDropped,
            int normalizedEntries,
            int timingUnavailableEntries,
            int skippedWebSocketEntries,
            bool skippedData)
        {
            var notices = new List<string>();
            if (normalizedEntries != 0 || timingUnavailableEntries != 0 || skippedWebSocketEntries != 0)
            {
                notices.Add(Localization.GetLocalizedString(
                    "HAR_IMPORT_NORMALIZATION_NOTICE",
                    normalizedEntries,
                    timingUnavailableEntries,
                    skippedWebSocketEntries));
            }
            if (pagesDropped)
            {
                notices.Add(Localization.GetLocalizedString("HAR_IMPORT_PAGES_DROPPED"));
            }
            if (notices.Count == 0 && skippedData)
            {
                notices.Add(Localization.GetLocalizedString("WEBCAP_IMPORT_SKIPPED_DATA_NOTICE"));
            }
            return notices.Count == 0 ? null : string.Join(Environment.NewLine, notices);
        }

        private static bool TryNotifyCaptureReplacement(Action notification, Action<string> logError)
        {
            try
            {
                notification();
                return true;
            }
            catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
            {
                string message = $"Failed to notify the capture view after import: {ex}";
                if (logError != null)
                {
                    logError(message);
                }
                else
                {
                    PublicUtilities.AppLog(LogLevel.ERROR, $"Failed to notify the capture view after import: {ex.GetType().Name}");
                }
                return false;
            }
        }
    }
}
