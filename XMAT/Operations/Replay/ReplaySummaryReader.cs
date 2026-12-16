// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Operations.Replay
{
    internal enum ReplaySummaryFailure
    {
        // Malformed, duplicate, missing, out-of-vocabulary, or contradictory data.
        Invalid,

        Unsupported,

        LimitExceeded,
    }

    // Why a replay summary was refused, as a fixed code: never the input's text, its position or a parser's message.
    internal sealed class ReplaySummaryException : Exception
    {
        internal ReplaySummaryException(ReplaySummaryFailure failure)
            : base("The replay summary was refused.")
        {
            Failure = failure;
        }

        internal ReplaySummaryFailure Failure { get; }

        // replay.summary.invalid or replay.summary.unsupported; null for a limit, which has no code of its own.
        internal string Code => Failure switch
        {
            ReplaySummaryFailure.Invalid => ReplaySummaryReader.InvalidCode,
            ReplaySummaryFailure.Unsupported => ReplaySummaryReader.UnsupportedCode,
            _ => null,
        };
    }

    internal sealed record ReplaySummaryDocument(string Command, IReadOnlyList<ReplayResultRow> Rows, long RetainedBytes);

    // Strict all-or-nothing xmat-replay/1 normalization.
    // Unknown additive/private text is skipped, never opened or returned.
    // Imported values grant nothing.
    internal static class ReplaySummaryReader
    {
        internal const string Schema = "xmat-replay/1";
        internal const string InvalidCode = "replay.summary.invalid";
        internal const string UnsupportedCode = "replay.summary.unsupported";

        internal const long MaximumInputBytes = 32L * 1024 * 1024;

        internal const int MaximumDepth = 32;

        internal const int MaximumRows = ReplayOptions.MaxSends;

        // Per-row charge is the proved maximum one-row JSON array size; it is wire accounting, not heap measurement.
        internal const int RetainedBytesPerRow = 586;

        private const int MaximumNameBytes = 128;

        private static readonly string[] Commands = ["replay", "compose"];

        private static readonly string[] Outcomes =
        [
            ReplayResultProjection.CompletedName,
            ReplayResultProjection.TimedOutName,
            ReplayResultProjection.TooLargeName,
            ReplayResultProjection.FailedName,
        ];

        private static readonly string[] Refusals =
            Enum.GetValues<ManagedReplayRefusal>().Select(ManagedReplayRefusals.ToCode).ToArray();

        private static readonly string[] Details =
        [
            ReplayResultProjection.DetailCompleteName,
            ReplayResultProjection.DetailLimitedName,
            ReplayResultProjection.DetailUnavailableName,
        ];

        // Caller owns the identity-checked stream; this reader never opens or names a file.
        internal static async Task<ReplaySummaryDocument> ReadAsync(
            Stream stream, long maximumInputBytes, long maximumRetainedBytes, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(stream);
            long limit = Math.Min(maximumInputBytes, MaximumInputBytes);
            using var content = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (content.Length + read > limit)
                {
                    throw new ReplaySummaryException(ReplaySummaryFailure.LimitExceeded);
                }

                content.Write(buffer, 0, read);
            }

            cancellationToken.ThrowIfCancellationRequested();
            return Parse(content, maximumRetainedBytes, cancellationToken);
        }

        internal static ReplaySummaryDocument Parse(byte[] json, long maximumRetainedBytes, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(json);
            if (json.LongLength > MaximumInputBytes)
            {
                throw new ReplaySummaryException(ReplaySummaryFailure.LimitExceeded);
            }

            return Parse(json.AsSpan(), maximumRetainedBytes, cancellationToken);
        }

        private static ReplaySummaryDocument Parse(
            MemoryStream content, long maximumRetainedBytes, CancellationToken cancellationToken) =>
            Parse(content.GetBuffer().AsSpan(0, checked((int)content.Length)), maximumRetainedBytes, cancellationToken);

        private static ReplaySummaryDocument Parse(
            ReadOnlySpan<byte> json, long maximumRetainedBytes, CancellationToken cancellationToken)
        {
            if (json.StartsWith("\uFEFF"u8))
            {
                json = json[3..];
            }

            var state = new SummaryState(maximumRetainedBytes);
            try
            {
                var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = MaximumDepth });
                ReadDocument(ref reader, state, cancellationToken);
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException or FormatException)
            {
                throw Invalid();
            }

            return Normalize(state, cancellationToken);
        }

        private static void ReadDocument(ref Utf8JsonReader reader, SummaryState state, CancellationToken cancellationToken)
        {
            Next(ref reader);
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                throw Invalid();
            }

            var names = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                Next(ref reader);
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                string name = PropertyName(ref reader, names);
                Next(ref reader);
                switch (name)
                {
                    case "schema":
                        if (reader.TokenType != JsonTokenType.String)
                        {
                            throw Invalid();
                        }

                        if (!reader.ValueTextEquals(Schema))
                        {
                            throw new ReplaySummaryException(ReplaySummaryFailure.Unsupported);
                        }

                        state.HasSchema = true;
                        break;
                    case "command":
                        state.Command = Name(ref reader, Commands, required: true) is { } command &&
                            command != ReplayResultProjection.UnknownName
                            ? command
                            : throw new ReplaySummaryException(ReplaySummaryFailure.Unsupported);
                        break;
                    case "options":
                        ReadOptions(ref reader, state);
                        break;
                    case "replays":
                        ReadRows(ref reader, state, cancellationToken);
                        break;
                    case "totals":
                        state.Totals = ReadTotals(ref reader);
                        break;
                    case "version":
                        state.HasRuleFileVersion = reader.TokenType == JsonTokenType.Number &&
                            reader.TryGetInt32(out int version) && version is >= 1 and <= 4;
                        reader.Skip();
                        break;
                    case "rules":
                        state.HasRuleArray = reader.TokenType == JsonTokenType.StartArray;
                        reader.Skip();
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            if (reader.Read())
            {
                throw Invalid();
            }
        }

        private static void ReadOptions(ref Utf8JsonReader reader, SummaryState state)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                throw Invalid();
            }

            var names = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                Next(ref reader);
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    return;
                }

                string name = PropertyName(ref reader, names);
                Next(ref reader);
                switch (name)
                {
                    case "verify":
                        state.Verify = Boolean(ref reader);
                        break;
                    case "verifyDiff":
                        state.VerifyDiff = Boolean(ref reader);
                        break;
                    case "managedProxy":
                        state.ManagedProxy = Boolean(ref reader);
                        break;
                    case "raw":
                        state.Raw = Boolean(ref reader);
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }
        }

        private static Totals ReadTotals(ref Utf8JsonReader reader)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                throw Invalid();
            }

            var totals = new Totals();
            var names = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                Next(ref reader);
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                string name = PropertyName(ref reader, names);
                Next(ref reader);
                switch (name)
                {
                    case "replays":
                        totals.Replays = Count(ref reader);
                        break;
                    case "completed":
                        totals.Completed = Count(ref reader);
                        break;
                    case "failed":
                        totals.Failed = Count(ref reader);
                        break;
                    case "matched":
                        totals.Matched = Count(ref reader);
                        break;
                    case "mismatched":
                        totals.Mismatched = Count(ref reader);
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            if (totals.Replays == null || totals.Completed == null || totals.Failed == null ||
                totals.Matched == null || totals.Mismatched == null)
            {
                throw Invalid();
            }

            return totals;
        }

        private static void ReadRows(ref Utf8JsonReader reader, SummaryState state, CancellationToken cancellationToken)
        {
            if (reader.TokenType != JsonTokenType.StartArray)
            {
                throw Invalid();
            }

            state.HasReplays = true;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Next(ref reader);
                if (reader.TokenType == JsonTokenType.EndArray)
                {
                    return;
                }

                // Charged before the row is kept, so that no row past a limit is ever held.
                if (state.Rows.Count == MaximumRows ||
                    (state.Rows.Count + 1L) * RetainedBytesPerRow > state.MaximumRetainedBytes)
                {
                    throw new ReplaySummaryException(ReplaySummaryFailure.LimitExceeded);
                }

                state.Rows.Add(ReadRow(ref reader));
            }
        }

        private static RawRow ReadRow(ref Utf8JsonReader reader)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                throw Invalid();
            }

            var row = new RawRow();
            var names = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                Next(ref reader);
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                string name = PropertyName(ref reader, names);
                Next(ref reader);
                switch (name)
                {
                    case "id":
                        row.Id = Integer(ref reader, 1, MaximumRows);
                        break;
                    case "request":
                        row.Request = NullableInteger(ref reader, 0, long.MaxValue);
                        break;
                    case "sequence":
                        row.Sequence = NullableInteger(ref reader, 0, long.MaxValue);
                        break;
                    case "iteration":
                        row.Iteration = Integer(ref reader, 1, ReplayOptions.MaxRepeat);
                        break;
                    case "outcome":
                        row.Outcome = Name(ref reader, Outcomes, required: true);
                        break;
                    case "status":
                        row.Status = (int?)NullableInteger(ref reader, 100, 999);
                        break;
                    case "durationMs":
                    case "responseBytes":
                    case "redirects":
                        Count(ref reader);
                        break;
                    case "requestBytesWritten":
                        NullableInteger(ref reader, 0, long.MaxValue);
                        break;
                    case "transport":
                        row.Transport = Name(ref reader, ReplayResultProjection.KnownTransports, required: false);
                        break;
                    case "raw":
                        row.Raw = Boolean(ref reader);
                        break;
                    case "managedSendId":
                        row.ManagedSendId = SendId(ref reader);
                        break;
                    case "managedRefusal":
                        row.ManagedRefusal = Name(ref reader, Refusals, required: false);
                        break;
                    case "code":
                        row.Code = Name(ref reader, ReplayResultProjection.KnownItemCodes, required: false);
                        break;
                    case "verify":
                        row.HasVerify = true;
                        row.Verify = ReadVerify(ref reader);
                        break;
                    case "verification":
                        row.Verification = ReadVerification(ref reader);
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            if (row.Id == 0 || row.Iteration == 0 || row.Outcome == null || !row.HasVerify)
            {
                throw Invalid();
            }

            return row;
        }

        // Null means not verified; otherwise normalized verdict, ordered differences, and detail state.
        private static RawVerify ReadVerify(ref Utf8JsonReader reader)
        {
            if (reader.TokenType == JsonTokenType.Null)
            {
                return null;
            }

            if (reader.TokenType != JsonTokenType.StartObject)
            {
                throw Invalid();
            }

            bool? match = null;
            List<string> differences = null;
            string detail = null;
            var names = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                Next(ref reader);
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                string name = PropertyName(ref reader, names);
                Next(ref reader);
                switch (name)
                {
                    case "result":
                        // Only the two verdicts that verify makes: any other category is refused, never taken for a match.
                        if (reader.TokenType != JsonTokenType.String ||
                            (!reader.ValueTextEquals("match") && !reader.ValueTextEquals("mismatch")))
                        {
                            throw Invalid();
                        }

                        match = reader.ValueTextEquals("match");
                        break;
                    case "differences":
                        differences = ReadDifferences(ref reader);
                        break;
                    case "detail":
                        detail = ReadDetail(ref reader);
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            if (match == null || differences == null || match.Value != (differences.Count == 0))
            {
                throw Invalid();
            }

            return new RawVerify(match.Value, differences.AsReadOnly(), detail);
        }

        private static List<string> ReadDifferences(ref Utf8JsonReader reader)
        {
            if (reader.TokenType != JsonTokenType.StartArray)
            {
                throw Invalid();
            }

            var differences = new List<string>(2);
            while (true)
            {
                Next(ref reader);
                if (reader.TokenType == JsonTokenType.EndArray)
                {
                    return differences;
                }

                string difference = reader.TokenType != JsonTokenType.String ? throw Invalid()
                    : reader.ValueTextEquals(ReplayVerifier.StatusDifference) && differences.Count == 0
                        ? ReplayVerifier.StatusDifference
                    : reader.ValueTextEquals(ReplayVerifier.BodyDifference) &&
                        !differences.Contains(ReplayVerifier.BodyDifference)
                        ? ReplayVerifier.BodyDifference
                    : throw Invalid();
                differences.Add(difference);
            }
        }

        private static string ReadDetail(ref Utf8JsonReader reader)
        {
            if (reader.TokenType == JsonTokenType.Null)
            {
                return null;
            }

            if (reader.TokenType != JsonTokenType.StartObject)
            {
                throw Invalid();
            }

            string detail = null;
            var names = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                Next(ref reader);
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                string name = PropertyName(ref reader, names);
                Next(ref reader);
                if (name == "state")
                {
                    detail = Name(ref reader, Details, required: true);
                    if (detail == ReplayResultProjection.UnknownName)
                    {
                        throw Invalid();
                    }
                }
                else
                {
                    // The file's path is never opened or returned.
                    reader.Skip();
                }
            }

            return detail ?? throw Invalid();
        }

        private static RawVerification ReadVerification(ref Utf8JsonReader reader)
        {
            if (reader.TokenType != JsonTokenType.StartObject)
            {
                throw Invalid();
            }

            ReplayVerificationState? state = null;
            ReplayVerificationReason? reason = null;
            var names = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                Next(ref reader);
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    break;
                }

                string name = PropertyName(ref reader, names);
                Next(ref reader);
                switch (name)
                {
                    case "state":
                        state = Category(ref reader, Enum.GetValues<ReplayVerificationState>(), ReplayResultProjection.StateName);
                        break;
                    case "reason":
                        reason = Category(ref reader, Enum.GetValues<ReplayVerificationReason>(), ReplayResultProjection.ReasonName);
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            return state is ReplayVerificationState known && reason is ReplayVerificationReason why
                ? new RawVerification(known, why)
                : throw Invalid();
        }

        private static T Category<T>(ref Utf8JsonReader reader, T[] values, Func<T, string> nameOf)
            where T : struct, Enum
        {
            if (reader.TokenType != JsonTokenType.String)
            {
                throw Invalid();
            }

            foreach (T value in values)
            {
                if (reader.ValueTextEquals(nameOf(value)))
                {
                    return value;
                }
            }

            throw Invalid();
        }

        private static ReplaySummaryDocument Normalize(SummaryState state, CancellationToken cancellationToken)
        {
            if (!state.HasSchema && state.HasRuleFileVersion && state.HasRuleArray)
            {
                throw new ReplaySummaryException(ReplaySummaryFailure.Unsupported);
            }
            // verify:false conflicts with verifyDiff:true; compose has no captured baseline.
            if (!state.HasSchema || state.Command == null || !state.HasReplays || state.Totals == null ||
                (state.VerifyDiff == true && state.Verify == false) ||
                (state.IsCompose && state.EffectiveVerify == true))
            {
                throw Invalid();
            }

            var ids = new HashSet<int>();
            var rows = new List<ReplayResultRow>(state.Rows.Count);
            long completed = 0;
            long matched = 0;
            long mismatched = 0;
            foreach (RawRow raw in state.Rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!ids.Add(raw.Id))
                {
                    throw Invalid();
                }

                bool complete = raw.Outcome == ReplayResultProjection.CompletedName;
                bool incomplete = !complete && raw.Outcome != ReplayResultProjection.UnknownName;
                CheckTransport(state, raw);
                // Verdict requires a completed, requested, non-raw send with a captured baseline.
                if (raw.Verify != null &&
                    (!complete || state.EffectiveVerify == false || state.IsCompose || raw.Raw == true ||
                        (raw.Verify.Detail != null && state.VerifyDiff == false)))
                {
                    throw Invalid();
                }

                ReplayVerificationDisposition disposition = Disposition(state, raw, complete, incomplete);
                completed += complete ? 1 : 0;
                matched += raw.Verify?.Match == true ? 1 : 0;
                mismatched += raw.Verify?.Match == false ? 1 : 0;
                rows.Add(new ReplayResultRow
                {
                    Ordinal = raw.Id,
                    RequestNumber = raw.Request,
                    Sequence = raw.Sequence,
                    Iteration = raw.Iteration,
                    Outcome = raw.Outcome,
                    StatusCode = raw.Status,
                    Code = raw.Code,
                    Verification = new ReplayResultVerification
                    {
                        State = ReplayResultProjection.StateName(disposition.State),
                        Reason = ReplayResultProjection.ReasonName(disposition.Reason),
                        Differences = raw.Verify?.Differences ?? Array.Empty<string>(),
                        DetailState = DetailState(state, raw, disposition),
                    },
                    Transport = raw.Transport ?? ReplayResultProjection.UnknownName,
                    LogicalSendId = raw.ManagedSendId,
                    ManagedRefusal = raw.ManagedRefusal,
                    Evidence = ReplayResultProjection.CliSummaryEvidence,
                });
            }

            Totals totals = state.Totals;
            if (totals.Replays != rows.Count || totals.Completed != completed || totals.Failed != rows.Count - completed ||
                totals.Matched != matched || totals.Mismatched != mismatched)
            {
                throw Invalid();
            }

            return new ReplaySummaryDocument(state.Command, rows.AsReadOnly(), (long)rows.Count * RetainedBytesPerRow);
        }

        // Managed metadata requires managed transport; raw combinations are closed and unknown is never Direct.
        private static void CheckTransport(SummaryState state, RawRow raw)
        {
            const string Managed = ReplayTransportOptions.ManagedName;
            bool known = raw.Transport != null && raw.Transport != ReplayResultProjection.UnknownName;
            bool managed = raw.Transport == Managed;
            bool refusedCode = raw.Code == ReplayOperation.ManagedRouteRefusedCode;
            if ((raw.ManagedSendId != null && !managed) ||
                (raw.ManagedRefusal != null && (!managed || !refusedCode || raw.Outcome != ReplayResultProjection.FailedName)) ||
                (refusedCode && (!managed || raw.ManagedRefusal == null)) ||
                (known && state.ManagedProxy == true && !managed) ||
                (known && state.ManagedProxy == false && managed) ||
                (raw.Raw == true && (state.Raw == false || (known && raw.Transport is not
                    (ReplayTransportOptions.DirectName or ReplayTransportOptions.ConnectToName)))) ||
                (raw.Raw == false && state.Raw == true))
            {
                throw Invalid();
            }
        }

        // Use recorded verification only when consistent; older files fall back to provable effective intent.
        private static ReplayVerificationDisposition Disposition(SummaryState state, RawRow raw, bool complete, bool incomplete)
        {
            ReplayVerificationDisposition proven =
                raw.Verify != null
                    ? raw.Verify.Match ? ReplayVerificationDisposition.Matched : ReplayVerificationDisposition.Mismatched
                    : state.EffectiveVerify == false
                        ? ReplayVerificationDisposition.NotRequested
                        : state.EffectiveVerify == true
                            ? ReplayVerificationDisposition.NotVerified(
                                incomplete ? ReplayVerificationReason.SendIncomplete : ReplayVerificationReason.Unknown)
                            : new ReplayVerificationDisposition(
                                ReplayVerificationState.Unknown, ReplayVerificationReason.MetadataUnavailable);
            if (raw.Verification == null)
            {
                return proven;
            }

            ReplayVerificationState recorded = raw.Verification.State;
            ReplayVerificationReason reason = raw.Verification.Reason;
            bool verdict = recorded is ReplayVerificationState.Match or ReplayVerificationState.Mismatch;
            bool baseline = reason is ReplayVerificationReason.CapturedResponseMissing or ReplayVerificationReason.CapturedBodyNotKept;
            bool consistent =
                (raw.Verify != null ? recorded == proven.State : !verdict) &&
                (recorded switch
                {
                    ReplayVerificationState.Match or ReplayVerificationState.Mismatch or ReplayVerificationState.NotRequested =>
                        reason == ReplayVerificationReason.None,
                    ReplayVerificationState.NotVerified =>
                        reason is not (ReplayVerificationReason.None or ReplayVerificationReason.MetadataUnavailable),
                    _ => reason is ReplayVerificationReason.MetadataUnavailable or ReplayVerificationReason.Unknown,
                }) &&
                (recorded != ReplayVerificationState.NotRequested || state.EffectiveVerify != true) &&
                (state.EffectiveVerify != false || recorded == ReplayVerificationState.NotRequested) &&
                (reason != ReplayVerificationReason.SendIncomplete || !complete) &&
                (!(baseline || reason == ReplayVerificationReason.NoBaseline) || complete) &&
                (!state.IsCompose || !baseline) &&
                (recorded != ReplayVerificationState.NotVerified || !incomplete ||
                    reason == ReplayVerificationReason.SendIncomplete);
            return consistent ? raw.Verification.ToDisposition() : throw Invalid();
        }

        private static string DetailState(SummaryState state, RawRow raw, ReplayVerificationDisposition disposition)
        {
            if (raw.Verify?.Detail != null)
            {
                return raw.Verify.Detail;
            }

            if (disposition.State == ReplayVerificationState.NotRequested)
            {
                return ReplayResultProjection.DetailNotRequestedName;
            }

            // Requested but absent detail is unavailable; unknown intent remains unknown.
            return ReplayResultProjection.DetailStateOf(state.VerifyDiff, null, false);
        }

        private static void Next(ref Utf8JsonReader reader)
        {
            if (!reader.Read())
            {
                throw Invalid();
            }
        }

        private static string PropertyName(ref Utf8JsonReader reader, HashSet<string> names)
        {
            if (reader.TokenType != JsonTokenType.PropertyName || reader.ValueSpan.Length > MaximumNameBytes)
            {
                throw Invalid();
            }

            string name = reader.GetString();
            return names.Add(name) ? name : throw Invalid();
        }

        private static string Name(ref Utf8JsonReader reader, IEnumerable<string> names, bool required)
        {
            if (reader.TokenType == JsonTokenType.Null && !required)
            {
                return null;
            }

            if (reader.TokenType != JsonTokenType.String)
            {
                throw Invalid();
            }

            foreach (string name in names)
            {
                if (reader.ValueTextEquals(name))
                {
                    return name;
                }
            }

            return ReplayResultProjection.UnknownName;
        }

        // Managed IDs must be the writer's exact 32-character lowercase hex form.
        private static string SendId(ref Utf8JsonReader reader)
        {
            if (reader.TokenType == JsonTokenType.Null)
            {
                return null;
            }

            ReadOnlySpan<byte> value = reader.ValueSpan;
            if (reader.TokenType != JsonTokenType.String || reader.ValueIsEscaped || value.Length != 32)
            {
                throw Invalid();
            }

            foreach (byte digit in value)
            {
                if (digit is not ((>= (byte)'0' and <= (byte)'9') or (>= (byte)'a' and <= (byte)'f')))
                {
                    throw Invalid();
                }
            }

            return Encoding.ASCII.GetString(value);
        }

        private static bool Boolean(ref Utf8JsonReader reader) => reader.TokenType switch
        {
            JsonTokenType.True => true,
            JsonTokenType.False => false,
            _ => throw Invalid(),
        };

        private static int Integer(ref Utf8JsonReader reader, int minimum, int maximum) =>
            reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int value) &&
            value >= minimum && value <= maximum
                ? value
                : throw Invalid();

        private static long? NullableInteger(ref Utf8JsonReader reader, long minimum, long maximum)
        {
            if (reader.TokenType == JsonTokenType.Null)
            {
                return null;
            }

            return reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out long value) &&
                value >= minimum && value <= maximum
                ? value
                : throw Invalid();
        }

        private static long Count(ref Utf8JsonReader reader) =>
            reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out long value) && value >= 0
                ? value
                : throw Invalid();

        private static ReplaySummaryException Invalid() => new(ReplaySummaryFailure.Invalid);

        private sealed class SummaryState(long maximumRetainedBytes)
        {
            internal long MaximumRetainedBytes { get; } = maximumRetainedBytes;

            internal bool HasSchema { get; set; }

            internal bool HasRuleFileVersion { get; set; }

            internal bool HasRuleArray { get; set; }

            internal string Command { get; set; }

            internal bool HasReplays { get; set; }

            internal bool? Verify { get; set; }

            internal bool? VerifyDiff { get; set; }

            // Older verifyDiff:true proves verification intent; otherwise omitted intent stays unknown.
            internal bool? EffectiveVerify => Verify ?? (VerifyDiff == true ? true : (bool?)null);

            internal bool IsCompose => Command == "compose";

            internal bool? ManagedProxy { get; set; }

            internal bool? Raw { get; set; }

            internal Totals Totals { get; set; }

            internal List<RawRow> Rows { get; } = new();
        }

        private sealed class Totals
        {
            internal long? Replays { get; set; }

            internal long? Completed { get; set; }

            internal long? Failed { get; set; }

            internal long? Matched { get; set; }

            internal long? Mismatched { get; set; }
        }

        private sealed class RawRow
        {
            internal int Id { get; set; }

            internal long? Request { get; set; }

            internal long? Sequence { get; set; }

            internal int Iteration { get; set; }

            internal string Outcome { get; set; }

            internal int? Status { get; set; }

            internal string Transport { get; set; }

            internal bool? Raw { get; set; }

            internal string ManagedSendId { get; set; }

            internal string ManagedRefusal { get; set; }

            internal string Code { get; set; }

            internal bool HasVerify { get; set; }

            internal RawVerify Verify { get; set; }

            internal RawVerification Verification { get; set; }
        }

        private sealed record RawVerify(bool Match, IReadOnlyList<string> Differences, string Detail);

        private sealed record RawVerification(ReplayVerificationState State, ReplayVerificationReason Reason)
        {
            internal ReplayVerificationDisposition ToDisposition() => new(State, Reason);
        }
    }
}
