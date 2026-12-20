// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;

namespace XMAT.DataAbstractionLayer
{
    internal enum SqLtSchemaFailure
    {
        Invalid,
        NotXmat,
        Unsupported,
        Limit,
        Sidecar,
        UnsupportedLocation,
        WriteAheadLog,
        UnsupportedVersion,
    }

    internal sealed class SqLtSchemaException : Exception
    {
        internal SqLtSchemaException(
            SqLtSchemaFailure failure,
            Exception innerException = null)
            : base(
                failure switch
                {
                    SqLtSchemaFailure.Limit =>
                        "The capture database schema exceeds a supported safety limit.",
                    SqLtSchemaFailure.Sidecar =>
                        "The capture database has SQLite journal or write-ahead log files next to it.",
                    SqLtSchemaFailure.UnsupportedLocation =>
                        "The capture database's location has no normalized path and cannot be opened safely.",
                    SqLtSchemaFailure.WriteAheadLog =>
                        "The capture database uses write-ahead logging.",
                    SqLtSchemaFailure.UnsupportedVersion =>
                        SqLtSchemaProfile.UnsupportedVersionMessage,
                    SqLtSchemaFailure.NotXmat =>
                        "The database is not a native XMAT capture.",
                    _ => "The capture database schema is unsupported or invalid.",
                },
                innerException)
        {
            Failure = failure;
        }

        internal SqLtSchemaFailure Failure { get; }
    }

    internal enum SqLtDeclaredType
    {
        None,
        Text,
        Integer,
    }

    internal sealed record SqLtSchemaColumn(
        string Name,
        SqLtDeclaredType DeclaredType)
    {
        internal Type RuntimeType =>
            DeclaredType == SqLtDeclaredType.Integer
                ? typeof(long)
                : typeof(string);
    }

    internal sealed record SqLtValidatedTable(
        string CanonicalName,
        string SqliteName,
        int RootPage,
        IReadOnlyList<SqLtSchemaColumn> Columns);

    internal sealed class SqLtValidatedSchema
    {
        internal SqLtValidatedSchema(
            IReadOnlyDictionary<string, SqLtValidatedTable> tables,
            CaptureTextSemantics textSemantics)
        {
            Tables = tables;
            TextSemantics = textSemantics;
        }

        internal IReadOnlyDictionary<string, SqLtValidatedTable> Tables { get; }

        internal CaptureTextSemantics TextSemantics { get; }
    }

    internal sealed record SqLtExpectedColumn(
        string Name,
        SqLtDeclaredType DeclaredType);

    internal sealed record SqLtExpectedTable(
        string Name,
        IReadOnlyList<SqLtExpectedColumn> RequiredColumns);

    internal sealed class SqLtSchemaProfile
    {
        internal const string UnsupportedVersionMessage =
            "The SQLite file has an unsupported user_version value. XMAT accepts only 0 or 1.";

        internal const int MaxSchemaRecords = 16;
        internal const int MaxSchemaRecordBytes = 64 * 1024;
        internal const int MaxTotalSchemaBytes = 256 * 1024;
        internal const int MaxSchemaPagesVisited = 512;
        internal const int MaxSchemaTreeDepth = 16;
        internal const int MaxOverflowPagesPerRecord = 256;
        internal const int MaxCellsPerSchemaPage = 256;
        internal const int MaxExtensionColumns = 64;
        internal const int MaxIdentifierCharacters = 128;
        internal const int MaxDdlBytes = 64 * 1024;
        internal const int MaxSqlLength = 64 * 1024;
        internal const int MaxColumns = 81;
        internal const int MaxExpressionDepth = 16;
        internal const int CliMaxDatabaseBytes = 512 * 1024 * 1024;
        internal const int SqliteRowOverheadBytes = 1024 * 1024;

        private SqLtSchemaProfile(
            IReadOnlyCollection<string> requiredTables,
            IReadOnlyCollection<string> materializedTables,
            long? maxDatabaseBytes,
            int? maxValueBytes)
        {
            RequiredTables = new HashSet<string>(
                requiredTables,
                StringComparer.Ordinal);
            MaterializedTables = new HashSet<string>(
                materializedTables,
                StringComparer.Ordinal);
            MaxDatabaseBytes = maxDatabaseBytes;
            MaxValueBytes = maxValueBytes;
        }

        internal IReadOnlySet<string> RequiredTables { get; }

        internal IReadOnlySet<string> MaterializedTables { get; }

        internal long? MaxDatabaseBytes { get; }

        internal int? MaxValueBytes { get; }

