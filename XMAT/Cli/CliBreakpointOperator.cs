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
using XMAT.Operations;
using XMAT.Operations.Captures;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Cli
{
    internal static class CliBreakpointOperator
    {
        private const int MaximumCommandCharacters = 4096;

        internal static async Task RunAsync(
            BreakpointOperator target,
            CliConsole console,
            CancellationTokenSource lifetime,
            CliBreakpointSummary summary = null,
            Func<BreakpointEditTarget> editTarget = null)
        {
            CancellationToken token = lifetime.Token;
            Task notices = ShowPausesAsync();
            try
            {
                while (!token.IsCancellationRequested)
                {
                    string command = await console.ReadOperatorCommand(token).ConfigureAwait(false);
                    if (command == null) break;
                    if (command.StartsWith("edit ", StringComparison.Ordinal))
                    {
                        BreakpointEditTarget currentTarget = editTarget?.Invoke();
                        OperationResult<CliBreakpointEditCommand> parsed =
                            CliBreakpointEditCommand.Parse(command);
                        if (!parsed.Succeeded)
                        {
                            EditRefused(
                                parsed.Diagnostics.Count > 0
                                    ? parsed.Diagnostics[0].Message
                                    : null);
                            continue;
                        }
                        if (currentTarget == null)
                        {
                            EditRefused("breakpoint editing is unavailable for this run");
                            continue;
                        }
                        OperationResult<BreakpointPatch> loaded =
                            BreakpointPatchFileReader.Read(parsed.Value.PatchPath, token);
                        if (!loaded.Succeeded)
                        {
                            EditRefused(
                                loaded.Diagnostics.Count > 0
                                    ? loaded.Diagnostics[0].Message
                                    : null);
                            continue;
                        }
                        var identity = new BreakpointPauseIdentity(
                            currentTarget.CaptureId,
                            currentTarget.CaptureEpoch,
                            target.RunId,
                            target.Generation,
                            parsed.Value.PauseId,
                            parsed.Value.Revision);
                        OperationResult<BreakpointEditDecisionResult> edited =
                            await new BreakpointEditDecisionOperation().ExecuteAsync(
                                new(
                                    currentTarget,
                                    identity,
                                    loaded.Value,
                                    parsed.Value.Consent,
                                    BreakpointEditActor.Cli),
                                OperationContext.None,
                                token).ConfigureAwait(false);
                        if (edited.Succeeded &&
                            edited.Value.Status == BreakpointEditDecisionStatus.Accepted)
                        {
                            summary?.Record(
                                parsed.Value.PauseId,
                                BreakpointDecisionStatus.Accepted,
                                resume: true);
                            console.Error.WriteLine(
                                $"xmat: breakpoint edit accepted: capture {currentTarget.CaptureId:N} " +
                                $"epoch {currentTarget.CaptureEpoch} run {target.RunId:N} " +
                                $"generation {target.Generation}.");
                        }
                        else
                        {
                            EditRefused(
                                (edited.Diagnostics.Count > 0
                                    ? edited.Diagnostics[0].Message
                                    : null) ??
                                edited.Value?.Status.ToString());
                        }
                        console.Error.Flush();
                        continue;
                    }
                    if (command is "resume-all" or "abort-all")
                    {
                        bool resumeAll = command == "resume-all";
                        BreakpointOperatorView snapshot = target.Snapshot();
                        summary?.Record(snapshot);
                        OperationResult<BreakpointBatchDecisionResult> batch =
                            await new BreakpointBatchDecisionOperation().ExecuteAsync(
                                new(target, snapshot, resumeAll),
                                OperationContext.None,
                                token).ConfigureAwait(false);
                        summary?.Record(snapshot, batch.Value.Items, resumeAll);
                        if (batch.Outcome == OperationOutcome.PrerequisiteMissing)
                        {
                            console.Error.WriteLine("xmat: breakpoint run ended; no decisions were applied.");
                        }
                        else
                        {
                            int accepted = batch.Value.Items.Count(
                                item => item.Status == BreakpointDecisionStatus.Accepted);
                            int skipped = batch.Value.Items.Count - accepted;
                            console.Error.WriteLine($"xmat: {command}: {accepted} accepted; {skipped} skipped.");
                            foreach (BreakpointBatchDecisionItem item in batch.Value.Items)
                            {
                                string outcome = item.Status switch
                                {
                                    BreakpointDecisionStatus.Accepted => "accepted",
                                    BreakpointDecisionStatus.NotPending => "not pending",
                                    BreakpointDecisionStatus.RunEnded => "run ended",
                                    _ => "not made",
                                };
                                console.Error.WriteLine($"xmat: {item.PauseId:N}: {outcome}.");
                            }
                        }
                        console.Error.Flush();
                        continue;
                    }
                    int space = command.IndexOf(' ');
                    bool resume = command.StartsWith("resume ", StringComparison.Ordinal);
                    if ((resume || command.StartsWith("abort ", StringComparison.Ordinal)) &&
                        Guid.TryParseExact(command.AsSpan(space + 1), "N", out var id))
                    {
                        OperationResult<BreakpointDecisionStatus> decision =
                            await new BreakpointDecisionOperation().ExecuteAsync(
                                new(target, target.Generation, id, resume),
                                OperationContext.None,
                                token).ConfigureAwait(false);
                        summary?.Record(id, decision.Value, resume);
                        console.Error.WriteLine(decision.Succeeded
                            ? "xmat: decision accepted."
                            : "xmat: no such pending pause.");
                    }
                    else console.Error.WriteLine(
                        "xmat: type resume ID, abort ID, resume-all or abort-all.");
                    console.Error.Flush();
                }
            }
            catch (Exception ex) when (TerminalClosed(ex, token))
            {
                // The terminal closed or the run was cancelled; the finally ends the capture.
            }
            finally
            {
                // EOF or loss of the operator cancels capture, not just its reader.
                await lifetime.CancelAsync().ConfigureAwait(false);
                await notices.ConfigureAwait(false);
            }

            void EditRefused(string reason)
            {
                summary?.RecordEditRefusal();
                console.Error.WriteLine(
                    $"xmat: breakpoint edit refused: {reason ?? "unspecified reason"}.");
                console.Error.Flush();
            }

            async Task ShowPausesAsync()
            {
                try
                {
                    while (await target.ReadNextAsync(token).ConfigureAwait(false) is { } pause)
                    {
                        summary?.Record(pause);
                        BreakpointEditTarget currentTarget = editTarget?.Invoke();
                        string identity = currentTarget == null
                            ? string.Empty
                            : $" capture {currentTarget.CaptureId:N} epoch {currentTarget.CaptureEpoch}" +
                                $" run {target.RunId:N} generation {target.Generation}";
                        string stage = pause.Stage switch
                        {
                            BreakpointStage.MockResponse => "Mock response to request",
                            BreakpointStage.OriginResponse => "Forwarded response to already sent request",
                            _ => "Request",
                        };
                        console.Error.WriteLine(
                            $"xmat: paused {pause.Id:N} revision {pause.Revision}{identity} " +
                            $"({stage} {pause.RequestNumber}, {pause.BodyBytes} body bytes); " +
                            "type resume ID, abort ID, resume-all or abort-all.");
                        console.Error.Flush();
                    }
                }
                catch (Exception ex) when (TerminalClosed(ex, token))
                {
                    await lifetime.CancelAsync().ConfigureAwait(false);
                }
            }
        }

        private static bool TerminalClosed(Exception ex, CancellationToken token) =>
            ex is IOException or ObjectDisposedException or InvalidOperationException ||
            ex is OperationCanceledException && token.IsCancellationRequested;

        // Console.In.ReadLineAsync can block synchronously on Windows and outlive capture shutdown. Read only
        // available keys, never echo capture data, and discard an oversized command in its entirety.
        internal static async ValueTask<string> ReadConsoleCommandAsync(CancellationToken cancellation)
        {
            var line = new StringBuilder(128);
            bool overflow = false;
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!Console.KeyAvailable)
                {
                    await Task.Delay(50, cancellation).ConfigureAwait(false);
                    continue;
                }
                var key = Console.ReadKey(intercept: true);
                if (key.KeyChar is '\x1a' or '\x04') return null;
                if (key.Key == ConsoleKey.Enter) return overflow ? string.Empty : line.ToString();
                if (overflow) continue;
                if (key.Key == ConsoleKey.Backspace)
                {
                    if (line.Length > 0) line.Length--;
                }
                else if (line.Length == MaximumCommandCharacters) overflow = true;
                else if (key.KeyChar != '\0') line.Append(key.KeyChar);
            }
        }
    }

    internal sealed class CliBreakpointSummary
    {
        private readonly object _gate = new();
        private readonly BreakpointTargetScope _scope;
        private readonly BreakpointCheckpointFlags _stages;
        private readonly Dictionary<Guid, BreakpointStage> _pauseStages = new();
        private readonly Dictionary<BreakpointStage, PhaseCounts> _counts = new();
        private int _skipped;
        private int _refusedEdits;

        internal CliBreakpointSummary(BreakpointOperator target)
        {
            ArgumentNullException.ThrowIfNull(target);
            _scope = target.Plan.Scope;
            _stages = target.Stages;
        }

        internal void Record(BreakpointPause pause)
        {
            lock (_gate)
            {
                RecordPause(pause);
            }
        }

        internal void Record(BreakpointOperatorView snapshot)
        {
            lock (_gate)
            {
                foreach (BreakpointPause pause in snapshot.Pending)
                {
                    RecordPause(pause);
                }
            }
        }

        internal void Record(Guid pauseId, BreakpointDecisionStatus status, bool resume)
        {
            lock (_gate)
            {
                RecordDecision(pauseId, status, resume);
            }
        }

        internal void Record(
            BreakpointOperatorView snapshot,
            IReadOnlyList<BreakpointBatchDecisionItem> items,
            bool resume)
        {
            lock (_gate)
            {
                foreach (BreakpointPause pause in snapshot.Pending)
                {
                    RecordPause(pause);
                }
                foreach (BreakpointBatchDecisionItem item in items)
                {
                    RecordDecision(item.PauseId, item.Status, resume);
                }
            }
        }

        internal CliBreakpointReport Snapshot()
        {
            lock (_gate)
            {
                var phases = new List<CliBreakpointPhaseReport>(3);
                Add(BreakpointCheckpointFlags.Request, BreakpointStage.Request, "Request");
                Add(BreakpointCheckpointFlags.MockResponse, BreakpointStage.MockResponse, "MockResponse");
                Add(BreakpointCheckpointFlags.ForwardedResponse, BreakpointStage.OriginResponse, "OriginResponse");
                return new(_scope.ToString(), phases.AsReadOnly(), _skipped, _refusedEdits);

                void Add(BreakpointCheckpointFlags flag, BreakpointStage stage, string name)
                {
                    if ((_stages & flag) == 0)
                    {
                        return;
                    }
                    PhaseCounts counts = Counts(stage);
                    phases.Add(new(name, counts.Paused, counts.Resumed, counts.Aborted));
                }
            }
        }

        private void RecordPause(BreakpointPause pause)
        {
            if (_pauseStages.TryAdd(pause.Id, pause.Stage))
            {
                Counts(pause.Stage).Paused++;
            }
        }

        internal void RecordEditRefusal()
        {
            lock (_gate)
            {
                _refusedEdits++;
            }
        }

        private void RecordDecision(Guid pauseId, BreakpointDecisionStatus status, bool resume)
        {
            if (status != BreakpointDecisionStatus.Accepted)
            {
                _skipped++;
                return;
            }
            if (_pauseStages.TryGetValue(pauseId, out BreakpointStage stage))
            {
                if (resume)
                {
                    Counts(stage).Resumed++;
                }
                else
                {
                    Counts(stage).Aborted++;
                }
            }
        }

        private PhaseCounts Counts(BreakpointStage stage)
        {
            if (!_counts.TryGetValue(stage, out PhaseCounts counts))
            {
                counts = new();
                _counts.Add(stage, counts);
            }
            return counts;
        }

        private sealed class PhaseCounts
        {
            internal int Paused { get; set; }
            internal int Resumed { get; set; }
            internal int Aborted { get; set; }
        }
    }
}
