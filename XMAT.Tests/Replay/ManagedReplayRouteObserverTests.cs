// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using System.Drawing;
using System.Net;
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
    // What Agent Access's replay preview may know of a managed route: the capture named by the Agent catalog (never its
    // SourceStamp or a name) while its source holds it, its current run or why none, acquiring and starting nothing.
    [Collection(CaptureUiApplicationCollection.Name)]
    public sealed class ManagedReplayRouteObserverTests
    {
        private readonly CaptureUiApplicationFixture _application;

        public ManagedReplayRouteObserverTests(CaptureUiApplicationFixture application) => _application = application;

        [Fact]
        public Task TheCatalogsCapture_IsObservedWithinItsSourceAndNeverAcquired() =>
            _application.RunAsync(async () =>
            {
                using var database = CaptureInvestigationTestData.WebDatabase();
                var model = new CaptureAppModel(Dispatcher.CurrentDispatcher) { ActiveDatabase = database };
                var capture = new ScriptCaptureContext("observed capture");
                model.CaptureDeviceContexts.Add(capture);
                var source = (await model.CaptureQueries.GetSourcesAsync()).Single().Id;
                var observer = new ManagedReplayRouteObserver(model, Dispatcher.CurrentDispatcher);
                ManagedReplayRouteState route = Publish(capture.Controller);
                try
                {
                    var described = model.CaptureCatalog.DescribeTarget(capture);
                    var expected = new ManagedReplayRouteObservation(
                        described.Id, described.Revision, described.CaptureEpoch, route.RunId,
                        ManagedReplayObservedAvailability.Available);
                    Assert.Equal(expected, await observer.ObserveAsync(new(source, described.Id), CancellationToken.None));
                    Assert.Equal(expected, await Task.Run(() => observer.ObserveAsync(new(source, described.Id), CancellationToken.None)));
                    Assert.Equal(expected, await observer.ObserveAsync(
                        new(source, described.Id, described.Revision, route.RunId), CancellationToken.None));

                    // Another identity than the catalog's is no capture of the source, and another source is not current.
                    Assert.NotEqual(capture.Controller.SourceStamp.SourceId, described.Id);
                    Assert.Equal(CaptureDataError.DetailNotFound, await Refusal(observer, new(source, capture.Controller.SourceStamp.SourceId)));
                    Assert.Equal(CaptureDataError.DetailNotFound, await Refusal(observer, new(source, source)));
                    Assert.Equal(CaptureDataError.SourceChanged, await Refusal(observer, new(Guid.NewGuid(), described.Id)));
                    Assert.Equal(CaptureDataError.SourceChanged, await Refusal(observer, new(source, described.Id, described.Revision + 1)));

                    // A current route of another run than the expected one is that run, reported stale, never taken for it.
                    var stale = await observer.ObserveAsync(new(source, described.Id, ExpectedRunId: Guid.NewGuid()), CancellationToken.None);
                    Assert.Equal((ManagedReplayObservedAvailability.StaleRun, (Guid?)route.RunId), (stale.Availability, stale.ObservedRunId));

                    Assert.Equal(0, Leases(route));
                    Assert.True(route.IsCurrent);
                }
                finally
                {
                    route.Invalidate();
                    capture.Controller.IsRunning = false;
                }
            });

        // Unobservable only for a held capture whose route this host can't see; another source's capture isn't found.
        [Fact]
        public Task EachCaptureOfTheSource_HasItsKnownAvailability() =>
            _application.RunAsync(async () =>
            {
                using var database = CaptureInvestigationTestData.WebDatabase();
                using var other = CaptureInvestigationTestData.WebDatabase();
                var model = new CaptureAppModel(Dispatcher.CurrentDispatcher) { ActiveDatabase = database };
                var stopped = new ScriptCaptureContext("stopped capture");
                var unpublished = new ScriptCaptureContext("unpublished capture");
                var imported = new ScriptCaptureContext("imported capture", readOnly: true);
                var foreign = new ObservedContext(CaptureType.WebProxy);
                var trace = new ObservedContext(CaptureType.NetworkTrace);
                foreach (var context in new ICaptureDeviceContext[] { stopped, unpublished, imported, foreign, trace })
                    model.CaptureDeviceContexts.Add(context);
                model.NotifyCaptureDataRebound(imported, database);
                unpublished.Controller.IsRunning = true;
                imported.Controller.IsRunning = true;
                var source = (await model.CaptureQueries.GetSourcesAsync()).Single().Id;
                var observer = new ManagedReplayRouteObserver(model, Dispatcher.CurrentDispatcher);
                async Task<ManagedReplayRouteObservation> Observe(ICaptureDeviceContext context) =>
                    await observer.ObserveAsync(new(source, model.CaptureCatalog.DescribeTarget(context).Id), CancellationToken.None);
                try
                {
                    foreach (var context in new ICaptureDeviceContext[] { stopped, unpublished, imported, trace })
                    {
                        var observed = await Observe(context);
                        Assert.Equal((ManagedReplayObservedAvailability.Unavailable, (Guid?)null), (observed.Availability, observed.ObservedRunId));
                    }
                    Assert.Equal(ManagedReplayObservedAvailability.Unobservable, (await Observe(foreign)).Availability);

                    // A route that ended is no route; a stopped capture has none to report.
                    ManagedReplayRouteState ended = Publish(stopped.Controller);
                    ended.Invalidate();
                    Assert.Equal(ManagedReplayObservedAvailability.Unavailable, (await Observe(stopped)).Availability);
                    ManagedReplayRouteState current = Publish(unpublished.Controller);
                    unpublished.Controller.IsRunning = false;
                    Assert.Equal(ManagedReplayObservedAvailability.Unavailable, (await Observe(unpublished)).Availability);
                    current.Invalidate();

                    model.NotifyCaptureDataRebound(foreign, other);
                    Assert.Equal(CaptureDataError.DetailNotFound, await Refusal(
                        observer, new(source, model.CaptureCatalog.DescribeTarget(foreign).Id)));
                }
                finally
                {
                    stopped.Controller.IsRunning = false;
                    unpublished.Controller.IsRunning = false;
                    imported.Controller.IsRunning = false;
                }
            });

        // The new run, never reported as the expected earlier one, with a new revision and epoch that the old one refuses.
        [Fact]
        public Task ARestartBetweenObservations_IsSeen() =>
            _application.RunAsync(async () =>
            {
                using var database = CaptureInvestigationTestData.WebDatabase();
                var model = new CaptureAppModel(Dispatcher.CurrentDispatcher) { ActiveDatabase = database };
                var capture = new ScriptCaptureContext("restarted capture");
                model.CaptureDeviceContexts.Add(capture);
                var source = (await model.CaptureQueries.GetSourcesAsync()).Single().Id;
                var observer = new ManagedReplayRouteObserver(model, Dispatcher.CurrentDispatcher);
                ManagedReplayRouteState first = Publish(capture.Controller);
                ManagedReplayRouteState second = null;
                try
                {
                    var id = model.CaptureCatalog.DescribeTarget(capture).Id;
                    var before = await observer.ObserveAsync(new(source, id), CancellationToken.None);
                    first.Invalidate();
                    capture.Controller.IsRunning = false;
                    second = Publish(capture.Controller);

                    var after = await observer.ObserveAsync(new(source, id, ExpectedRunId: first.RunId), CancellationToken.None);
                    Assert.Equal(
                        (ManagedReplayObservedAvailability.StaleRun, (Guid?)second.RunId),
                        (after.Availability, after.ObservedRunId));
                    Assert.NotEqual(before.CaptureRevision, after.CaptureRevision);
                    Assert.NotEqual(before.CaptureEpoch, after.CaptureEpoch);
                    Assert.Equal(CaptureDataError.SourceChanged, await Refusal(observer, new(source, id, before.CaptureRevision)));
                }
                finally
                {
                    first.Invalidate();
                    second?.Invalidate();
                    capture.Controller.IsRunning = false;
                }
            });

        // Only a running listener on neither a wildcard nor loopback is ineligible; one without a published route, or a
        // stopped capture, is unavailable. Metadata only: nothing is bound, started or acquired.
        [Fact]
        public Task AListenerThatNoRouteReaches_IsIneligible() =>
            _application.RunAsync(async () =>
            {
                using var database = CaptureInvestigationTestData.WebDatabase();
                var model = new CaptureAppModel(Dispatcher.CurrentDispatcher) { ActiveDatabase = database };
                var capture = new ScriptCaptureContext("bound capture");
                model.CaptureDeviceContexts.Add(capture);
                var source = (await model.CaptureQueries.GetSourcesAsync()).Single().Id;
                var observer = new ManagedReplayRouteObserver(model, Dispatcher.CurrentDispatcher);
                var id = model.CaptureCatalog.DescribeTarget(capture).Id;
                async Task<ManagedReplayRouteObservation> ObserveOn(string address)
                {
                    using (ListenOn(capture.Controller, IPAddress.Parse(address)))
                        return await observer.ObserveAsync(new(source, id), CancellationToken.None);
                }

                capture.Controller.IsRunning = true;
                try
                {
                    var ineligible = await ObserveOn("192.0.2.10");
                    Assert.Equal(
                        (ManagedReplayObservedAvailability.IneligibleListener, (Guid?)null),
                        (ineligible.Availability, ineligible.ObservedRunId));
                    Assert.Equal(ManagedReplayObservedAvailability.IneligibleListener, (await ObserveOn("2001:db8::10")).Availability);
                    Assert.Equal(ManagedReplayObservedAvailability.Unavailable, (await ObserveOn("0.0.0.0")).Availability);
                    Assert.Equal(ManagedReplayObservedAvailability.Unavailable, (await ObserveOn("::")).Availability);
                    Assert.Equal(ManagedReplayObservedAvailability.Unavailable, (await ObserveOn("127.0.0.1")).Availability);
                    Assert.Equal(ManagedReplayObservedAvailability.Unavailable, (await ObserveOn("::1")).Availability);

                    capture.Controller.IsRunning = false;
                    Assert.Equal(ManagedReplayObservedAvailability.Unavailable, (await ObserveOn("192.0.2.10")).Availability);
                }
                finally
                {
                    capture.Controller.IsRunning = false;
                }
            });

        // Metadata only: nothing is bound, started or stopped; disposing it restores the controller's own proxy.
        internal static IDisposable ListenOn(WebServiceDeviceCaptureController controller, IPAddress address)
        {
            var proxy = new WebServiceProxy();
            proxy.SetListenEndpoint(address, 8888);
            var state = typeof(WebServiceProxy).GetField("_state", BindingFlags.Instance | BindingFlags.NonPublic);
            var attached = typeof(WebServiceDeviceCaptureController).GetField("_webProxy", BindingFlags.Instance | BindingFlags.NonPublic);
            var previous = attached.GetValue(controller);
            state.SetValue(proxy, ProxyState.Running);
            attached.SetValue(controller, proxy);
            return new Restoring(() =>
            {
                attached.SetValue(controller, previous);
                state.SetValue(proxy, ProxyState.Stopped);
            });
        }

        private static async Task<CaptureDataError> Refusal(ManagedReplayRouteObserver observer, ManagedReplayRouteQuery query) =>
            (await Assert.ThrowsAsync<CaptureDataException>(() => observer.ObserveAsync(query, CancellationToken.None))).Error;

        // Publishes a route of a new run on the controller as a start does, then marks it running.
        private static ManagedReplayRouteState Publish(WebServiceDeviceCaptureController controller)
        {
            Assert.True(ReplayProxy.TryParse("http://127.0.0.1:8080", out ReplayProxy proxy));
            var route = new ManagedReplayRouteState(
                controller.SourceStamp.SourceId,
                Guid.NewGuid(),
                proxy,
                (_, _, _) => throw new InvalidOperationException("An observation opened a managed connection."));
            typeof(WebServiceDeviceCaptureController)
                .GetField("_managedReplayRoute", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(controller, route);
            controller.IsRunning = true;
            return route;
        }

        // The leases that the route has given and not had back.
        private static int Leases(ManagedReplayRouteState route) =>
            (int)typeof(ManagedReplayRouteState).GetField("_leases", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(route);

        private sealed class ObservedContext(CaptureType captureType) : ICaptureDeviceContext
        {
            public DeviceType DeviceType => DeviceType.GenericProxyDevice;
            public CaptureType CaptureType => captureType;
            public string DeviceName => "observed " + captureType;
            public bool IsSelected { get; set; }
            public bool IsReadOnly { get; set; }
            public Color DeviceColor { get; set; }
            public IDeviceCaptureController CaptureController { get; } = new RunningController();
        }

        // A running capture of a kind whose route this host cannot see.
        private sealed class RunningController : IDeviceCaptureController
        {
            public bool IsRunning => true;
            public ICaptureMethod CaptureMethod => null;
            public object Parameters => null;

            public event PropertyChangedEventHandler PropertyChanged
            {
                add { }
                remove { }
            }

            public void Initialize()
            {
            }

            public void LoadCaptures(IEnumerable<IDataset> tables)
            {
            }

            public void ClearAllCaptures()
            {
            }

            public Task<bool> CanCloseAsync() => Task.FromResult(true);

            public Task CloseAsync() => Task.CompletedTask;
        }

        private sealed class Restoring(Action restore) : IDisposable
        {
            public void Dispose() => restore();
        }
    }
}
