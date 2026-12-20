// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Text;
using XMAT.ApplicationServices;
using XMAT.DataAbstractionLayer;
using XMAT.Operations.Captures;
using XMAT.Operations.Export;
using XMAT.Operations.Processes;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;

namespace XMAT.Tests
{
    // One representative stored-session composition shared by core, CLI, Agent and UI acceptance tests.
    internal static class AnalysisInterpretationTestData
    {
        internal const string Device = "interpretation-device";
        internal const string Secret = "ANALYSIS_INTERPRETATION_PRIVATE_CANARY";
        internal const long Ordinary = 1;
        internal const long Mock = 2;
        internal const long Terminal = 3;
        internal const long Unknown = 4;
        internal const long ManagedFirst = 5;
        internal const long ManagedSecond = 6;

        internal static readonly Guid RuleId = Guid.Parse("11111111-2222-3333-4444-555555555555");
        internal static readonly Guid ManagedSendId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
        private static readonly ResponseInterventionKind[] Kinds =
        [
            ResponseInterventionKind.None,
            ResponseInterventionKind.AutoResponder,
            ResponseInterventionKind.ProxyGenerated,
            ResponseInterventionKind.AutoResponderMiss,
            ResponseInterventionKind.AutoResponderDrop,
            ResponseInterventionKind.AutoResponderReset,
            ResponseInterventionKind.BreakpointAborted,
            ResponseInterventionKind.BreakpointExpired,
            ResponseInterventionKind.BreakpointLimit,
            ResponseInterventionKind.BreakpointRevoked,
            ResponseInterventionKind.ManagedReplayRefused,
            ResponseInterventionKind.BreakpointEdited,
            ResponseInterventionKind.Unknown,
        ];

        internal static CaptureAnalysisInterpretation ExpectedAll { get; } = Interpretation(
            selected: 6,
            converted: 5,
            skipped: 1,
            measured: 5,
            missing: 1,
            managedSessions: 2,
            distinctSends: 1,
            selectedCounts: new()
            {
                [ResponseInterventionKind.None] = 3,
                [ResponseInterventionKind.AutoResponder] = 1,
                [ResponseInterventionKind.BreakpointAborted] = 1,
                [ResponseInterventionKind.Unknown] = 1,
            },
            measuredCounts: new()
            {
                [ResponseInterventionKind.None] = 3,
                [ResponseInterventionKind.AutoResponder] = 1,
                [ResponseInterventionKind.Unknown] = 1,
            },
            missingCounts: new() { [ResponseInterventionKind.BreakpointAborted] = 1 });

        internal static CaptureAnalysisInterpretation ExpectedSelected { get; } = Interpretation(
            selected: 4,
            converted: 3,
            skipped: 1,
            measured: 3,
            missing: 1,
            managedSessions: 0,
            distinctSends: 0,
            selectedCounts: new()
            {
                [ResponseInterventionKind.None] = 1,
                [ResponseInterventionKind.AutoResponder] = 1,
                [ResponseInterventionKind.BreakpointAborted] = 1,
                [ResponseInterventionKind.Unknown] = 1,
            },
            measuredCounts: new()
            {
                [ResponseInterventionKind.None] = 1,
                [ResponseInterventionKind.AutoResponder] = 1,
                [ResponseInterventionKind.Unknown] = 1,
            },
            missingCounts: new() { [ResponseInterventionKind.BreakpointAborted] = 1 });

        internal static SqLtDatabase CreateDatabase()
        {
            var database = new SqLtDatabase();
            database.Initialize();
            IDataTable table = database.CreateTable(
                WebServiceCaptureMethod.TableName, WebProxyCaptureSchema.CreateFields());
            foreach (Dictionary<string, object> values in Rows())
                table.AddRow(WebProxyCaptureSchema.Project(values, ClientProcessInfo.NotRecorded));
            CaptureDatabaseSchema.CreateDevices(database).AddRow(
                (long)DeviceType.GenericProxyDevice, Device, (long)CaptureType.WebProxy, string.Empty);
            return database;
        }

        internal static IReadOnlyList<IDataRecord> SelectedRecords(IDatabase database) =>
            database.TableByName(WebServiceCaptureMethod.TableName).Dataset.DataRecords
                .Where(record => record.Int(WebServiceCaptureMethod.FieldKey_RequestNumber) <= Unknown)
                .ToArray();

        internal static string WriteXmatcap(string directory, string fileName)
        {
            string path = Path.Join(directory, fileName);
            using SqLtDatabase database = CreateDatabase();
            database.SaveToFile(path);
            return path;
        }

        internal static string WriteSaz(string directory, string fileName)
        {
            string path = Path.Join(directory, fileName);
            using SqLtDatabase database = CreateDatabase();
            IDataRecord[] records = database.TableByName(WebServiceCaptureMethod.TableName).Dataset.DataRecords.ToArray();
            using ICaptureExportWriter writer = FiddlerSazHandler.CreateExportWriter(path, false, records.Length);
            foreach (IDataRecord record in records)
            {
                Dictionary<string, object> values = WebProxyCaptureSchema.Fields.ToDictionary(
                    field => field.Name,
                    field => field.ValueType == typeof(string)
                        ? (object)(record.Str(field.Name) ?? string.Empty)
                        : record.Int(field.Name),
                    StringComparer.Ordinal);
                writer.Write(
                    new RawExportRow(
                        new CaptureRowKey(Guid.Empty, 0, record.RowId, 1),
                        record.RowId,
                        1,
                        values),
                    CancellationToken.None);
            }
            writer.Complete(CancellationToken.None);
            return path;
        }

