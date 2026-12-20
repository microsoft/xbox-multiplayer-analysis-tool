// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using XMAT.DataAbstractionLayer;
using XMAT.Operations.Processes;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Operations.Captures
{
    internal sealed class ProxyCaptureRecorder : IDisposable
    {
        internal const long MaximumUpdateBytes = 64L * 1024 * 1024;
        internal const long MaximumCaptureBytes = 512L * 1024 * 1024;
        private const string DeviceName = "Proxy capture";

        private readonly object _gate = new();
        private readonly SqliteConnection _connection;
        private readonly Dictionary<int, long> _editEvidenceBytes = new();
        private long _bytes;
        internal long Records { get; private set; }
        internal TaskCompletionSource Failure { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal ProxyCaptureRecorder(string path)
        {
            _connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                // SQLite uses native file APIs; xmat.exe does not opt into long-path handling.
                DataSource = PrivateFolder.NativePath(path),
                Mode = SqliteOpenMode.ReadWriteCreate,
                Pooling = false,
            }.ToString());
            try
            {
                _connection.Open();
                Execute($"PRAGMA user_version={CaptureTextFormat.LiteralUserVersion}");
                Execute(
                    "CREATE TABLE CaptureDevices (id INTEGER PRIMARY KEY, DeviceType INTEGER, DeviceName TEXT, " +
                    "CaptureType INTEGER, NetworkShaping TEXT)");
                Execute(
                    $"CREATE TABLE {WebServiceCaptureMethod.TableName} (id INTEGER PRIMARY KEY," +
                    string.Join(",", WebProxyCaptureSchema.Fields.Select(field =>
                        $"\"{field.Name}\" {(field.ValueType == typeof(long) ? "INTEGER" : "TEXT")}")) + ")");
                Execute($"INSERT INTO CaptureDevices VALUES (1, 0, '{DeviceName}', 0, NULL)");
                using var command = _connection.CreateCommand();
                command.CommandText = "UPDATE CaptureDevices SET DeviceType=$device, CaptureType=$capture";
                command.Parameters.AddWithValue("$device", (long)SharedInterfaces.DeviceType.GenericProxyDevice);
                command.Parameters.AddWithValue("$capture", (long)SharedInterfaces.CaptureType.WebProxy);
                command.ExecuteNonQuery();
            }
            catch
            {
                _connection.Dispose();
                throw;
            }
        }

        internal void Attach(WebServiceProxy proxy)
        {
            proxy.ReceivedSslConnectionRequest += (_, args) =>
                args.AcceptConnection &= RecordRequest(args.Request, args.Timestamp, args.ConnectionID, args.ClientIP);
            proxy.CleartextConnectEstablished += (_, args) =>
                RecordCleartextConnect(args.Request);
            // As in the GUI, web requests are attributed to the capture device so analysis counts them as one console.
            proxy.ReceivedWebRequest += (_, args) =>
            {
                bool recorded = RecordRequest(
                    args.Request,
                    args.Timestamp,
                    args.ConnectionID,
                    DeviceName);
                args.AcceptRequest &= recorded;
                if (recorded)
                {
                    args.Request.BreakpointEditCommitted = evidence =>
                        RecordBreakpointEdit(args.Request, evidence);
                }
            };
            proxy.RequestIntervention += (_, args) =>
                args.CaptureSucceeded &= RecordRequestIntervention(args.Request, args.Intervention);
            proxy.RequestEgressSelected += (_, args) =>
                args.CaptureSucceeded &= RecordRequestEgress(args.Request, args.Egress);
            proxy.RequestEgressCorrected += (_, args) =>
            {
                bool recorded = RecordRequestEgress(args.Request, args.Egress);
                args.CaptureSucceeded &= recorded;
                args.FailureReported |= !recorded;
            };
            // Terminal events also complete streams during shutdown; progress snapshots would double-charge prefixes.
            proxy.ReceivedWebResponse += (_, args) =>
                args.SendResponse &= args.DeferCaptureUntilWrite
                    ? Guard(() => EnsureBudget(ResponseBytes(args.Response)))
                    : RecordResponse(args.Request, args.Response, args.Timestamp, args.CaptureIntervention);
            proxy.BufferedOriginResponseWritten += (_, args) =>
                RecordResponse(args.Request, args.Response, args.Timestamp, args.CaptureIntervention);
            proxy.CompletedSslConnectionRequest += (_, args) => Guard(() =>
            {
                using var command = _connection.CreateCommand();
                command.CommandText = $"UPDATE {WebServiceCaptureMethod.TableName} SET " +
                    $"\"{WebServiceCaptureMethod.FieldKey_ResponseTimestamp}\"=$time, " +
                    $"\"{WebServiceCaptureMethod.FieldKey_RequestStatus}\"='200' WHERE id=$id";
                command.Parameters.AddWithValue("$time", Time(args.Timestamp));
                command.Parameters.AddWithValue("$id", args.Request.RequestNumber);
                command.ExecuteNonQuery();
            });
        }

        internal bool RecordResponse(
            ClientRequest request,
            ServerResponse response,
            DateTime timestamp,
            ResponseIntervention? intervention = null) => Guard(() =>
        {
            byte[] bodyBytes = response.BodyBytes ?? Array.Empty<byte>();
            string headers = response.FirstLineAndHeaders;
            string trailers = response.Trailers.ToString();
            ResponseIntervention sourceIntervention = intervention ??
                (response.Intervention.Kind == ResponseInterventionKind.Unknown
                    ? ResponseIntervention.None
                    : response.Intervention);
            BreakpointEditEvidence editEvidence = request.BreakpointEditEvidence;
            string responseIntervention = BreakpointEditCaptureProjection.InterventionFor(
                editEvidence,
                sourceIntervention).ToStoredValue();
            long responseBytes = ResponseBytes(headers, trailers, bodyBytes);
            CheckBudget(responseBytes);
            string body = Convert.ToBase64String(bodyBytes);
            var fields = new Dictionary<string, object>
            {
                [WebServiceCaptureMethod.FieldKey_ResponseTimestamp] = Time(timestamp),
                [WebServiceCaptureMethod.FieldKey_RequestStatus] = response.Status,
                [WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders] = headers,
                [WebProxyCaptureSchema.ResponseTrailers] = trailers,
                [WebProxyCaptureSchema.ResponseBodyTruncatedAt] = response.CaptureTruncatedAt,
                [WebProxyCaptureSchema.ResponseInterventionField] = responseIntervention,
                [WebServiceCaptureMethod.FieldKey_ResponseBody] = body,
            };
            long evidenceBytes = 0;
            if (editEvidence != null)
            {
                foreach (KeyValuePair<string, string> field in
                    BreakpointEditCaptureProjection.EvidenceFields(editEvidence))
                {
                    fields[field.Key] = field.Value;
                    evidenceBytes += Encoding.UTF8.GetByteCount(
                        field.Value ?? string.Empty);
                }
            }
            UpdateRow(
                request.RequestNumber,
                fields,
                prechargedBytes: responseBytes,
                evidenceBytes: evidenceBytes);
        });

        private bool RecordBreakpointEdit(
            ClientRequest request,
            BreakpointEditEvidence evidence) => Guard(() =>
        {
            if (evidence.Stage != BreakpointStage.Request)
            {
                return;
            }
            var fields = new Dictionary<string, object>();
            long evidenceBytes = 0;
            foreach (KeyValuePair<string, string> field in
                BreakpointEditCaptureProjection.RequestFields(evidence)
                    .Concat(BreakpointEditCaptureProjection.EvidenceFields(evidence)))
            {
                fields[field.Key] = field.Value;
                if (field.Key.StartsWith("Breakpoint", StringComparison.Ordinal))
                {
                    evidenceBytes += Encoding.UTF8.GetByteCount(
                        field.Value ?? string.Empty);
                }
            }
            UpdateRow(
                request.RequestNumber,
                fields,
                evidenceBytes: evidenceBytes);
        });

        private bool RecordRequestIntervention(ClientRequest request, ResponseIntervention intervention) => Guard(() =>
        {
            string value = intervention.ToStoredValue();
            if (string.IsNullOrEmpty(value))
                throw new InvalidOperationException("The reason XMAT ended the request is invalid.");
            using var command = _connection.CreateCommand();
            command.CommandText = $"UPDATE {WebServiceCaptureMethod.TableName} SET " +
                $"\"{WebProxyCaptureSchema.ResponseInterventionField}\"=$intervention WHERE id=$id";
            command.Parameters.AddWithValue("$intervention", value);
            command.Parameters.AddWithValue("$id", request.RequestNumber);
            if (command.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("The ended request's row is missing.");
        });

        private bool RecordCleartextConnect(
            ClientRequest request) => Guard(() =>
        {
            using var command =
                _connection.CreateCommand();
            command.CommandText =
                $"UPDATE {WebServiceCaptureMethod.TableName} SET " +
                $"\"{WebServiceCaptureMethod.FieldKey_RequestScheme}\"=$scheme " +
                $"WHERE id=$id AND " +
                $"\"{WebServiceCaptureMethod.FieldKey_RequestMethod}\"='CONNECT'";
            command.Parameters.AddWithValue(
                "$scheme",
                Uri.UriSchemeHttp);
            command.Parameters.AddWithValue(
                "$id",
                request.RequestNumber);
            if (command.ExecuteNonQuery() != 1)
            {
                throw new InvalidOperationException(
                    "The cleartext CONNECT request's row is missing.");
            }
        });

        private bool RecordRequestEgress(ClientRequest request, EgressProvenance egress) => Guard(() =>
        {
            string value = egress.ToStoredValue();
            if (string.IsNullOrEmpty(value))
            {
                throw new InvalidOperationException("The request egress is invalid.");
            }
            using var command = _connection.CreateCommand();
            command.CommandText = $"UPDATE {WebServiceCaptureMethod.TableName} SET " +
                $"\"{WebProxyCaptureSchema.Egress}\"=$egress WHERE id=$id";
            command.Parameters.AddWithValue("$egress", value);
            command.Parameters.AddWithValue("$id", request.RequestNumber);
            if (command.ExecuteNonQuery() != 1)
            {
                throw new InvalidOperationException("The request row is missing.");
            }
        });

        private void UpdateRow(
            int requestNumber,
            IReadOnlyDictionary<string, object> fields,
            long prechargedBytes = 0,
            long evidenceBytes = 0)
        {
            long bytes = fields.Values
                .OfType<string>()
                .Sum(value => (long)Encoding.UTF8.GetByteCount(value));
            if (bytes > MaximumUpdateBytes)
            {
                throw new InvalidOperationException(
                    "Capture data limit reached.");
            }
            if (_editEvidenceBytes.TryGetValue(
                    requestNumber,
                    out long chargedEvidenceBytes))
            {
                bytes -= Math.Min(
                    evidenceBytes,
                    chargedEvidenceBytes);
            }
            CheckBudget(Math.Max(0, bytes - prechargedBytes));
            using var command = _connection.CreateCommand();
            command.CommandText =
                $"UPDATE {WebServiceCaptureMethod.TableName} SET " +
                string.Join(
                    ",",
                    fields.Keys.Select((name, index) => $"\"{name}\"=$v{index}")) +
                " WHERE id=$id";
            int index = 0;
            foreach (object value in fields.Values)
            {
                command.Parameters.AddWithValue($"$v{index++}", value ?? DBNull.Value);
            }
            command.Parameters.AddWithValue("$id", requestNumber);
            if (command.ExecuteNonQuery() != 1)
            {
                throw new InvalidOperationException("The request row is missing.");
            }
            if (evidenceBytes > 0)
            {
                _editEvidenceBytes[requestNumber] =
                    Math.Max(
                        evidenceBytes,
                        chargedEvidenceBytes);
            }
        }

        private bool RecordRequest(ClientRequest request, DateTime timestamp, int connection, string clientIp) => Guard(() =>
        {
            if (Records >= 100_000)
            {
                throw new InvalidOperationException("Capture record limit reached.");
            }
            byte[] bodyBytes = request.BodyBytes ?? Array.Empty<byte>();
            EnsureBudget(Base64Length(bodyBytes));
            var values = new Dictionary<string, object>
            {
                [WebServiceCaptureMethod.FieldKey_DeviceName] = DeviceName,
                [WebServiceCaptureMethod.FieldKey_RequestNumber] = (long)request.RequestNumber,
                [WebServiceCaptureMethod.FieldKey_ConnectionId] = (long)connection,
                [WebServiceCaptureMethod.FieldKey_RequestTimestamp] = Time(timestamp),
                [WebServiceCaptureMethod.FieldKey_RequestScheme] = request.Scheme,
                [WebServiceCaptureMethod.FieldKey_RequestHost] = request.Host,
                [WebServiceCaptureMethod.FieldKey_RequestPort] = request.Port,
                [WebServiceCaptureMethod.FieldKey_RequestMethod] = request.Method,
                [WebServiceCaptureMethod.FieldKey_RequestPath] = request.Path,
                [WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders] = request.FirstLineAndHeaders,
                [WebServiceCaptureMethod.FieldKey_RequestBody] = Convert.ToBase64String(bodyBytes),
                [WebServiceCaptureMethod.FieldKey_ClientIP] = clientIp,
                [WebProxyCaptureSchema.HeadersUninspectable] = (long)HeaderProvenance.NoKnownLoss,
                [WebProxyCaptureSchema.Egress] = request.Egress.ToStoredValue(),
            };
            object[] fields = WebProxyCaptureSchema.Project(values, ClientProcessInfo.NotRecorded);
            CheckBudget(fields.OfType<string>().Sum(value => (long)Encoding.UTF8.GetByteCount(value)));
            using var command = _connection.CreateCommand();
            command.CommandText = $"INSERT INTO {WebServiceCaptureMethod.TableName} VALUES ($id," +
                string.Join(",", fields.Select((_, index) => $"$v{index}")) + ")";
            command.Parameters.AddWithValue("$id", request.RequestNumber);
            for (int index = 0; index < fields.Length; index++)
            {
                command.Parameters.AddWithValue($"$v{index}", fields[index] ?? DBNull.Value);
            }
            command.ExecuteNonQuery();
            Records++;
        });

        internal void RecordShaping(NetworkShapingMetadata metadata)
        {
            lock (_gate)
            {
                using var command = _connection.CreateCommand();
                command.CommandText = "UPDATE CaptureDevices SET NetworkShaping=$value";
                command.Parameters.AddWithValue("$value", (object)NetworkShapingMetadata.Serialize(metadata) ?? DBNull.Value);
                command.ExecuteNonQuery();
            }
        }

        private bool Guard(Action action)
        {
            lock (_gate)
            {
                if (Failure.Task.IsCompleted)
                {
                    return false;
                }
                try
                {
                    action();
                    return true;
                }
                catch (Exception ex) when (!ExceptionUtilities.IsFatal(ex))
                {
                    Failure.TrySetResult();
                    return false;
                }
            }
        }

        private void CheckBudget(long bytes)
        {
            EnsureBudget(bytes);
            _bytes += bytes;
        }

        // Checks a projected size without reserving it.
        private void EnsureBudget(long bytes)
        {
            if (bytes > MaximumUpdateBytes || _bytes + bytes > MaximumCaptureBytes)
            {
                throw new InvalidOperationException("Capture data limit reached.");
            }
        }

        private static long ResponseBytes(ServerResponse response) => ResponseBytes(
            response.FirstLineAndHeaders, response.Trailers.ToString(), response.BodyBytes ?? Array.Empty<byte>());

        private static long ResponseBytes(string headers, string trailers, byte[] body) =>
            (long)Encoding.UTF8.GetByteCount(headers) + Encoding.UTF8.GetByteCount(trailers) + Base64Length(body);

        private static long Base64Length(byte[] bytes) => (bytes.LongLength + 2) / 3 * 4;

        private void Execute(string sql)
        {
            using var command = _connection.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        private static string Time(DateTime value) => value.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);

        public void Dispose() => _connection.Dispose();
    }
}
