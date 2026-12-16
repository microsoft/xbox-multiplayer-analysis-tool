// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using XMAT.Operations.Replay;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;

namespace XMAT.AgentAccess
{
    // Session-owned normalized replay-summary rows, read once from the confirmed file
    // and never treated as capture data.
    internal sealed partial class AgentDataApplication
    {
        internal const string ReplaySummaryAction = "data.open_replay_summary";
        private const string ReplayResultsSection = nameof(CaptureDataSection.ReplayResults);
        private const string ReplaySummaryKind = "replaySummary";

        private const int ReplaySummaryLabelCharacters = 128;

        private const int ReplaySummaryTimeoutSeconds = 60;

        private readonly Dictionary<Guid, ReplaySummaryEntry> _replaySummaries = new();

        // Per-connection bounded M2 groups persist through data retirement and cannot be recreated after cleanup.
        private readonly Dictionary<AgentSession, Dictionary<Guid, ReplyGroup>> _replyClassifications = new();

        // Confirmation binds identity, length, and hash; idempotent retry never rereads changed bytes.
        internal async Task<(Guid Id, bool Created)> OpenReplaySummaryAsync(
            AgentSession session, string path, string idempotencyKey, CancellationToken cancellationToken)
        {
            DemandAccepting();
            if (Runtime.Policy == null || Inputs == null)
                throw new AgentAccessException(AgentAccessError.UnsupportedOperation);
            Runtime.Demand(session);
            var hash = AgentOperationDescriptor.Hash(new { path });
            var replay = Runtime.FindReplay(session, idempotencyKey, ReplaySummaryAction, hash);
            if (replay.HasValue)
            {
                ClassifyReplayReply(session, replay.Value, null);
                return (replay.Value, false);
            }
            var maximumBytes = MaximumReplaySummaryBytes(session);
            InputFileDescriptor input;
            using (var deadline = new CancellationTokenSource(ReplaySummaryDeadline(session), Clock))
            using (var admission = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token))
            {
                try
                {
                    input = await AgentLocalFileRequests.InputAsync(
                        Runtime, session, Inputs, path, CaptureInputKind.ReplaySummary, maximumBytes, admission.Token);
                }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
                { throw new AgentAccessException(AgentAccessError.QueryTimeout); }
            }
            if (input.Kind != CaptureInputKind.ReplaySummary)
                throw new AgentAccessException(AgentAccessError.InvalidPath);
            var requirements = ReplaySummaryRequirements(input.Id);
            DemandAccepting();
            Runtime.Demand(session, requirements);
            // A receipt that this session could never be sent is refused before anything is read or retained.
            DemandReplayReplyFits(session, ReplaySummaryReceipt(Guid.NewGuid(), input.Id, Guid.NewGuid(),
                ReplaySummaryReader.MaximumRows));
            var descriptor = new AgentOperationDescriptor(ReplaySummaryAction, requirements, AgentOperationEffects.None, hash,
                Localization.GetLocalizedString("AGENT_REPLAY_SUMMARY_CONFIRMATION",
                    UntrustedText.Show(input.FileName, ReplaySummaryLabelCharacters), input.Length, input.Sha256),
                confirmationRequired: true);
            cancellationToken.ThrowIfCancellationRequested();
            var submitted = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
            Guid id;
            bool created;
            try
            {
                id = Runtime.Submit(session, descriptor, idempotencyKey,
                    context => ExecuteReplaySummaryAsync(session, input, requirements, maximumBytes, submitted.Task, context),
                    async token =>
                    {
                        if (!IsAccepting)
                            return false;
                        await ValidateReplaySummaryAsync(session, input.Id, maximumBytes, token);
                        return true;
                    }, out created);
            }
            catch
            {
                submitted.TrySetCanceled(cancellationToken);
                throw;
            }
            submitted.TrySetResult(id);
            try
            {
                ClassifyReplayReply(session, id, null);
            }
            catch (AgentAccessException) when (created)
            {
                // An operation whose replies cannot be classified is never shown, so it cannot stay pending.
                await RetractCreatedAsync(session, id);
                throw;
            }
            return (id, created);
        }

        // Classification grants no lookup or permission and survives data release.
        internal bool ClassifiesReply(AgentSession session, Guid id)
        {
            lock (_gate)
            {
                return _replyClassifications.TryGetValue(session, out var groups) &&
                    (groups.ContainsKey(id) || groups.Values.Any(group => group.ResultId == id));
            }
        }

        // Once any reply exposes confirmation, its operation cannot be withdrawn.
        internal bool ExposePendingReply(AgentSession session, Guid operationId)
        {
            lock (_gate)
            {
                if (!_replyClassifications.TryGetValue(session, out var groups) || !groups.TryGetValue(operationId, out var group))
                    return true;
                if (group.Retracted)
                    return false;
                group.Exposed = true;
                return true;
            }
        }