        internal static IReadOnlyDictionary<string, SqLtExpectedTable> KnownTables { get; } =
            new Dictionary<string, SqLtExpectedTable>(
                StringComparer.OrdinalIgnoreCase)
            {
                ["CaptureDevices"] = Table(
                    "CaptureDevices",
                    Integer("DeviceType"),
                    Text("DeviceName"),
                    Integer("CaptureType")),
                ["WebProxyConnections"] = Table(
                    "WebProxyConnections",
                    Text("DeviceName"),
                    Integer("RequestNumber"),
                    Integer("ConnectionId"),
                    Text("RequestTimestamp"),
                    Text("ResponseTimestamp"),
                    Text("RequestScheme"),
                    Text("RequestHost"),
                    Text("RequestPort"),
                    Text("RequestMethod"),
                    Text("RequestPath"),
                    Text("RequestStatus"),
                    Text("RequestLineAndHeaders"),
                    Text("RequestBody"),
                    Text("ResponseLineAndHeaders"),
                    Text("ResponseBody"),
                    Text("ClientIP")),
                ["NetworkTracePackets"] = Table(
                    "NetworkTracePackets",
                    Text("DeviceName"),
                    Integer("ProcessId"),
                    Integer("ThreadId"),
                    Text("Timestamp"),
                    Text("MediaType"),
                    Integer("StartPacket"),
                    Integer("EndPacket"),
                    Integer("Fragment"),
                    Integer("Send"),
                    Integer("Receive"),
                    Text("Payload")),
            };

        private static IReadOnlyDictionary<
            string,
            SqLtExpectedColumn>
            WebProxyOptionalColumns { get; } =
                new Dictionary<
                    string,
                    SqLtExpectedColumn>(
                    StringComparer.OrdinalIgnoreCase)
                {
                    [WebProxyCaptureSchema
                        .ClientProcessName] =
                        Text(
                            WebProxyCaptureSchema
                                .ClientProcessName),
                    [WebProxyCaptureSchema
                        .ClientProcessId] =
                        Integer(
                            WebProxyCaptureSchema
                                .ClientProcessId),
                    [WebProxyCaptureSchema
                        .ClientProcessStartTime] =
                        Text(
                            WebProxyCaptureSchema
                                .ClientProcessStartTime),
                    [WebProxyCaptureSchema
                        .ClientProcessStatus] =
                        Text(
                            WebProxyCaptureSchema
                                .ClientProcessStatus),
                    [WebProxyCaptureSchema.ResponseTrailers] = Text(WebProxyCaptureSchema.ResponseTrailers),
                    [WebProxyCaptureSchema.ResponseBodyTruncatedAt] =
                        Integer(WebProxyCaptureSchema.ResponseBodyTruncatedAt),
                    [WebProxyCaptureSchema.ResponseInterventionField] =
                        Text(WebProxyCaptureSchema.ResponseInterventionField),
                    [WebProxyCaptureSchema.HeadersUninspectable] =
                        Integer(WebProxyCaptureSchema.HeadersUninspectable),
                    [WebProxyCaptureSchema.ManagedReplay] = Text(WebProxyCaptureSchema.ManagedReplay),
                    [WebProxyCaptureSchema.Egress] = Text(WebProxyCaptureSchema.Egress),
                    [WebProxyCaptureSchema.HarMetadata] = Text(WebProxyCaptureSchema.HarMetadata),
                    [WebProxyCaptureSchema.BreakpointEditStage] =
                        Text(WebProxyCaptureSchema.BreakpointEditStage),
                    [WebProxyCaptureSchema.BreakpointEditActor] =
                        Text(WebProxyCaptureSchema.BreakpointEditActor),
                    [WebProxyCaptureSchema.BreakpointEditProvenance] =
                        Text(WebProxyCaptureSchema.BreakpointEditProvenance),
                    [WebProxyCaptureSchema.BreakpointOriginalRequestMethod] =
                        Text(WebProxyCaptureSchema.BreakpointOriginalRequestMethod),
                    [WebProxyCaptureSchema.BreakpointEffectiveRequestMethod] =
                        Text(WebProxyCaptureSchema.BreakpointEffectiveRequestMethod),
                    [WebProxyCaptureSchema.BreakpointOriginalRequestTarget] =
                        Text(WebProxyCaptureSchema.BreakpointOriginalRequestTarget),
                    [WebProxyCaptureSchema.BreakpointEffectiveRequestTarget] =
                        Text(WebProxyCaptureSchema.BreakpointEffectiveRequestTarget),
                    [WebProxyCaptureSchema.BreakpointOriginalRequestHeaders] =
                        Text(WebProxyCaptureSchema.BreakpointOriginalRequestHeaders),
                    [WebProxyCaptureSchema.BreakpointEffectiveRequestHeaders] =
                        Text(WebProxyCaptureSchema.BreakpointEffectiveRequestHeaders),
                    [WebProxyCaptureSchema.BreakpointOriginalRequestBody] =
                        Text(WebProxyCaptureSchema.BreakpointOriginalRequestBody),
                    [WebProxyCaptureSchema.BreakpointEffectiveRequestBody] =
                        Text(WebProxyCaptureSchema.BreakpointEffectiveRequestBody),
                    [WebProxyCaptureSchema.BreakpointOriginalResponseStatus] =
                        Text(WebProxyCaptureSchema.BreakpointOriginalResponseStatus),
                    [WebProxyCaptureSchema.BreakpointEffectiveResponseStatus] =
                        Text(WebProxyCaptureSchema.BreakpointEffectiveResponseStatus),
                    [WebProxyCaptureSchema.BreakpointOriginalResponseReason] =
                        Text(WebProxyCaptureSchema.BreakpointOriginalResponseReason),
                    [WebProxyCaptureSchema.BreakpointEffectiveResponseReason] =
                        Text(WebProxyCaptureSchema.BreakpointEffectiveResponseReason),
                    [WebProxyCaptureSchema.BreakpointOriginalResponseHeaders] =
                        Text(WebProxyCaptureSchema.BreakpointOriginalResponseHeaders),
                    [WebProxyCaptureSchema.BreakpointEffectiveResponseHeaders] =
                        Text(WebProxyCaptureSchema.BreakpointEffectiveResponseHeaders),
                    [WebProxyCaptureSchema.BreakpointOriginalResponseTrailers] =
                        Text(WebProxyCaptureSchema.BreakpointOriginalResponseTrailers),
                    [WebProxyCaptureSchema.BreakpointEffectiveResponseTrailers] =
                        Text(WebProxyCaptureSchema.BreakpointEffectiveResponseTrailers),
                    [WebProxyCaptureSchema.BreakpointOriginalResponseBody] =
                        Text(WebProxyCaptureSchema.BreakpointOriginalResponseBody),
                    [WebProxyCaptureSchema.BreakpointEffectiveResponseBody] =
                        Text(WebProxyCaptureSchema.BreakpointEffectiveResponseBody),
                };

