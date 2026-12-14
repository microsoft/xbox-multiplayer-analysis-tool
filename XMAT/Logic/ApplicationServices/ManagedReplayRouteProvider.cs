// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Windows.Threading;
using XMAT.Models;
using XMAT.Operations.Replay;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;

namespace XMAT.ApplicationServices
{
    internal sealed class ManagedReplayRouteProvider : IManagedReplayRouteProvider
    {
        internal const int MaximumDisplayNameCharacters = 64;

        private readonly CaptureAppModel _model;
        private readonly Dispatcher _dispatcher;

        internal ManagedReplayRouteProvider(CaptureAppModel model, Dispatcher dispatcher)
        {
            _model = model ?? throw new ArgumentNullException(nameof(model));
            _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        }

        public IReadOnlyList<ManagedReplayRouteChoice> GetRoutes()
        {
            ApplicationDispatch.VerifyUiAccess(_dispatcher);
            var choices = new List<ManagedReplayRouteChoice>();
            foreach (ICaptureDeviceContext context in _model.CaptureDeviceContexts)
            {
                if (context.IsReadOnly ||
                    context.CaptureController is not WebServiceDeviceCaptureController { IsRunning: true } controller)
                {
                    continue;
                }

                string name = UntrustedText.ShowParts(
                    MaximumDisplayNameCharacters,
                    context.DeviceName ?? string.Empty);
                if (controller.TryGetManagedReplayRoute(out ManagedReplayRouteDescriptor route))
                {
                    choices.Add(new ManagedReplayRouteChoice(
                        route.CaptureId,
                        route.RunId,
                        name,
                        route.ProxyUrl,
                        ManagedReplayRouteAvailability.Available));
                }
                else
                {
                    choices.Add(new ManagedReplayRouteChoice(
                        controller.SourceStamp.SourceId,
                        null,
                        name,
                        null,
                        ManagedReplayRouteAvailability.Unavailable));
                }
            }

            return choices;
        }

        public ManagedReplayRouteAcquisition TryAcquire(ManagedReplayRouteSelection selection)
        {
            ApplicationDispatch.VerifyUiAccess(_dispatcher);
            ArgumentNullException.ThrowIfNull(selection);
            if (selection.CaptureId == Guid.Empty || selection.RunId == Guid.Empty)
            {
                return null;
            }

            foreach (ICaptureDeviceContext context in _model.CaptureDeviceContexts)
            {
                if (context.IsReadOnly ||
                    context.CaptureController is not WebServiceDeviceCaptureController { IsRunning: true } controller ||
                    controller.SourceStamp.SourceId != selection.CaptureId ||
                    !controller.TryGetManagedReplayRoute(out ManagedReplayRouteDescriptor route) ||
                    route.CaptureId != selection.CaptureId ||
                    route.RunId != selection.RunId)
                {
                    continue;
                }

                ManagedReplayRouteLease lease;
                try
                {
                    lease = controller.AcquireManagedReplayRoute();
                }
                catch (InvalidOperationException)
                {
                    return null;
                }
                if (lease == null)
                {
                    return null;
                }

                if (lease.CaptureId != selection.CaptureId || lease.RunId != selection.RunId)
                {
                    lease.Dispose();
                    return null;
                }

                string name = UntrustedText.ShowParts(
                    MaximumDisplayNameCharacters,
                    context.DeviceName ?? string.Empty);
                return new ManagedReplayRouteAcquisition(
                    new ManagedReplayRouteSelection(route.CaptureId, route.RunId, name, route.ProxyUrl),
                    lease);
            }

            return null;
        }
    }
}
