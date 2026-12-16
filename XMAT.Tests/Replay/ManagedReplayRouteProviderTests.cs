// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Drawing;
using System.Reflection;
using System.Windows.Threading;
using XMAT.ApplicationServices;
using XMAT.Models;
using XMAT.Operations.Replay;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Replay
{
    [Collection(CaptureUiApplicationCollection.Name)]
    public sealed class ManagedReplayRouteProviderTests
    {
        private readonly CaptureUiApplicationFixture _application;

        public ManagedReplayRouteProviderTests(CaptureUiApplicationFixture application) => _application = application;

        [Fact]
        public Task GetRoutes_HidesPermanentNonDestinations_ShowsUnavailableRunningWebCaptures_AndUsesDescriptorEndpoint() =>
            _application.RunAsync(() =>
            {
                var model = new CaptureAppModel(Dispatcher.CurrentDispatcher);
                TestContext available = Context("A very long route name " + new string('x', 100), running: true);
                ManagedReplayRouteState state = Route(available.Controller);
                SetRoute(available.Controller, state);
                TestContext unavailable = Context("Transitioning", running: true);
                TestContext stopped = Context("Stopped", running: false);
                TestContext readOnly = Context(CaptureAppModel.ReplayContextName, running: true, readOnly: true);
                model.CaptureDeviceContexts.Add(available);
                model.CaptureDeviceContexts.Add(unavailable);
                model.CaptureDeviceContexts.Add(stopped);
                model.CaptureDeviceContexts.Add(readOnly);
                var provider = new ManagedReplayRouteProvider(model, Dispatcher.CurrentDispatcher);

                IReadOnlyList<ManagedReplayRouteChoice> routes = provider.GetRoutes();

                Assert.Equal(2, routes.Count);
                ManagedReplayRouteChoice listed = routes[0];
                Assert.True(listed.IsEligible);
                Assert.Equal((state.CaptureId, (Guid?)state.RunId, state.Proxy.ToString()),
                    (listed.CaptureId, listed.RunId, listed.Endpoint));
                Assert.True(listed.DisplayName.Length <= ManagedReplayRouteProvider.MaximumDisplayNameCharacters);
                Assert.Equal(ManagedReplayRouteAvailability.Unavailable, routes[1].Availability);
                Assert.Null(routes[1].RunId);
                Assert.Throws<InvalidOperationException>(routes[1].ToSelection);
                state.Invalidate();
                return Task.CompletedTask;
            });

        [Fact]
        public Task TryAcquire_RequiresExactRunAcrossRenameRestartRemovalAndDuplicateNames_OnTheUiThread() =>
            _application.RunAsync(async () =>
            {
                var model = new CaptureAppModel(Dispatcher.CurrentDispatcher);
                TestContext first = Context("Duplicate", running: true);
                TestContext second = Context("Duplicate", running: true);
                ManagedReplayRouteState firstRoute = Route(first.Controller);
                ManagedReplayRouteState secondRoute = Route(second.Controller);
                SetRoute(first.Controller, firstRoute);
                SetRoute(second.Controller, secondRoute);
                model.CaptureDeviceContexts.Add(first);
                model.CaptureDeviceContexts.Add(second);
                var provider = new ManagedReplayRouteProvider(model, Dispatcher.CurrentDispatcher);
                ManagedReplayRouteChoice[] choices = provider.GetRoutes().ToArray();
                ManagedReplayRouteSelection frozen = choices[1].ToSelection();

                second.DeviceName = "Renamed";
                using (ManagedReplayRouteAcquisition acquired = provider.TryAcquire(frozen))
                {
                    Assert.NotNull(acquired);
                    Assert.Equal((secondRoute.CaptureId, secondRoute.RunId),
                        (acquired.Lease.CaptureId, acquired.Lease.RunId));
                }

                Assert.Null(provider.TryAcquire(frozen with { RunId = Guid.NewGuid() }));
                secondRoute.Invalidate();
                ManagedReplayRouteState restarted = Route(second.Controller);
                SetRoute(second.Controller, restarted);
                Assert.Null(provider.TryAcquire(frozen));

                Assert.True(model.CaptureDeviceContexts.Remove(second));
                TestContext replacement = Context("Renamed", running: true);
                ManagedReplayRouteState replacementRoute = Route(replacement.Controller);
                SetRoute(replacement.Controller, replacementRoute);
                model.CaptureDeviceContexts.Add(replacement);
                Assert.Null(provider.TryAcquire(frozen));

                await Assert.ThrowsAsync<InvalidOperationException>(() => Task.Run(provider.GetRoutes));
                firstRoute.Invalidate();
                restarted.Invalidate();
                replacementRoute.Invalidate();
            });

        private static TestContext Context(string name, bool running, bool readOnly = false)
        {
            var controller = new WebServiceDeviceCaptureController(
                name,
                DeviceType.GenericProxyDevice,
                readOnly,
                new ProxyPortPool());
            controller.IsRunning = running;
            return new TestContext(name, controller) { IsReadOnly = readOnly };
        }

        private static ManagedReplayRouteState Route(WebServiceDeviceCaptureController controller)
        {
            Assert.True(ReplayProxy.TryParse("http://127.0.0.1:8080", out ReplayProxy proxy));
            return new ManagedReplayRouteState(
                controller.SourceStamp.SourceId,
                Guid.NewGuid(),
                proxy,
                (_, _, _) => throw new ManagedReplayRouteException(ReplayOperation.ManagedRouteClosedCode));
        }

        private static void SetRoute(WebServiceDeviceCaptureController controller, ManagedReplayRouteState route) =>
            typeof(WebServiceDeviceCaptureController)
                .GetField("_managedReplayRoute", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(controller, route);

        private sealed class TestContext(
            string name,
            WebServiceDeviceCaptureController controller) : ICaptureDeviceContext
        {
            internal WebServiceDeviceCaptureController Controller { get; } = controller;

            public DeviceType DeviceType => DeviceType.GenericProxyDevice;
            public CaptureType CaptureType => CaptureType.WebProxy;
            public string DeviceName { get; set; } = name;
            public bool IsSelected { get; set; }
            public bool IsReadOnly { get; set; }
            public Color DeviceColor { get; set; }
            public IDeviceCaptureController CaptureController => Controller;
        }
    }
}
