// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using XMAT.Models;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;

namespace XMAT.ApplicationServices
{
    // Dispatcher-bound observation of one catalog/source identity;
    // never lists, acquires, connects, or crosses processes.
    internal sealed class ManagedReplayRouteObserver : IManagedReplayRouteObserver
    {
        private readonly CaptureAppModel _model;
        private readonly Dispatcher _dispatcher;

        internal ManagedReplayRouteObserver(CaptureAppModel model, Dispatcher dispatcher)
        {
            _model = model ?? throw new ArgumentNullException(nameof(model));
            _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        }

        public Task<ManagedReplayRouteObservation> ObserveAsync(ManagedReplayRouteQuery query, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(query);
            return ApplicationDispatch.RunOnUiAsync<ManagedReplayRouteObservation>(
                _dispatcher, () => ObserveOnUiAsync(query, cancellationToken)).WaitAsync(cancellationToken);
        }

        private async Task<ManagedReplayRouteObservation> ObserveOnUiAsync(
            ManagedReplayRouteQuery query, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sources = await _model.CaptureQueries.GetSourcesAsync(cancellationToken);
            if (!sources.Any(source => source.Id == query.SourceId))
                throw new CaptureDataException(CaptureDataError.SourceChanged);
            cancellationToken.ThrowIfCancellationRequested();

            // Re-resolve by catalog identity after the wait.
            var context = _model.CaptureDeviceContexts.FirstOrDefault(
                context => _model.CaptureCatalog.DescribeTarget(context).Id == query.CaptureId);
            if (context == null || !_model.HasInvestigationSource(context, query.SourceId))
                throw new CaptureDataException(CaptureDataError.DetailNotFound);
            var capture = _model.CaptureCatalog.DescribeTarget(context);
            if (query.ExpectedCaptureRevision is long revision && capture.Revision != revision)
                throw new CaptureDataException(CaptureDataError.SourceChanged);
            var (runId, availability) = Observe(context);
            if (availability == ManagedReplayObservedAvailability.Available && query.ExpectedRunId is Guid expected &&
                runId != expected)
                availability = ManagedReplayObservedAvailability.StaleRun;
            return new(capture.Id, capture.Revision, capture.CaptureEpoch, runId, availability);
        }

        private static (Guid? RunId, ManagedReplayObservedAvailability Availability) Observe(ICaptureDeviceContext context)
        {
            if (context.IsReadOnly || context.CaptureType != CaptureType.WebProxy)
                return (null, ManagedReplayObservedAvailability.Unavailable);
            if (context.CaptureController is not WebServiceDeviceCaptureController controller)
                return (null, ManagedReplayObservedAvailability.Unobservable);
            if (!controller.IsRunning)
                return (null, ManagedReplayObservedAvailability.Unavailable);
            var (runId, eligible) = controller.ObserveManagedReplayRoute();
            if (runId is Guid run)
                return (run, ManagedReplayObservedAvailability.Available);
            return (null, eligible
                ? ManagedReplayObservedAvailability.Unavailable
                : ManagedReplayObservedAvailability.IneligibleListener);
        }
    }
}