        // The profile of a capture opened in XMAT: it needs only CaptureDevices, reads every known table, and has
        // no size limit of its own.
        internal static SqLtSchemaProfile CreateGui() =>
            new(
                new[] { "CaptureDevices" },
                KnownTables.Keys.ToArray(),
                null,
                null);

        // The CLI profile at the default database size (512 MiB).
        internal static SqLtSchemaProfile CreateCli(long maxRecordBytes) =>
            CreateCli(
                CliMaxDatabaseBytes,
                maxRecordBytes);

        // The CLI profile of xmat analyze: the database may be as large as the input limit (--max-input-mib), and
        // SQLite's value limit (SQLITE_LIMIT_LENGTH, read back after it is set) is the record limit (--max-record-mib)
        // plus SQLite's row overhead.
        internal static SqLtSchemaProfile CreateCli(
            long maxDatabaseBytes,
            long maxRecordBytes)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(
                maxDatabaseBytes);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(
                maxRecordBytes);
            ArgumentOutOfRangeException.ThrowIfGreaterThan(
                maxRecordBytes,
                (long)int.MaxValue -
                    SqliteRowOverheadBytes);

            return new SqLtSchemaProfile(
                new[]
                {
                    "CaptureDevices",
                    "WebProxyConnections",
                },
                new[]
                {
                    "CaptureDevices",
                    "WebProxyConnections",
                },
                maxDatabaseBytes,
                checked(
                    (int)maxRecordBytes +
                    SqliteRowOverheadBytes));
        }

        // The mark operation validates every known table that is present, but materializes none.
        internal static SqLtSchemaProfile CreateRepair(
            long maxDatabaseBytes)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(
                maxDatabaseBytes);
            return new SqLtSchemaProfile(
                new[] { "CaptureDevices" },
                Array.Empty<string>(),
                maxDatabaseBytes,
                null);
        }

        internal static SqLtExpectedTable GetKnownTable(string name)
        {
            return name != null &&
                KnownTables.TryGetValue(name, out SqLtExpectedTable table)
                    ? table
                    : null;
        }

        internal static SqLtExpectedColumn GetKnownOptionalColumn(string tableName, string columnName)
        {
            if (!string.Equals(tableName, "WebProxyConnections", StringComparison.OrdinalIgnoreCase) ||
                columnName == null)
            {
                return null;
            }
            WebProxyOptionalColumns.TryGetValue(columnName, out SqLtExpectedColumn column);
            return column;
        }

        private static SqLtExpectedTable Table(
            string name,
            params SqLtExpectedColumn[] columns) =>
            new(name, columns);

        private static SqLtExpectedColumn Text(string name) =>
            new(name, SqLtDeclaredType.Text);

        private static SqLtExpectedColumn Integer(string name) =>
            new(name, SqLtDeclaredType.Integer);
    }
}