        // Withdraw an unexposed oversized confirmation without leaving reservations, readers, or results.
        internal async Task RetractCreatedAsync(AgentSession session, Guid operationId)
        {
            lock (_gate)
            {
                if (_replyClassifications.TryGetValue(session, out var groups) && groups.TryGetValue(operationId, out var group))
                {
                    if (group.Exposed)
                        return;
                    group.Retracted = true;
                }
            }
            try
            {
                await Runtime.CancelAsync(session, operationId);
                // Nothing could start it without its confirmation; if anything did, it is waited for, not left running.
                if (Runtime.GetOperation(session, operationId).State is AgentOperationState.Queued or
                    AgentOperationState.Running or AgentOperationState.CancellationRequested)
                    await Runtime.WaitForCompletionAsync(session, operationId);
            }
            catch (AgentAccessException)
            {
                // The operation or its session is already gone, so nothing remains to withdraw.
            }
        }

        // Open before serving requests.
        internal void OpenReplyClassification(AgentSession session)
        {
            lock (_gate)
            { _replyClassifications.TryAdd(session, new()); }
        }

        // Retirement prevents any later classification for this connection.
        internal void ForgetReplyClassification(AgentSession session)
        {
            lock (_gate)
            { _replyClassifications.Remove(session); }
        }

        // Classify operation/result before exposure; overflow, revocation, or retired connection refuses publication.
        private void ClassifyReplayReply(AgentSession session, Guid operationId, Guid? resultId)
        {
            var maximum = Runtime.GetSession(session).Limits.MaximumOperations;
            lock (_gate)
            {
                if (!_replyClassifications.TryGetValue(session, out var groups))
                    throw new AgentAccessException(AgentAccessError.SessionClosed);
                if (!groups.TryGetValue(operationId, out var group))
                {
                    if (groups.Count >= maximum)
                        throw new AgentAccessException(AgentAccessError.LimitExceeded);
                    groups.Add(operationId, group = new ReplyGroup());
                }
                if (resultId.HasValue)
                {
                    if (group.ResultId.HasValue && group.ResultId != resultId)
                        throw new AgentAccessException(AgentAccessError.LimitExceeded);
                    group.ResultId = resultId;
                }
            }
            bool connected;
            try
            { connected = Runtime.GetSession(session).State == AgentSessionState.Connected; }
            catch (AgentAccessException)
            { connected = false; }
            if (!connected)
                throw new AgentAccessException(AgentAccessError.SessionClosed);
        }

        // True only while this connection retains at least one group.
        internal bool HasReplyClassification(AgentSession session)
        {
            lock (_gate)
            { return _replyClassifications.TryGetValue(session, out var groups) && groups.Count > 0; }
        }

