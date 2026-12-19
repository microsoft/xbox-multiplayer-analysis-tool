// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace XMAT.Operations.Captures
{
    internal sealed record BreakpointBatchDecisionRequest(
        BreakpointOperator Target,
        BreakpointOperatorView Snapshot,
        bool Resume);

    internal sealed record BreakpointBatchDecisionItem(
        Guid PauseId,
        BreakpointDecisionStatus Status);

    internal sealed record BreakpointBatchDecisionResult(
        long Generation,
        long SnapshotVersion,
        IReadOnlyList<BreakpointBatchDecisionItem> Items);

    internal sealed class BreakpointBatchDecisionOperation :
        IOperation<BreakpointBatchDecisionRequest, BreakpointBatchDecisionResult>
    {
        internal const string CancelledCode = "capture.breakpoint.batch.cancelled";

        public Task<OperationResult<BreakpointBatchDecisionResult>> ExecuteAsync(
            BreakpointBatchDecisionRequest request,
            OperationContext context,
            CancellationToken cancellationToken) =>
            Task.FromResult(Decide(request, cancellationToken));

        internal static OperationResult<BreakpointBatchDecisionResult> Decide(
            BreakpointBatchDecisionRequest request,
            CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(request.Snapshot);
            Guid[] ids = request.Snapshot.Pending.Select(pause => pause.Id).ToArray();
            if (cancellationToken.IsCancellationRequested)
            {
                var unmade = ids
                    .Select(id => new BreakpointBatchDecisionItem(id, BreakpointDecisionStatus.NotMade))
                    .ToArray();
                return new OperationResult<BreakpointBatchDecisionResult>(
                    OperationOutcome.Cancelled,
                    new(
                        request.Snapshot.Generation,
                        request.Snapshot.Version,
                        Array.AsReadOnly(unmade)),
                    [new(
                        CancelledCode,
                        OperationDiagnosticSeverity.Error,
                        "The batch decision was cancelled before it was made.")]);
            }
            bool admitted;
            IReadOnlyList<BreakpointBatchDecisionItem> items;
            if (request.Target == null)
            {
                admitted = false;
                items = Array.AsReadOnly(ids
                    .Select(id => new BreakpointBatchDecisionItem(id, BreakpointDecisionStatus.RunEnded))
                    .ToArray());
            }
            else
            {
                admitted = request.Target.TryDecide(
                    request.Snapshot.Generation,
                    ids,
                    request.Resume,
                    out items);
            }
            var result = new BreakpointBatchDecisionResult(
                request.Snapshot.Generation,
                request.Snapshot.Version,
                items);
            return admitted
                ? OperationResult<BreakpointBatchDecisionResult>.Success(result)
                : new OperationResult<BreakpointBatchDecisionResult>(
                    OperationOutcome.PrerequisiteMissing,
                    result,
                    [new(
                        BreakpointDecisionOperation.RunEndedCode,
                        OperationDiagnosticSeverity.Error,
                        "The breakpoint run has ended. No decisions were applied.")]);
        }
    }
}
