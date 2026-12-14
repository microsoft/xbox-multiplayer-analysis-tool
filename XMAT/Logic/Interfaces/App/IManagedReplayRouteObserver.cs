// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Threading;
using System.Threading.Tasks;

namespace XMAT.SharedInterfaces
{
    // Descriptive availability only, never send authority;
    // expected-run mismatch is distinct from unavailable/unobservable.
    internal enum ManagedReplayObservedAvailability
    {
        Available,
        Unavailable,
        StaleRun,
        IneligibleListener,
        Unobservable,
    }

    // CaptureId is the Agent catalog identity; SourceId must still hold it.
    internal sealed record ManagedReplayRouteQuery(
        Guid SourceId, Guid CaptureId, long? ExpectedCaptureRevision = null, Guid? ExpectedRunId = null);

    // Observation contains identity/revision/epoch/current run and availability only.
    internal sealed record ManagedReplayRouteObservation(
        Guid CaptureId,
        long CaptureRevision,
        long CaptureEpoch,
        Guid? ObservedRunId,
        ManagedReplayObservedAvailability Availability);

    // Metadata-only observation; stale revision/source throws SourceChanged and absent capture throws DetailNotFound.
    internal interface IManagedReplayRouteObserver
    {
        Task<ManagedReplayRouteObservation> ObserveAsync(ManagedReplayRouteQuery query, CancellationToken cancellationToken);
    }
}