        private async Task<JsonElement> ExecuteReplaySummaryAsync(
            AgentSession session, InputFileDescriptor input, AgentPermission[] requirements, long maximumBytes,
            Task<Guid> submitted, AgentExecutionContext context)
        {
            DemandAccepting();
            Runtime.Demand(session, requirements);
            var limits = Runtime.GetResponseLimits(session);
            var dataRevision = Runtime.DataRevision;
            Reserve(session, limits.MaximumQueryResults);
            ReplaySummaryEntry entry = null;
            var stored = false;
            try
            {
                using var deadline = new CancellationTokenSource(ReplaySummaryDeadline(session), Clock);
                using var reading = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, deadline.Token);
                ReplaySummaryDocument document;
                try
                {
                    document = await Inputs.ReadReplaySummaryAsync(input.Id, maximumBytes, (admitted, stream, token) =>
                    {
                        // Only the bytes that were confirmed are read.
                        if (admitted.Kind != CaptureInputKind.ReplaySummary || admitted.Length != input.Length ||
                            admitted.Sha256 != input.Sha256)
                            throw new AgentAccessException(AgentAccessError.SourceChanged);
                        DemandAccepting();
                        Runtime.Demand(session, requirements);
                        return ReplaySummaryReader.ReadAsync(stream, maximumBytes, limits.MaximumQueryResultBytes, token);
                    }, reading.Token);
                }
                catch (CaptureFileException exception) { throw AgentFileErrors.Translate(exception); }
                catch (QueryException) { throw new AgentAccessException(AgentAccessError.LimitExceeded); }
                catch (ReplaySummaryException exception) { throw SummaryRefusal(exception); }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested && !context.CancellationToken.IsCancellationRequested)
                { throw new AgentAccessException(AgentAccessError.QueryTimeout); }
                // After the read: still accepting, the same authority and the same data-sharing policy.
                DemandAccepting();
                Runtime.Demand(session, requirements);
                if (Runtime.DataRevision != dataRevision)
                    throw new AgentAccessException(AgentAccessError.SourceChanged);
                entry = new ReplaySummaryEntry(session, Guid.NewGuid(), input.Id, Guid.NewGuid(), document.Rows, requirements);
                var receipt = ReplaySummaryReceipt(entry.Id, input.Id, entry.SnapshotId, entry.Rows.Count);
                DemandReplayReplyFits(session, receipt);
                // Its replies are M2 replies from before anyone can see it until the connection ends.
                ClassifyReplayReply(session, await submitted.WaitAsync(context.CancellationToken), entry.Id);
                lock (_gate)
                { _replaySummaries.Add(entry.Id, entry); }
                context.OwnResource(new AgentResourceKey(AgentResourceKind.CaptureData, entry.Id),
                    input.Id.ToString("D"), () => RemoveReplaySummaryAsync(entry));
                stored = true;
                return receipt;
            }
            finally
            {
                lock (_gate)
                {
                    if (--_reserved[session] == 0)
                        _reserved.Remove(session);
                    if (!stored && entry != null)
                        _replaySummaries.Remove(entry.Id);
                }
            }
        }

        // Halve rows until the exact reply fits; refuse rather than emit an empty nonterminal page.
        // The cursor binds the session, result, and this section.
        private JsonElement ReadReplaySummaryPage(AgentSession session, Guid resultId, string cursor)
        {
            var entry = GetReplaySummary(session, resultId);
            using var lease = UseReplaySummary(entry);
            var offset = ReadOffset(session, resultId, ReplayResultsSection, cursor);
            if (offset > entry.Rows.Count)
                throw new AgentAccessException(AgentAccessError.OperationNotFound);
            var ceiling = ReplayReplyCeiling(session);
            for (var take = (int)Math.Min(Runtime.GetResponseLimits(session).ResponseRows, entry.Rows.Count - offset); ; take /= 2)
            {
                var page = ReplaySummaryPage(session, entry, offset, take);
                if (AgentReplyLimit.Fits(Project(page, "xmat_get_data_page"), ceiling))
                {
                    GetReplaySummary(session, resultId);
                    DemandAccepting();
                    return page;
                }
                if (take <= 1)
                    throw new AgentAccessException(AgentAccessError.LimitExceeded);
            }
        }

        private JsonElement ReplaySummaryPage(AgentSession session, ReplaySummaryEntry entry, long offset, int take)
        {
            var next = offset + take;
            var hasMore = next < entry.Rows.Count;
            return AgentJson.Encode(new
            {
                resultId = entry.Id,
                kind = ReplaySummaryKind,
                origin = new { kind = "inputFile", inputId = entry.InputId },
                entry.SnapshotId,
                agentSessionId = session.Id,
                section = ReplayResultsSection,
                offset,
                totalCount = entry.Rows.Count,
                rows = entry.Rows.Skip(checked((int)offset)).Take(take).ToArray(),
                hasMore,
                nextCursor = hasMore ? MakeCursor(new Cursor(session.Id, entry.Id, ReplayResultsSection, next)) : null
            });
        }

        private async Task<JsonElement> ReleaseReplaySummaryAsync(AgentSession session, ReplaySummaryEntry entry)
        {
            Runtime.Demand(session, entry.Requirements.ToArray());
            if (!await Runtime.ReleaseOwnedResourceAsync(session, new AgentResourceKey(AgentResourceKind.CaptureData, entry.Id)))
                throw new AgentAccessException(AgentAccessError.RecoveryRequired);
            return AgentJson.Encode(new { resultId = entry.Id, released = true });
        }

        private async Task<AgentCleanupOutcome> RemoveReplaySummaryAsync(ReplaySummaryEntry entry)
        {
            lock (_gate)
            { entry.Releasing = true; }
            await entry.Readers.StopAcceptingAndWaitAsync();
            lock (_gate)
            { _replaySummaries.Remove(entry.Id); }
            return AgentCleanupOutcome.Released;
        }

        private async Task ValidateReplaySummaryAsync(
            AgentSession session, Guid inputId, long maximumBytes, CancellationToken cancellationToken)
        {
            using var deadline = new CancellationTokenSource(ReplaySummaryDeadline(session), Clock);
            using var validating = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
            try
            { await Inputs.ValidateAsync(inputId, maximumBytes, validating.Token); }
            catch (CaptureFileException exception) { throw AgentFileErrors.Translate(exception); }
            catch (QueryException) { throw new AgentAccessException(AgentAccessError.LimitExceeded); }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            { throw new AgentAccessException(AgentAccessError.QueryTimeout); }
        }

        // Only this session's replay-summary results are readable here.
        private ReplaySummaryEntry GetReplaySummary(AgentSession session, Guid id)
        {
            var entry = FindReplaySummary(session, id);
            if (entry == null)
            {
                bool capture;
                lock (_gate)
                {
                    capture = _results.TryGetValue(id, out var found) && ReferenceEquals(found.Owner, session) &&
                        !found.Releasing;
                }
                throw new AgentAccessException(capture ? AgentAccessError.InvalidRequest : AgentAccessError.OperationNotFound);
            }
            Runtime.Demand(session, entry.Requirements.ToArray());
            return entry;
        }

        private ReplaySummaryEntry FindReplaySummary(AgentSession session, Guid id)
        {
            lock (_gate)
            {
                return _replaySummaries.TryGetValue(id, out var entry) && ReferenceEquals(entry.Owner, session) &&
                    !entry.Releasing ? entry : null;
            }
        }

        private IDisposable UseReplaySummary(ReplaySummaryEntry entry)
        {
            lock (_gate)
            {
                if (entry.Releasing || !entry.Readers.TryBegin(out var lease))
                    throw new AgentAccessException(AgentAccessError.OperationNotFound);
                return lease;
            }
        }

        private long MaximumReplaySummaryBytes(AgentSession session) =>
            Math.Min(ReplaySummaryReader.MaximumInputBytes, Runtime.GetResponseLimits(session).MaximumQueryResultBytes);

        // Admission, revalidation and the read each end after min(60 s, the session's query timeout), on Clock.
        private TimeSpan ReplaySummaryDeadline(AgentSession session) =>
            TimeSpan.FromSeconds(Math.Min(ReplaySummaryTimeoutSeconds, Runtime.GetResponseLimits(session).QueryTimeoutSeconds));

        private int ReplayReplyCeiling(AgentSession session) =>
            AgentReplyLimit.Ceiling(Runtime.GetSession(session).Limits.ResponseBytes);

        private JsonElement Project(JsonElement content, string tool) =>
            new AgentResponseProjection(Runtime.DataPolicy, CancellationToken.None).Project(content, tool);

        private void DemandReplayReplyFits(AgentSession session, JsonElement receipt)
        {
            if (!AgentReplyLimit.Fits(Project(receipt, "xmat_get_result"), ReplayReplyCeiling(session)))
                throw new AgentAccessException(AgentAccessError.LimitExceeded);
        }

        private static AgentPermission[] ReplaySummaryRequirements(Guid inputId) =>
        [
            new AgentPermission(AgentCapability.FileRead, AgentScope.InputFile(inputId)),
            new AgentPermission(AgentCapability.SummaryRead, AgentScope.InputFile(inputId))
        ];

        private static JsonElement ReplaySummaryReceipt(Guid resultId, Guid inputId, Guid snapshotId, int rowCount) =>
            AgentJson.Encode(new
            {
                resultId,
                kind = ReplaySummaryKind,
                inputId,
                snapshotId,
                rowCount,
                evidence = ReplayResultProjection.CliSummaryEvidence
            });

        // A refused summary gives its fixed code, never the file's text; a limit gives LimitExceeded.
        private static AgentAccessException SummaryRefusal(ReplaySummaryException exception) =>
            exception.Code == null
                ? new(AgentAccessError.LimitExceeded)
                : new(AgentAccessError.InvalidRequest,
                    AgentJson.Encode(new { error = AgentAccessError.InvalidRequest, code = exception.Code }));

        private sealed class ReplaySummaryEntry(
            AgentSession owner, Guid id, Guid inputId, Guid snapshotId, IReadOnlyList<ReplayResultRow> rows,
            IReadOnlyList<AgentPermission> requirements)
        {
            internal AgentSession Owner { get; } = owner;
            internal Guid Id { get; } = id;
            internal Guid InputId { get; } = inputId;
            internal Guid SnapshotId { get; } = snapshotId;
            internal IReadOnlyList<ReplayResultRow> Rows { get; } = rows;
            internal IReadOnlyList<AgentPermission> Requirements { get; } = requirements;
            internal AsyncOperationTracker Readers { get; } = StartReaders();
            internal bool Releasing { get; set; }

            private static AsyncOperationTracker StartReaders()
            {
                var readers = new AsyncOperationTracker();
                readers.StartAccepting();
                return readers;
            }
        }

        // One M2 operation/result group and its confirmation exposure state.
        private sealed class ReplyGroup
        {
            internal Guid? ResultId { get; set; }
            internal bool Exposed { get; set; }
            internal bool Retracted { get; set; }
        }
    }
}
