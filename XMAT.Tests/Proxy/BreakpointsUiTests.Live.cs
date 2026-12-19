// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Windows;
using System.Windows.Controls.Primitives;
using XMAT.DataAbstractionLayer;
using XMAT.Models;
using XMAT.Operations.Captures;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Proxy
{
    // A running capture's Breakpoints tab: Start arms, Stop ends, and its own proxy pauses real loopback requests.
    public sealed partial class BreakpointsUiTests
    {
        private static readonly TimeSpan LivePatience = TimeSpan.FromSeconds(30);

        private static ResponseIntervention BreakpointAborted => new(ResponseInterventionKind.BreakpointAborted);

        // Pauses list in order; one shows in the capture list, one resumes, one aborts; the next Start is another run.
        [Fact]
        public void LiveStart_PausesRequestsThatTheTabShowsResumesAndAborts()
        {
            Run(window =>
            {
                using var tab = new LiveTab(window, newLook: false);
                string url = tab.Origin.Url("/paused");
                Assert.Equal(CaptureConnectionView.StartTraceText, tab.View.StartButton.Content);
                tab.ApplyPausing(url, BreakpointStage.Request);
                Assert.Equal(CaptureConnectionView.StartWithBreakpointsText, tab.View.StartButton.Content);

                tab.Start();
                long generation = tab.Controller.Breakpoints.Operator.Generation;
                Assert.Equal(Text("BREAKPOINTS_STATUS_ARMED_REQUEST", url, tab.Endpoint), tab.Editor.StatusText.Text);
                Assert.Equal(Text("BREAKPOINTS_INDICATOR_ARMED"), tab.View.BreakpointStatus.Text);

                Task<HttpResponseMessage> resumed = tab.Send("/paused");
                tab.Paused(1);
                Task<HttpResponseMessage> aborted = tab.Send("/paused");
                BreakpointPauseRow[] rows = tab.Paused(2);
                Assert.Equal(rows.Select(paused => paused.RequestNumber), Numbers(tab.Editor));
                Assert.Empty(tab.Origin.Requests);
                Assert.Equal(Text("BREAKPOINTS_INDICATOR_PAUSED", 2), tab.View.BreakpointStatus.Text);
                Assert.Equal(BreakpointsPresenter.Counted("BREAKPOINTS_PAUSED", 2), tab.Editor.QueueText.Text);

                ProxyConnectionModel listed = null;
                PumpUntil(() => (listed = tab.Controller.ProxyConnections.ByKey(rows[0].Row)) != null,
                    "The paused request has no row in the capture list.", LivePatience);
                tab.Editor.PauseGrid.SelectedItem = rows[0];
                WpfTestHost.Pump();
                Click(tab.Editor.ShowRequestButton);
                WpfTestHost.Pump();
                Assert.Same(listed, tab.View.ConnectionList.SelectedItem);
                Assert.Equal((long)rows[0].RequestNumber, listed.RequestNumber);
                Assert.True(tab.View.ReqestResponseTab.IsSelected);
                tab.View.BreakpointsTab.IsSelected = true;
                WpfTestHost.Pump();
                Assert.Same(rows[0], tab.Editor.PauseGrid.SelectedItem);

                Assert.Equal((HttpStatusCode.OK, "origin-ok"), tab.Decide(rows[0], resumed, true, "BREAKPOINTS_RESUMED_REQUEST"));
                Assert.Same(rows[1], tab.Editor.PauseGrid.SelectedItem);
                Assert.Single(tab.Origin.Requests);
                Assert.Equal((HttpStatusCode.Forbidden, string.Empty),
                    tab.Decide(rows[1], aborted, false, "BREAKPOINTS_ABORTED_REQUEST"));
                Assert.Single(tab.Origin.Requests);

                tab.Stop();
                Assert.Equal(CaptureConnectionView.StartWithBreakpointsText, tab.View.StartButton.Content);
                Assert.Equal(Text("BREAKPOINTS_STATUS_STOPPED_ARMS"), tab.Editor.StatusText.Text);
                Assert.Equal(Text("BREAKPOINTS_INDICATOR_LOCAL"), tab.View.BreakpointStatus.Text);

                tab.Start();
                long next = tab.Controller.Breakpoints.Operator.Generation;
                Assert.NotEqual(generation, next);
                Task<HttpResponseMessage> again = tab.Send("/paused");
                BreakpointPauseRow row = Assert.Single(tab.Paused(1));
                Assert.Equal(next, row.Generation);
                Assert.Equal((HttpStatusCode.OK, "origin-ok"), tab.Decide(row, again, true, "BREAKPOINTS_RESUMED_REQUEST"));
                tab.Stop();

                Assert.Equal(new[] { ResponseIntervention.None, ResponseIntervention.None, BreakpointAborted },
                    tab.Interventions("/paused"));
                Assert.Equal(2, tab.Messages.All.Count);
            });
        }

        // The tab notes that while armed; Resume sends the server's response and Abort answers 403 instead.
        [Fact]
        public void LiveStart_PausesOriginResponsesAfterTheOriginAnswers()
        {
            Run(window =>
            {
                using var tab = new LiveTab(window, newLook: true);
                string url = tab.Origin.Url("/answered");
                tab.ApplyPausing(url, BreakpointStage.OriginResponse);
                Assert.False(tab.Editor.OriginNote.IsVisible);

                tab.Start();
                Assert.False(tab.Editor.OriginNote.IsVisible);
                Assert.Equal(Text("BREAKPOINTS_STATUS_ARMED_ORIGIN", url, tab.Endpoint), tab.Editor.StatusText.Text);
                Assert.Equal(Text("BREAKPOINTS_INDICATOR_ARMED"), tab.View.BreakpointStatus.Text);

                Task<HttpResponseMessage> resumed = tab.Send("/answered");
                BreakpointPauseRow first = Assert.Single(tab.Paused(1));
                Assert.Equal(BreakpointStage.OriginResponse, first.Stage);
                Assert.True(tab.Editor.OriginNote.IsVisible);
                Assert.Equal(Text("BREAKPOINTS_ORIGIN_NOTE"), tab.Editor.OriginNote.Text);
                Assert.Single(tab.Origin.Requests);
                Assert.Equal((HttpStatusCode.OK, "origin-ok"), tab.Decide(first, resumed, true, "BREAKPOINTS_RESUMED_RESPONSE"));
                Assert.False(tab.Editor.OriginNote.IsVisible);

                Task<HttpResponseMessage> aborted = tab.Send("/answered");
                BreakpointPauseRow second = Assert.Single(tab.Paused(1));
                Assert.True(tab.Editor.OriginNote.IsVisible);
                Assert.Equal(2, tab.Origin.Requests.Count);
                Assert.Equal((HttpStatusCode.Forbidden, string.Empty),
                    tab.Decide(second, aborted, false, "BREAKPOINTS_ABORTED_ORIGIN"));
                Assert.False(tab.Editor.OriginNote.IsVisible);

                tab.Stop();
                Assert.False(tab.Editor.OriginNote.IsVisible);
                Assert.Equal(new[] { ResponseIntervention.None, BreakpointAborted }, tab.Interventions("/answered"));
                Assert.Single(tab.Messages.All);
            });
        }

        // An AutoResponder rule's answer and the unmatched 404 pause; a request forwarded to its server never pauses here.
        [Fact]
        public void LiveStart_PausesLocalAnswersBeforeTheyAreSent()
        {
            Run(window =>
            {
                using var tab = new LiveTab(window, newLook: true);
                string url = tab.Origin.Url("/mocked");
                var rule = new AutoResponderRule(url, "*", 200, string.Empty, "local reply", 0);
                tab.Controller.AutoResponder.Add(rule);
                tab.ApplyPausing(url, BreakpointStage.MockResponse);

                tab.Start();
                Assert.Equal(Text("BREAKPOINTS_STATUS_ARMED_MOCK", url, tab.Endpoint), tab.Editor.StatusText.Text);

                Task<HttpResponseMessage> aborted = tab.Send("/mocked");
                BreakpointPauseRow first = Assert.Single(tab.Paused(1));
                Assert.Equal(BreakpointStage.MockResponse, first.Stage);
                Assert.Equal((HttpStatusCode.Forbidden, string.Empty),
                    tab.Decide(first, aborted, false, "BREAKPOINTS_ABORTED_MOCK"));

                Task<HttpResponseMessage> mocked = tab.Send("/mocked");
                Assert.Equal((HttpStatusCode.OK, "local reply"),
                    tab.Decide(Assert.Single(tab.Paused(1)), mocked, true, "BREAKPOINTS_RESUMED_RESPONSE"));

                tab.Controller.AutoResponder.Remove(rule);
                tab.Controller.AutoResponder.LocalNotFound = true;
                Task<HttpResponseMessage> missed = tab.Send("/mocked");
                Assert.Equal((HttpStatusCode.NotFound, string.Empty),
                    tab.Decide(Assert.Single(tab.Paused(1)), missed, true, "BREAKPOINTS_RESUMED_RESPONSE"));
                Assert.Empty(tab.Origin.Requests);

                tab.Controller.AutoResponder.LocalNotFound = false;
                Assert.Equal((HttpStatusCode.OK, "origin-ok"), tab.Reply(tab.Send("/mocked")));
                Assert.Empty(tab.Presenter.Rows);
                Assert.Single(tab.Origin.Requests);

                tab.Stop();
                Assert.Equal(
                    new[]
                    {
                        ResponseIntervention.None, ResponseIntervention.ForAutoResponder(rule.Id),
                        ResponseIntervention.AutoResponderMiss, BreakpointAborted,
                    },
                    tab.Interventions("/mocked"));
                Assert.Single(tab.Messages.All);
            });
        }

        // The tab and indicator say so, matching requests close without a response, and the next Stop ends it.
        [Fact]
        public void LiveStart_WhosePausesCannotBeShownRevokesTheRunWhileTheCaptureGoesOn()
        {
            Run(window =>
            {
                using var tab = new LiveTab(window, newLook: true);
                string url = tab.Origin.Url("/unseen");
                tab.ApplyPausing(url, BreakpointStage.Request);
                tab.Start();
                int calls = 0;
                void Fail()
                {
                    if (++calls == 1)
                    {
                        throw new InvalidOperationException("The pause could not be shown.");
                    }
                }
                tab.Presenter.Reconciling += Fail;
                try
                {
                    tab.ClosedWithoutReply(tab.Send("/unseen", HttpMethod.Post, DroppedRequests.EmptyBody()));
                    PumpUntil(() => tab.Presenter.IsRevoked, "The run was not revoked.", LivePatience);

                    Assert.True(tab.Controller.IsRunning);
                    Assert.False(tab.Presenter.IsArmed);
                    Assert.Equal(Text("BREAKPOINTS_STATUS_REVOKED", url), tab.Editor.StatusText.Text);
                    Assert.Equal(Text("BREAKPOINTS_HEADER_REVOKED"), tab.View.BreakpointsTab.Header);
                    Assert.Equal(Text("BREAKPOINTS_INDICATOR_REVOKED"), tab.View.BreakpointStatus.Text);
                    Assert.Empty(tab.Editor.PauseGrid.Items);

                    tab.ClosedWithoutReply(tab.Send("/unseen", HttpMethod.Post, DroppedRequests.EmptyBody()));
                    Assert.Equal((HttpStatusCode.OK, "origin-ok"), tab.Reply(tab.Send("/other")));
                    Assert.Equal(new[] { "/other" }, tab.Origin.Requests.Select(observed => observed.Path));
                    Assert.Equal(1, calls);
                }
                finally
                {
                    tab.Presenter.Reconciling -= Fail;
                }

                tab.Stop();
                Assert.False(tab.Presenter.IsRevoked);
                Assert.Equal(Text("BREAKPOINTS_INDICATOR_LOCAL"), tab.View.BreakpointStatus.Text);
                IReadOnlyList<IDataRecord> closed = tab.Capture.RowsFor("/unseen");
                Assert.Equal(2, closed.Count);
                Assert.All(closed, record => Assert.Equal(
                    ResponseIntervention.BreakpointRevoked, WebProxyCaptureSchema.ReadResponseIntervention(record)));
                Assert.Equal(ResponseIntervention.None,
                    WebProxyCaptureSchema.ReadResponseIntervention(tab.Capture.RowFor("/other")));
                Assert.Single(tab.Messages.All);
            });
        }

        // The tab shows it on the UI thread, where the failure ends the run as a failure of its own updates does.
        [Fact]
        public void LiveRun_WhoseViewFromAnotherThreadCannotBeShownIsRevoked()
        {
            Run(window =>
            {
                using var tab = new LiveTab(window, newLook: true);
                string url = tab.Origin.Url("/unseen");
                tab.ApplyPausing(url, BreakpointStage.Request);
                tab.Start();
                BreakpointOperator run = tab.Controller.Breakpoints.Operator;
                int calls = 0;
                void Fail()
                {
                    if (++calls == 1)
                    {
                        throw new InvalidOperationException("The pause could not be shown.");
                    }
                }
                tab.Presenter.Reconciling += Fail;
                try
                {
                    // Holding the UI thread until another thread applied the same view leaves only the refresh to show it.
                    Task<HttpResponseMessage> sent = tab.Send("/unseen", HttpMethod.Post, DroppedRequests.EmptyBody());
                    Assert.True(SpinWait.SpinUntil(() => run.Snapshot().Pending.Count == 1, LivePatience),
                        "The request did not pause.");
                    var shower = new Thread(() => tab.Controller.Breakpoints.ApplyView(run.Snapshot()));
                    shower.Start();
                    Assert.True(shower.Join(Patience));
                    Assert.Equal(0, calls);

                    PumpUntil(() => tab.Presenter.IsRevoked, "The run was not revoked.", LivePatience);
                    Assert.Equal(1, calls);
                    Assert.True(tab.Controller.IsRunning);
                    Assert.Empty(tab.Presenter.Rows);
                    tab.ClosedWithoutReply(sent);
                }
                finally
                {
                    tab.Presenter.Reconciling -= Fail;
                }

                tab.Stop();
                Assert.False(tab.Presenter.IsRevoked);
            });
        }

        // Its requests still pause, and showing the capture again follows its run and lists every pause.
        [Fact]
        public void LiveRun_GoesOnWhileTheViewShowsAnotherCaptureOrNone()
        {
            Run(window =>
            {
                using var tab = new LiveTab(window, newLook: true);
                tab.ApplyPausing(tab.Origin.Url("/held"), BreakpointStage.Request);
                tab.Start();
                var sent = new List<Task<HttpResponseMessage>> { tab.Send("/held") };
                tab.Paused(1);

                var other = NewCapture();
                tab.View.DataContext = Context(other);
                WpfTestHost.Pump();
                Follows(BreakpointsPresenter.For(other), tab.Presenter);
                sent.Add(tab.Send("/held"));
                tab.Paused(2);
                Assert.Empty(Numbers(tab.Editor));

                tab.View.DataContext = tab.Context;
                WpfTestHost.Pump();
                Follows(tab.Presenter, BreakpointsPresenter.For(other));
                Assert.Equal(tab.Presenter.Rows.Select(paused => paused.RequestNumber), Numbers(tab.Editor));

                window.Content = null;
                WpfTestHost.Pump();
                Assert.Equal(new[] { 0, 0, 0, 0 }, Handlers(tab.Presenter));
                sent.Add(tab.Send("/held"));
                tab.Paused(3);

                window.Content = tab.View;
                WpfTestHost.Pump();
                Assert.Equal(new[] { 1, 1, 1, 1 }, Handlers(tab.Presenter));
                BreakpointPauseRow[] rows = tab.Presenter.Rows.ToArray();
                Assert.Equal(rows.Select(paused => paused.RequestNumber), Numbers(tab.Editor));
                Assert.False(tab.Presenter.IsRevoked);
                Assert.True(tab.Presenter.IsArmed);
                Assert.Empty(tab.Origin.Requests);

                for (int index = 0; index < rows.Length; index++)
                {
                    Assert.Equal((HttpStatusCode.OK, "origin-ok"),
                        tab.Decide(rows[index], sent[index], true, "BREAKPOINTS_RESUMED_REQUEST"));
                }
                Assert.Equal(3, tab.Origin.Requests.Count);
                tab.Stop();
                Assert.Single(tab.Messages.All);
            });
        }

        // Nothing is armed, and requests go straight to their servers.
        [Fact]
        public void LiveStart_OfALocalTestCaptureListensOnThisPcWithoutPausing()
        {
            Run(window =>
            {
                using var tab = new LiveTab(window, newLook: false);
                tab.Editor.LocalTestBox.IsChecked = true;
                Click(tab.Editor.ApplyButton);
                Assert.Equal(Text("BREAKPOINTS_APPLIED"), tab.Editor.NoticeText.Text);
                Assert.Equal(new BreakpointConfiguration(true, false, null), tab.Controller.Breakpoints.Configuration);
                Assert.Equal(CaptureConnectionView.StartTraceText, tab.View.StartButton.Content);

                tab.Start();
                Assert.Null(tab.Controller.Breakpoints.Operator);
                Assert.Equal(Text("BREAKPOINTS_STATUS_UNARMED"), tab.Editor.StatusText.Text);
                Assert.Equal(Text("BREAKPOINTS_INDICATOR_LOCAL"), tab.View.BreakpointStatus.Text);
                Assert.Equal((HttpStatusCode.OK, "origin-ok"), tab.Reply(tab.Send("/local")));
                Assert.Empty(tab.Presenter.Rows);

                tab.Stop();
                Assert.Equal(CaptureConnectionView.StartTraceText, tab.View.StartButton.Content);
                Assert.Single(tab.Messages.All);
            });
        }

        // Start's warning, owned by the window, says why and starts nothing; the applied setup stays for a later Start.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Start_ThatCannotArmSaysWhyAndStartsNothing(bool newLook)
        {
            Run(window =>
            {
                var listener = new CaptureDeviceTestData.DeviceListener();
                var controller = new WebServiceDeviceCaptureController(
                    "other proxy", DeviceType.GenericProxyDevice, false, new ProxyPortPool(), proxyFactory: () => listener)
                {
                    Port = (ushort)ProxyTestHarness.GetAvailableProxyPort(),
                };
                controller.Initialize(deferPortAllocation: true);
                TestCaptureContext context = Context(controller);
                using var messages = new ShownMessages(window);
                CaptureAppModel.AppModel.CaptureDeviceContexts.Add(context);
                try
                {
                    CaptureConnectionView view = ShowCapture(window, context, newLook);
                    view.BreakpointsTab.IsSelected = true;
                    WpfTestHost.Pump();
                    ApplyPausing(view.BreakpointsEditor, "http://127.0.0.1:9/never", BreakpointStage.Request);
                    Assert.Equal(CaptureConnectionView.StartWithBreakpointsText, view.StartButton.Content);

                    Invoke(view.StartButton);
                    PumpUntil(() => messages.All.Count > 0 && !controller.IsTransitioning, "Start did not say why it cannot arm.");
                    WpfTestHost.Pump();

                    Assert.Equal(
                        new ShownMessage(window, Text("BREAKPOINTS_START_TITLE"), Text("BREAKPOINTS_START_UNAVAILABLE"),
                            MessageBoxImage.Warning),
                        Assert.Single(messages.All));
                    Assert.Equal(0, listener.StartCount);
                    Assert.Equal((false, false, false),
                        (controller.IsRunning, controller.IsTransitioning, view.StartButton.IsChecked == true));
                    Assert.Null(controller.Breakpoints.Operator);
                    Assert.True(controller.CanArmBreakpoints);
                    Assert.Equal(CaptureConnectionView.StartWithBreakpointsText, view.StartButton.Content);
                }
                finally
                {
                    window.Content = null;
                    WpfTestHost.Pump();
                    CaptureAppModel.AppModel.CaptureDeviceContexts.Remove(context);
                    WpfTestHost.Complete(controller.CloseAsync(), Patience);
                }
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Start_WithIneligibleGatewayBreakpointsRefusesBeforeListening(bool newLook)
        {
            Run(window =>
            {
                var listener = new CaptureDeviceTestData.DeviceListener();
                var controller = new WebServiceDeviceCaptureController(
                    "gateway proxy", DeviceType.GenericProxyDevice, false, new ProxyPortPool(),
                    proxyFactory: () => listener)
                {
                    Port = (ushort)ProxyTestHarness.GetAvailableProxyPort(),
                };
                controller.Initialize(deferPortAllocation: true);
                controller.ApplyBreakpointConfiguration(Pausing(BreakpointStage.Request));
                controller.SetGatewayConfiguration(GatewayConfiguration("http://gateway.test:8080"));
                TestCaptureContext context = Context(controller);
                using var messages = new ShownMessages(window);
                CaptureAppModel.AppModel.CaptureDeviceContexts.Add(context);
                try
                {
                    CaptureConnectionView view = ShowCapture(window, context, newLook);
                    Assert.Equal(CaptureConnectionView.StartTraceText, view.StartButton.Content);

                    Invoke(view.StartButton);
                    PumpUntil(() => messages.All.Count > 0 && !controller.IsTransitioning,
                        "Start did not explain why gateway breakpoints cannot arm.");

                    Assert.Equal(
                        new ShownMessage(
                            window,
                            Text("BREAKPOINTS_START_TITLE"),
                            Text("BREAKPOINTS_STATUS_GATEWAY_SCOPE_REQUIRED"),
                            MessageBoxImage.Warning),
                        Assert.Single(messages.All));
                    Assert.Equal(0, listener.StartCount);
                    Assert.False(controller.IsRunning);
                    Assert.Null(controller.Breakpoints.Operator);
                }
                finally
                {
                    window.Content = null;
                    WpfTestHost.Pump();
                    CaptureAppModel.AppModel.CaptureDeviceContexts.Remove(context);
                    WpfTestHost.Complete(controller.CloseAsync(), Patience);
                }
            });
        }

        private static void ApplyPausing(BreakpointsView editor, string url, BreakpointStage stage)
        {
            editor.PauseBox.IsChecked = true;
            editor.StageBox.SelectedIndex = BreakpointsPresenter.StageIndex(stage);
            editor.UrlBox.Text = url;
            Click(editor.ApplyButton);
            Assert.Equal(Text("BREAKPOINTS_APPLIED_PAUSING"), editor.NoticeText.Text);
            WpfTestHost.Pump();
        }

        private sealed record ShownMessage(Window Owner, string Caption, string Text, MessageBoxImage Icon);

        // Recorded and answered with the default button instead of shown; the window is the main window meanwhile.
        private sealed class ShownMessages : IDisposable
        {
            private readonly List<ShownMessage> _all = new();
            private readonly ResourceDictionary _spacing = new()
            {
                Source = new Uri("pack://application:,,,/XboxMultiplayerAnalysisTool;component/Styles/Spacing.xaml"),
            };
            private readonly Window _mainWindow;

            internal ShownMessages(Window window)
            {
                MessageWindow.ShowInWindows = (owner, text, caption, button, icon, defaultResult) =>
                {
                    _all.Add(new ShownMessage(owner, caption, text, icon));
                    return defaultResult;
                };
                MessageWindow.ShowModal = message =>
                {
                    _all.Add(new ShownMessage(message.Owner, message.Caption, message.Message, message.Severity));
                    message.DefaultButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    return message.Result;
                };
                Application.Current.Resources.MergedDictionaries.Add(_spacing);
                _mainWindow = Application.Current.MainWindow;
                Application.Current.MainWindow = window;
            }

            internal IReadOnlyList<ShownMessage> All => _all;

            public void Dispose()
            {
                MessageWindow.ShowInWindows = null;
                MessageWindow.ShowModal = null;
                Application.Current.Resources.MergedDictionaries.Remove(_spacing);
                Application.Current.MainWindow = _mainWindow;
            }
        }

        // A capture tab with its own proxy and a device that sends everything through it, showing its Breakpoints tab.
        private sealed class LiveTab : IDisposable
        {
            private readonly Window _window;
            private readonly bool _newLook;
            private readonly X509Certificate2 _certificate;
            private readonly CancellationTokenSource _limit;

            internal LiveTab(Window window, bool newLook)
            {
                _window = window;
                _newLook = newLook;
                try
                {
                    Messages = new ShownMessages(window);
                    Origin = WpfTestHost.Complete(Task.Run(() => LoopbackOrigin.StartAsync()), LivePatience);
                    _certificate = ProxyTestHarness.CreateCertificate();
                    Capture = LiveProxyCapture.Create(_certificate);
                    Context = BreakpointsUiTests.Context(Capture.Controller);
                    CaptureAppModel.AppModel.CaptureDeviceContexts.Add(Context);
                    View = ShowCapture(window, Context, newLook);
                    View.BreakpointsTab.IsSelected = true;
                    WpfTestHost.Pump();
                    Client = Capture.CreateClient();
                    _limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                }
                catch
                {
                    Dispose();
                    throw;
                }
            }

            internal ShownMessages Messages { get; }
            internal LoopbackOrigin Origin { get; }
            internal LiveProxyCapture Capture { get; }
            internal TestCaptureContext Context { get; }
            internal CaptureConnectionView View { get; }
            internal HttpClient Client { get; }
            internal WebServiceDeviceCaptureController Controller => Capture.Controller;
            internal BreakpointsView Editor => View.BreakpointsEditor;
            internal BreakpointsPresenter Presenter => BreakpointsPresenter.For(Controller);
            internal string Endpoint => $"127.0.0.1:{Capture.Port}";

            internal void ApplyPausing(string url, BreakpointStage stage) => BreakpointsUiTests.ApplyPausing(Editor, url, stage);

            // Through the toolbar, whose Start says where devices send their traffic.
            internal void Start()
            {
                int before = Messages.All.Count;
                Invoke(View.StartButton);
                PumpUntil(() => Messages.All.Count > before && !Controller.IsTransitioning && View.StartButton.IsEnabled,
                    "The capture did not start.", LivePatience);
                WpfTestHost.Pump();
                Assert.Equal(
                    new ShownMessage(_newLook ? _window : null, Text("GENERIC_DEVICE_PROXY_INFO_CAPTION"),
                        Text("GENERIC_DEVICE_PROXY_INFO_MESSAGE", "127.0.0.1", Capture.Port, PublicUtilities.StorageDirectoryPath),
                        MessageBoxImage.Information),
                    Assert.Single(Messages.All.Skip(before)));
                Assert.True(Controller.IsRunning);
                Assert.Equal(IPAddress.Loopback, Capture.Proxy.ListenAddress);
                Assert.True(View.StartButton.IsChecked);
                Assert.Equal(CaptureConnectionView.StopTraceText, View.StartButton.Content);
            }

            // Through the toolbar; Stop ends the run without a message.
            internal void Stop()
            {
                int before = Messages.All.Count;
                Invoke(View.StartButton);
                PumpUntil(() => !Controller.IsRunning && !Controller.IsTransitioning && View.StartButton.IsChecked != true &&
                    View.StartButton.IsEnabled && !Presenter.IsArmed, "The capture did not stop.", LiveProxyCapture.StopBudget);
                WpfTestHost.Pump();
                Assert.Equal(before, Messages.All.Count);
                Assert.Null(Controller.Breakpoints.Operator);
                Assert.Empty(Presenter.Rows);
            }

            internal Task<HttpResponseMessage> Send(string path, HttpMethod method = null, HttpContent content = null)
            {
                string url = Origin.Url(path);
                CancellationToken limit = _limit.Token;
                return Task.Run(async () =>
                {
                    using var request = new HttpRequestMessage(method ?? HttpMethod.Get, url) { Content = content };
                    return await Client.SendAsync(request, limit);
                });
            }

            internal (HttpStatusCode Status, string Body) Reply(Task<HttpResponseMessage> sent) =>
                WpfTestHost.Complete(Task.Run(async () =>
                {
                    using HttpResponseMessage response = await sent;
                    return (Status: response.StatusCode, Body: await response.Content.ReadAsStringAsync());
                }), LivePatience);

            internal void ClosedWithoutReply(Task<HttpResponseMessage> sent) =>
                WpfTestHost.Complete(Task.Run(() => DroppedRequests.AssertClosedWithoutReplyAsync(sent)), LivePatience);

            internal BreakpointPauseRow[] Paused(int count)
            {
                PumpUntil(() => Presenter.Rows.Count == count, $"{count} requests did not pause.", LivePatience);
                return Presenter.Rows.ToArray();
            }

            // Resumes or aborts ROW with the tab's button, which says NOTICE about it at once, then gets the reply to SENT.
            internal (HttpStatusCode Status, string Body) Decide(
                BreakpointPauseRow row, Task<HttpResponseMessage> sent, bool resume, string notice)
            {
                Editor.PauseGrid.SelectedItem = row;
                WpfTestHost.Pump();
                Click(resume ? Editor.ResumeButton : Editor.AbortButton);
                Assert.Equal(Text(notice, row.RequestNumber), Editor.NoticeText.Text);
                Assert.DoesNotContain(row, Presenter.Rows);
                WpfTestHost.Pump();
                return Reply(sent);
            }

            internal ResponseIntervention[] Interventions(string path) =>
                Capture.RowsFor(path).Select(WebProxyCaptureSchema.ReadResponseIntervention)
                    .OrderBy(intervention => intervention.Kind).ToArray();

            // Every step is attempted, and a failure is only traced, so that cleanup never hides the test's own failure.
            public void Dispose()
            {
                Attempt(() =>
                {
                    _window.Content = null;
                    WpfTestHost.Pump();
                });
                Attempt(() => _limit?.Cancel());
                Attempt(() =>
                {
                    if (Capture != null)
                    {
                        WpfTestHost.Complete(Capture.DisposeAsync().AsTask(), LiveProxyCapture.StopBudget + TimeSpan.FromSeconds(10));
                    }
                });
                Attempt(() =>
                {
                    if (Context != null)
                    {
                        CaptureAppModel.AppModel.CaptureDeviceContexts.Remove(Context);
                    }
                });
                Attempt(() => _limit?.Dispose());
                Attempt(() => Client?.Dispose());
                Attempt(() =>
                {
                    if (Origin != null)
                    {
                        WpfTestHost.Complete(Task.Run(() => Origin.DisposeAsync().AsTask()), LivePatience);
                    }
                });
                Attempt(() => _certificate?.Dispose());
                Attempt(() => Messages?.Dispose());
            }

            private static void Attempt(Action step)
            {
                try
                {
                    step();
                }
                catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
                {
                    Trace.WriteLine($"Cleaning up a live capture tab failed: {exception.GetType().Name}: {exception.Message}");
                }
            }
        }
    }
}
