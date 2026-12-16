// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using XMAT.Operations.Replay;

namespace XMAT.SharedInterfaces
{
    internal enum ManagedReplayRouteAvailability
    {
        Available,
        IneligibleListener,
        Unavailable,
        StaleRun,
    }

    // DisplayName and Endpoint are bounded display text, never identity.
    internal sealed record ManagedReplayRouteSelection(
        Guid CaptureId,
        Guid RunId,
        string DisplayName,
        string Endpoint);

    internal sealed record ManagedReplayRouteChoice(
        Guid CaptureId,
        Guid? RunId,
        string DisplayName,
        string Endpoint,
        ManagedReplayRouteAvailability Availability)
    {
        internal bool IsEligible =>
            Availability == ManagedReplayRouteAvailability.Available &&
            CaptureId != Guid.Empty &&
            RunId is Guid runId &&
            runId != Guid.Empty;

        internal ManagedReplayRouteSelection ToSelection()
        {
            if (!IsEligible || RunId is not Guid runId)
            {
                throw new InvalidOperationException("Only an available managed replay route can be selected.");
            }

            return new ManagedReplayRouteSelection(
                CaptureId,
                runId,
                DisplayName ?? string.Empty,
                Endpoint ?? string.Empty);
        }

        internal static ManagedReplayRouteChoice Stale(ManagedReplayRouteSelection selection)
        {
            ArgumentNullException.ThrowIfNull(selection);
            return new ManagedReplayRouteChoice(
                selection.CaptureId,
                selection.RunId,
                selection.DisplayName,
                selection.Endpoint,
                ManagedReplayRouteAvailability.StaleRun);
        }
    }

    // Sole owner of an acquired lease.
    internal sealed class ManagedReplayRouteAcquisition : IDisposable
    {
        private ManagedReplayRouteLease _lease;

        internal ManagedReplayRouteAcquisition(
            ManagedReplayRouteSelection route,
            ManagedReplayRouteLease lease)
        {
            ArgumentNullException.ThrowIfNull(route);
            ArgumentNullException.ThrowIfNull(lease);
            if (route.CaptureId != lease.CaptureId || route.RunId != lease.RunId)
            {
                lease.Dispose();
                throw new ArgumentException("The acquired route does not match its lease.", nameof(route));
            }

            Route = route;
            _lease = lease;
        }

        internal ManagedReplayRouteSelection Route { get; }

        internal ManagedReplayRouteLease Lease =>
            Volatile.Read(ref _lease) ??
            throw new ObjectDisposedException(nameof(ManagedReplayRouteAcquisition));

        public void Dispose() => Interlocked.Exchange(ref _lease, null)?.Dispose();
    }

    internal interface IManagedReplayRouteProvider
    {
        IReadOnlyList<ManagedReplayRouteChoice> GetRoutes();

        ManagedReplayRouteAcquisition TryAcquire(ManagedReplayRouteSelection selection);
    }
}