        private static IEnumerable<Dictionary<string, object>> Rows()
        {
            DateTime start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            yield return Row(Ordinary, start, 0, ResponseIntervention.None);
            yield return Row(Mock, start.AddSeconds(1), 50, ResponseIntervention.ForAutoResponder(RuleId), status: 203);
            yield return Row(
                Terminal, start.AddSeconds(2), null,
                new ResponseIntervention(ResponseInterventionKind.BreakpointAborted), status: 0);
            yield return Row(
                Unknown, start.AddSeconds(3), 30, ResponseIntervention.Unknown,
                storedIntervention: "auto-responder:" + Secret);
            yield return Row(
                ManagedFirst, start.AddSeconds(4), 40, ResponseIntervention.None,
                managed: new ManagedReplayProvenance(ManagedSendId, 0));
            yield return Row(
                ManagedSecond, start.AddSeconds(5), 60, ResponseIntervention.None,
                managed: new ManagedReplayProvenance(ManagedSendId, 1));
        }

        private static Dictionary<string, object> Row(
            long number,
            DateTime request,
            int? elapsedMilliseconds,
            ResponseIntervention intervention,
            int status = 200,
            string storedIntervention = null,
            ManagedReplayProvenance? managed = null)
        {
            string responseTime = elapsedMilliseconds.HasValue
                ? request.AddMilliseconds(elapsedMilliseconds.Value).ToString("o")
                : string.Empty;
            string responseHead = elapsedMilliseconds.HasValue
                ? $"HTTP/1.1 {status} Test\r\nContent-Length: 0\r\n\r\n"
                : string.Empty;
            return new()
            {
                [WebServiceCaptureMethod.FieldKey_DeviceName] = Device,
                [WebServiceCaptureMethod.FieldKey_RequestNumber] = number,
                [WebServiceCaptureMethod.FieldKey_ConnectionId] = number,
                [WebServiceCaptureMethod.FieldKey_RequestTimestamp] = request.ToString("o"),
                [WebServiceCaptureMethod.FieldKey_ResponseTimestamp] = responseTime,
                [WebServiceCaptureMethod.FieldKey_RequestScheme] = "https",
                [WebServiceCaptureMethod.FieldKey_RequestHost] = "api.xboxlive.com",
                [WebServiceCaptureMethod.FieldKey_RequestPort] = "443",
                [WebServiceCaptureMethod.FieldKey_RequestMethod] = "GET",
                [WebServiceCaptureMethod.FieldKey_RequestPath] =
                    "/users/xuid(123)/analysis/" + number.ToString(CultureInfo.InvariantCulture),
                [WebServiceCaptureMethod.FieldKey_RequestStatus] =
                    status == 0 ? string.Empty : status.ToString(CultureInfo.InvariantCulture),
                [WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders] =
                    "GET / HTTP/1.1\r\nHost: api.xboxlive.com\r\nx-xbl-api-build-version: adk\r\n" +
                    "Authorization: Bearer " + Secret + "\r\n\r\n",
                [WebServiceCaptureMethod.FieldKey_RequestBody] =
                    Convert.ToBase64String(Encoding.UTF8.GetBytes(Secret)),
                [WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders] = responseHead,
                [WebServiceCaptureMethod.FieldKey_ResponseBody] = string.Empty,
                [WebServiceCaptureMethod.FieldKey_ClientIP] = "10.0.0.1",
                [WebProxyCaptureSchema.ResponseInterventionField] =
                    storedIntervention ?? intervention.ToStoredValue(),
                [WebProxyCaptureSchema.HeadersUninspectable] = (long)HeaderProvenance.NoKnownLoss,
                [WebProxyCaptureSchema.ManagedReplay] = managed?.ToStoredValue(),
            };
        }

        private static CaptureAnalysisInterpretation Interpretation(
            long selected,
            long converted,
            long skipped,
            long measured,
            long missing,
            long managedSessions,
            long distinctSends,
            Dictionary<ResponseInterventionKind, long> selectedCounts,
            Dictionary<ResponseInterventionKind, long> measuredCounts,
            Dictionary<ResponseInterventionKind, long> missingCounts)
        {
            CaptureAnalysisInterventionCount[] Counts(IReadOnlyDictionary<ResponseInterventionKind, long> values) =>
                Kinds
                    .Select(kind => new CaptureAnalysisInterventionCount(
                        kind.ToString(), values.GetValueOrDefault(kind)))
                    .ToArray();
            return new(
                selected,
                Counts(selectedCounts),
                converted,
                skipped,
                new("capturedElapsedTime", measured, missing, Counts(measuredCounts), Counts(missingCounts)),
                managedSessions,
                distinctSends,
                "none");
        }
    }
}
