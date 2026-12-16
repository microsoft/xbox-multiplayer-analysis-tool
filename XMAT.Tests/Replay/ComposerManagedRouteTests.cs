// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Globalization;
using System.Net;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using XMAT.Models;
using XMAT.Operations;
using XMAT.Operations.Replay;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Replay
{
    [Collection(CaptureUiApplicationCollection.Name)]
    public sealed class ComposerManagedRouteTests
    {
        private const string Url = "http://127.0.0.1:8081/item";

        private readonly CaptureUiApplicationFixture _application;

        public ComposerManagedRouteTests(CaptureUiApplicationFixture application) => _application = application;

        static ComposerManagedRouteTests() => Localization.LoadLanguage("en-us");

        [Theory]
        [InlineData("Light")]
        [InlineData("Dark")]
        public Task RouteRow_IsDirectByDefault_AndTheOriginalFallbackIsReadableAndSelectable(string theme) =>
            _application.RunAsync(() =>
            {
                bool previousLook = LookState.Current.IsNewLook;
                RequestComposerWindow window = null;
                try
                {
                    LookState.Current.IsNewLook = false;
                    ResourceDictionary look = ThemeManager.CreateLook(newLook: false);
                    ThemeManager.LoadTheme(look, theme, newLook: false, highContrast: false);
                    window = RequestComposerWindow.ForNewRequest(confirm: NoQuestion);
                    window.Resources.MergedDictionaries.Add(look);
                    ChoiceCard direct = Find<ChoiceCard>(window, "DirectRouteCard");
                    ChoiceCard proxy = Find<ChoiceCard>(window, "ProxyRouteCard");
                    TextBox proxyText = Find<TextBox>(window, "ProxyText");

                    Assert.Equal(RequestComposerWindow.ComposerRouteKind.Direct, window.SelectedRoute);
                    Assert.True(direct.IsChecked == true);
                    Assert.NotNull(direct.Foreground);
                    Assert.Equal(
                        Localization.GetLocalizedString("COMPOSER_ROUTE_DIRECT"),
                        UIElementAutomationPeer.CreatePeerForElement(direct).GetName());
                    Assert.False(proxyText.IsTabStop);

                    window.Left = -12000;
                    window.Top = -12000;
                    window.Show();
                    Assert.NotNull(direct.Style);
                    _ = direct.ApplyTemplate();
                    Ellipse selected = Assert.IsType<Ellipse>(
                        direct.Template.FindName("ChoiceDot", direct));
                    Assert.Equal(Visibility.Visible, selected.Visibility);
                    Assert.NotNull(selected.Fill);
                    Assert.True(proxyText.Focus());
                    WpfTestHost.Pump();

                    Assert.Equal(RequestComposerWindow.ComposerRouteKind.ExplicitProxy, window.SelectedRoute);
                    Assert.True(proxy.IsChecked == true);
                    Assert.True(proxyText.IsTabStop);
                }
                finally
                {
                    LookState.Current.IsNewLook = previousLook;
                    window?.Close();
                }

                return Task.CompletedTask;
            });

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task RouteKeyboardUsesTabArrowsAndSpace_WithoutStealingExistingAltKeys(bool newLook) =>
            _application.RunAsync(async () =>
            {
                bool previousLook = LookState.Current.IsNewLook;
                RequestComposerWindow window = null;
                try
                {
                    LookState.Current.IsNewLook = newLook;
                    ResourceDictionary look = ThemeManager.CreateLook(newLook);
                    ThemeManager.LoadTheme(look, "Light", newLook, highContrast: false);
                    window = RequestComposerWindow.ForNewRequest(confirm: NoQuestion);
                    window.Resources.MergedDictionaries.Add(look);
                    window.Left = -12000;
                    window.Top = -12000;
                    window.Show();
                    WpfTestHost.Pump();
                    ChoiceCard direct = Find<ChoiceCard>(window, "DirectRouteCard");
                    ChoiceCard proxy = Find<ChoiceCard>(window, "ProxyRouteCard");
                    ChoiceCard managed = Find<ChoiceCard>(window, "ManagedRouteCard");
                    Assert.All(
                        new[] { direct, proxy, managed },
                        card => Assert.Empty(UIElementAutomationPeer.CreatePeerForElement(card).GetAccessKey()));

                    Assert.True(direct.Focus());
                    Press(direct, Key.Right);
                    Assert.True(proxy.IsChecked == true);
                    Press(proxy, Key.Right);
                    Assert.True(managed.IsChecked == true);
                    Press(managed, Key.Left);
                    Assert.True(proxy.IsChecked == true);
                    Assert.True(direct.Focus());
                    PressSpace(direct);
                    Assert.True(direct.IsChecked == true);

                    Assert.False(Press(window, Key.D, system: true));
                    Assert.False(Press(window, Key.C, system: true));
                    Assert.True(direct.IsChecked == true);
                    Assert.Equal("Buil_d form...", Find<Button>(window, "BuildFormButton").Content);
                    Assert.Equal("Save as cURL s_cript...", Find<Button>(window, "SaveCurlButton").Content);
                    PresentationSource scope = PresentationSource.FromVisual(window);
                    Assert.NotNull(scope);
                    Assert.True(AccessKeyManager.IsKeyRegistered(scope, "D"));
                    Assert.True(AccessKeyManager.IsKeyRegistered(scope, "C"));
                    IReadOnlyList<char> listedKeys =
                        AccessKeyTestHelper.Keys(window, visibleOnly: true);
                    foreach ((string name, string key) in new[]
                    {
                        ("ConnectToBox", "T"),
                        ("ClientCertificateBox", "E"),
                        ("WindowsAuthBox", "W"),
                        ("FollowRedirectsBox", "O"),
                        ("InspectSessionBox", "I"),
                    })
                    {
                        CheckBox option = Find<CheckBox>(window, name);
                        string text = Assert.IsType<string>(option.Content);
                        Assert.Contains("_", text, StringComparison.Ordinal);
                        Assert.True(AccessKeyManager.IsKeyRegistered(scope, key));
                        string shown = text.Replace("_", string.Empty, StringComparison.Ordinal);
                        Assert.Single(listedKeys, listed => listed == key[0]);
                        Assert.Equal(shown, AutomationProperties.GetName(option));
                        Assert.Equal(
                            shown,
                            UIElementAutomationPeer.CreatePeerForElement(option).GetName());
                    }
                    foreach ((string name, string key) in new[]
                    {
                        ("ConnectToBox", "T"),
                        ("ClientCertificateBox", "E"),
                        ("WindowsAuthBox", "W"),
                    })
                    {
                        CheckBox option = Find<CheckBox>(window, name);
                        option.IsChecked = false;
                        Assert.False(AccessKeyManager.ProcessKey(scope, key, isMultiple: false));
                        Assert.True(option.IsChecked == true);
                        option.IsChecked = false;
                    }
                    Assert.Equal(0, RoutedHandlerCount(window, Keyboard.PreviewKeyDownEvent));

                    Find<TextBox>(window, "UrlBox").Text = Url;
                    MultipartFormWindow form = null;
                    window.ShowFormDialog = dialog => form = dialog;
                    var saveOpened = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    window.ChooseCurlScriptPath = () =>
                    {
                        saveOpened.TrySetResult();
                        return null;
                    };
                    RequestComposerWindow.ComposerRouteKind route = window.SelectedRoute;

                    // False: the match that ran was the last; the form opening proves that it was the only one.
                    Assert.False(AccessKeyManager.ProcessKey(scope, "D", isMultiple: false));
                    Assert.NotNull(form);
                    Assert.Equal(route, window.SelectedRoute);
                    form.Close();

                    Assert.False(AccessKeyManager.ProcessKey(scope, "C", isMultiple: false));
                    await saveOpened.Task.WaitAsync(GateCapture.Wait);
                    Assert.Equal(route, window.SelectedRoute);
                }
                finally
                {
                    window?.Close();
                    LookState.Current.IsNewLook = previousLook;
                }
            });

        [Fact]
        public Task ManagedSend_AcquiresBeforeCheck_UsesOneExactConsent_AndRecordsRouteProvenance() =>
            _application.RunAsync(async () =>
            {
                using var provider = new TestRouteProvider();
                using var direct = new CountingHandler();
                using var client = new RequestReplayClient(new HttpClient(direct));
                var model = new CaptureAppModel(Dispatcher.CurrentDispatcher);
                var questions = new List<string>();
                var target = new ReplayRecordingTarget(model, action => Dispatcher.CurrentDispatcher.Invoke(action));
                var window = RequestComposerWindow.ForNewRequest(
                    client,
                    message =>
                    {
                        Assert.Equal(1, provider.Acquisitions);
                        Assert.False(model.IsCaptureDataOperationRunning);
                        questions.Add(message);
                        return true;
                    },
                    target,
                    provider);
                try
                {
                    Find<TextBox>(window, "UrlBox").Text = Url;
                    Find<CheckBox>(window, "ConnectToBox").IsChecked = true;
                    Find<TextBox>(window, "ConnectToText").Text = "not an endpoint";
                    Find<CheckBox>(window, "ClientCertificateBox").IsChecked = true;
                    Find<CheckBox>(window, "WindowsAuthBox").IsChecked = true;
                    SelectManaged(window);
                    Assert.False(Find<CheckBox>(window, "ConnectToBox").IsEnabled);
                    Assert.False(Find<CheckBox>(window, "ClientCertificateBox").IsEnabled);
                    Assert.False(Find<CheckBox>(window, "WindowsAuthBox").IsEnabled);
                    string managedReason = Words("COMPOSER_ROUTE_MANAGED_OPTIONS_OFF");
                    Assert.All(
                        new Control[]
                        {
                            Find<ComboBox>(window, "HttpVersionBox"),
                            Find<CheckBox>(window, "ConnectToBox"),
                            Find<TextBox>(window, "ConnectToText"),
                            Find<CheckBox>(window, "ClientCertificateBox"),
                            Find<ComboBox>(window, "ClientCertificateList"),
                            Find<CheckBox>(window, "WindowsAuthBox"),
                        },
                        option =>
                        {
                            Assert.False(option.IsEnabled);
                            Assert.True(ToolTipService.GetShowOnDisabled(option));
                            Assert.Equal(managedReason, option.ToolTip);
                        });
                    Assert.Equal(
                        Visibility.Collapsed,
                        Find<TextBlock>(window, "ManagedOptionsText").Visibility);
                    Assert.Equal(
                        Words("COMPOSER_ROUTE_MANAGED_LIMIT"),
                        Find<ChoiceCard>(window, "ManagedRouteCard").Note);
                    ChoiceCard managedCard = Find<ChoiceCard>(window, "ManagedRouteCard");
                    Assert.Equal(
                        managedCard.Description + " " + managedCard.Note,
                        UIElementAutomationPeer.CreatePeerForElement(managedCard).GetHelpText());

                    await window.SendAsync().WaitAsync(GateCapture.Wait);

                    string route = RequestComposerWindow.ManagedRouteLabel(provider.Selection);
                    Assert.Equal(
                        Words("COMPOSER_CONFIRM_SEND", "GET", Url) + "\n\n" +
                            Words("COMPOSER_CONFIRM_MANAGED_ROUTE", route),
                        Assert.Single(questions));
                    Assert.Equal(0, direct.Calls);
                    ProxyConnectionModel row = Assert.Single(Replays(model).ProxyConnections);
                    Assert.Equal(ReplaySourceKind.Composed, row.Replay.Kind);
                    Assert.Equal(
                        (provider.Selection.CaptureId, provider.Selection.RunId),
                        (row.ManagedReplayRoute.CaptureId, row.ManagedReplayRoute.RunId));
                    Assert.NotNull(row.ManagedReplayRoute.ManagedSendId);
                    Assert.Null(row.ManagedReplayRoute.ManagedRefusal);
                    Assert.StartsWith(
                        Words("REPLAY_NOTE_MANAGED_ROUTE", provider.Selection.DisplayName),
                        row.ReplayNote,
                        StringComparison.Ordinal);
                }
                finally
                {
                    window.Close();
                    await RemoveAllAsync(model).WaitAsync(GateCapture.Wait);
                }
            });

        [Fact]
        public Task UnavailableOrStoppedSelection_FailsClosedWithoutCreatingADirectTransport() =>
            _application.RunAsync(async () =>
            {
                using var provider = new TestRouteProvider();
                using var direct = new CountingHandler();
                using var client = new RequestReplayClient(new HttpClient(direct));
                var window = RequestComposerWindow.ForNewRequest(client, NoQuestion, managedReplayRoutes: provider);
                try
                {
                    Find<TextBox>(window, "UrlBox").Text = Url;
                    SelectManaged(window);
                    provider.RefuseAcquisition = true;

                    await window.SendAsync().WaitAsync(GateCapture.Wait);

                    Assert.Equal(Words("COMPOSER_MANAGED_ROUTE_UNAVAILABLE"), Status(window));
                    Assert.Equal(0, direct.Calls);
                    Assert.Equal(RequestComposerWindow.ComposerRouteKind.ManagedCapture, window.SelectedRoute);
                    Assert.Equal(provider.Selection, window.SelectedManagedRoute);
                }
                finally
                {
                    window.Close();
                }
            });

        [Fact]
        public Task StopDuringConsent_FailsClosedWithoutDirectFallback() =>
            _application.RunAsync(async () =>
            {
                using var provider = new TestRouteProvider();
                using var direct = new CountingHandler();
                using var client = new RequestReplayClient(new HttpClient(direct));
                var window = RequestComposerWindow.ForNewRequest(
                    client,
                    _ =>
                    {
                        provider.Invalidate();
                        return true;
                    },
                    managedReplayRoutes: provider);
                try
                {
                    Find<TextBox>(window, "UrlBox").Text = Url;
                    SelectManaged(window);

                    await window.SendAsync().WaitAsync(GateCapture.Wait);

                    Assert.Equal(Words("COMPOSER_MANAGED_ROUTE_UNAVAILABLE"), Status(window));
                    Assert.Equal(0, direct.Calls);
                }
                finally
                {
                    window.Close();
                }
            });

        // The review names the capture acquired at the start; a Stop or a restart to a new run while it is asked fails the
        // confirmed send closed: nothing goes through the capture or directly, and no new run is adopted.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public Task ReviewedManagedSend_StopOrRebindWhileAsked_FailsClosedWithoutFallback(bool rebind) =>
            _application.RunAsync(async () =>
            {
                using var provider = new TestRouteProvider();
                using var direct = new CountingHandler();
                using var client = new RequestReplayClient(new HttpClient(direct));
                var questions = new List<string>();
                var window = RequestComposerWindow.ForNewRequest(
                    client,
                    message =>
                    {
                        questions.Add(message);
                        if (rebind)
                        {
                            provider.Restart();
                        }
                        else
                        {
                            provider.Invalidate();
                        }

                        return true;
                    },
                    managedReplayRoutes: provider);
                try
                {
                    Find<TextBox>(window, "UrlBox").Text = Url;
                    SelectManaged(window);
                    ManagedReplayRouteSelection frozen = provider.Selection;

                    await window.ReviewBeforeSendAsync().WaitAsync(GateCapture.Wait);

                    string question = Assert.Single(questions);
                    Assert.StartsWith(
                        Words("COMPOSER_REVIEW_SEND", "GET", Url) + "\n\n",
                        question,
                        StringComparison.Ordinal);
                    string route = RequestComposerWindow.ManagedRouteLabel(frozen);
                    Assert.EndsWith(
                        "\n\n" + Words("COMPOSER_CONFIRM_MANAGED_ROUTE", route) +
                            "\n\n" + Words("COMPOSER_REVIEW_QUESTION"),
                        question,
                        StringComparison.Ordinal);
                    Assert.DoesNotContain(Words("COMPOSER_REVIEW_DIRECT"), question, StringComparison.Ordinal);
                    Assert.Equal(Words("COMPOSER_MANAGED_ROUTE_UNAVAILABLE"), Status(window));
                    Assert.Equal(0, provider.Opens);
                    Assert.Equal(0, direct.Calls);
                    if (rebind)
                    {
                        Assert.NotEqual(frozen.RunId, provider.Selection.RunId);
                        Assert.NotEqual(provider.Selection, window.SelectedManagedRoute);
                    }
                }
                finally
                {
                    window.Close();
                }
            });

        // One question either way: Send's confirmation or the review instead, warning only of a data change and naming
        // the capture, the forced HTTP/1.1, the body and the run's limits. No sends nothing.
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public Task RiskyManagedSend_AsksExactlyOneCombinedQuestion(bool review) =>
            _application.RunAsync(async () =>
            {
                using var provider = new TestRouteProvider();
                using var direct = new CountingHandler();
                using var client = new RequestReplayClient(new HttpClient(direct));
                var questions = new List<string>();
                var window = RequestComposerWindow.ForNewRequest(
                    client,
                    message =>
                    {
                        questions.Add(message);
                        return false;
                    },
                    managedReplayRoutes: provider);
                try
                {
                    Find<TextBox>(window, "MethodBox").Text = "POST";
                    Find<TextBox>(window, "UrlBox").Text = Url;
                    SelectManaged(window);
                    string managed = Words(
                        "COMPOSER_CONFIRM_MANAGED_ROUTE",
                        RequestComposerWindow.ManagedRouteLabel(provider.Selection));

                    await (review ? window.ReviewBeforeSendAsync() : window.SendAsync()).WaitAsync(GateCapture.Wait);

                    Assert.Equal(
                        review
                            ? string.Join(
                                "\n\n",
                                Words("COMPOSER_REVIEW_SEND", "POST", Url),
                                Words("COMPOSER_REVIEW_UNSAFE") + " " + Words("COMPOSER_REVIEW_CANNOT_UNDO"),
                                string.Join(
                                    "\n",
                                    Words("COMPOSER_REVIEW_HTTP_VERSION", Words("COMPOSER_HTTP_VERSION_11")),
                                    Words("COMPOSER_REVIEW_NO_REDIRECTS"),
                                    Words("COMPOSER_REVIEW_BODY_NONE"),
                                    Words("COMPOSER_REVIEW_LIMITS", 30, 16)),
                                managed,
                                Words("COMPOSER_REVIEW_QUESTION"))
                            : Words("COMPOSER_CONFIRM_MESSAGE", "POST", Url) + "\n\n" + managed,
                        Assert.Single(questions));
                    Assert.Equal(0, provider.Opens);
                    Assert.Equal(0, direct.Calls);
                }
                finally
                {
                    window.Close();
                }
            });

        [Fact]
        public Task ClosingDuringManagedConfirmation_SendsNothingAndReleasesTheExactAcquisition() =>
            _application.RunAsync(async () =>
            {
                using var provider = new TestRouteProvider();
                using var client = new RequestReplayClient();
                RequestComposerWindow window = null;
                window = RequestComposerWindow.ForNewRequest(
                    client,
                    _ =>
                    {
                        window.Close();
                        return true;
                    },
                    managedReplayRoutes: provider);
                try
                {
                    Find<TextBox>(window, "UrlBox").Text = Url;
                    SelectManaged(window);

                    await window.SendAsync().WaitAsync(GateCapture.Wait);

                    Assert.Equal(0, provider.Opens);
                    Assert.Throws<ObjectDisposedException>(() =>
                    {
                        _ = provider.LastAcquisition.Lease;
                    });
                }
                finally
                {
                    window.Close();
                }
            });

        [Fact]
        public Task AbortedClose_StillShowsTheCancelledComposerOutcome() =>
            _application.RunAsync(async () =>
            {
                var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var server = new LoopbackHttpServer(_ =>
                {
                    arrived.TrySetResult();
                    return new LoopbackResponse(Hang: true);
                });
                CaptureAppModel model = null;
                RequestComposerWindow window = null;
                try
                {
                    model = new CaptureAppModel(Dispatcher.CurrentDispatcher);
                    var target = new ReplayRecordingTarget(
                        model,
                        action => Dispatcher.CurrentDispatcher.Invoke(action),
                        tableOf: _ => null);
                    window = RequestComposerWindow.ForNewRequest(
                        confirm: NoQuestion,
                        recording: target);
                    Find<TextBox>(window, "UrlBox").Text = server.Origin + "/closing";
                    Task sending = window.SendAsync();
                    await arrived.Task.WaitAsync(GateCapture.Wait);

                    Assert.True(await model.CanCloseAsync().WaitAsync(GateCapture.Wait));
                    model.CancelClosePreparation();
                    await sending.WaitAsync(GateCapture.Wait);

                    Assert.StartsWith(
                        Words("COMPOSER_CANCELLED_NOT_RECORDED", CaptureAppModel.ReplayContextName),
                        Status(window),
                        StringComparison.Ordinal);
                    Assert.DoesNotContain("Sending", Status(window), StringComparison.Ordinal);
                }
                finally
                {
                    window?.Close();
                    try
                    {
                        if (model != null)
                        {
                            await RemoveAllAsync(model).WaitAsync(GateCapture.Wait);
                        }
                    }
                    finally
                    {
                        await server.DisposeAsync().AsTask().WaitAsync(GateCapture.Wait);
                    }
                }
            });

        [Fact]
        public Task ManagedRoute_BlocksRawAndCurl_WhileDirectRawConnectToStillWorks() =>
            _application.RunAsync(async () =>
            {
                using var provider = new TestRouteProvider();
                var window = RequestComposerWindow.ForNewRequest(confirm: NoQuestion, managedReplayRoutes: provider);
                try
                {
                    Find<TextBox>(window, "UrlBox").Text = "https://127.0.0.1:8081/item";
                    SelectManaged(window);
                    Assert.False(Find<Button>(window, "CopyCurlButton").IsEnabled);
                    Assert.Equal(
                        Words("COMPOSER_CURL_MANAGED_ROUTE"),
                        Find<Button>(window, "CopyCurlButton").ToolTip);

                    await window.SwitchModeAsync().WaitAsync(GateCapture.Wait);

                    Assert.Equal(RequestComposerWindow.ComposerMode.Parsed, window.Mode);
                    Assert.Equal(Words("COMPOSER_RAW_CONVERT_MANAGED_ROUTE"), Status(window));

                    Find<ChoiceCard>(window, "DirectRouteCard").IsChecked = true;
                    Find<CheckBox>(window, "ConnectToBox").IsChecked = true;
                    Find<TextBox>(window, "ConnectToText").Text = "127.0.0.1:8443";
                    await window.SwitchModeAsync().WaitAsync(GateCapture.Wait);

                    Assert.Equal(RequestComposerWindow.ComposerMode.Raw, window.Mode);
                    Assert.True(Find<CheckBox>(window, "ConnectToBox").IsEnabled);
                }
                finally
                {
                    window.Close();
                }
            });

        [Fact]
        public Task ManagedRoute_ForcesHttp11_AndRestoresOnlyThePreviousVersionChoice() =>
            _application.RunAsync(() =>
            {
                using var provider = new TestRouteProvider();
                var window = RequestComposerWindow.ForNewRequest(confirm: NoQuestion, managedReplayRoutes: provider);
                bool previousLook = LookState.Current.IsNewLook;
                try
                {
                    ComboBox versions = Find<ComboBox>(window, "HttpVersionBox");
                    versions.SelectedItem = versions.Items.Cast<ComboBoxItem>()
                        .Single(item => Equals(item.Tag, ReplayHttpVersion.Http2));
                    SelectManaged(window);

                    Assert.False(versions.IsEnabled);
                    Assert.Equal(
                        ReplayHttpVersion.Http11,
                        ((ComboBoxItem)versions.SelectedItem).Tag);
                    ManagedReplayRouteSelection selected = window.SelectedManagedRoute;
                    LookState.Current.IsNewLook = !previousLook;
                    Assert.Equal(selected, window.SelectedManagedRoute);
                    LookState.Current.IsNewLook = previousLook;

                    Find<ChoiceCard>(window, "DirectRouteCard").IsChecked = true;

                    Assert.True(versions.IsEnabled);
                    Assert.Equal(
                        ReplayHttpVersion.Http2,
                        ((ComboBoxItem)versions.SelectedItem).Tag);
                    Assert.Null(window.SelectedManagedRoute);
                }
                finally
                {
                    LookState.Current.IsNewLook = previousLook;
                    window.Close();
                }

                return Task.CompletedTask;
            });

        [Fact]
        public Task RouteOnlyEdit_AsksBeforeReplacement_CancelPreservesAndAcceptResetsDirect() =>
            _application.RunAsync(async () =>
            {
                string folder = System.IO.Path.Join(
                    AppContext.BaseDirectory,
                    "ManagedComposerFixtures",
                    Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(folder);
                string path = System.IO.Path.Join(folder, "request.xmat-request.json");
                File.WriteAllText(
                    path,
                    "{ \"schema\": \"xmat-request/1\", \"profile\": \"content\", \"method\": \"GET\", " +
                    "\"url\": \"http://127.0.0.1:8081/opened\", \"httpVersion\": \"auto\", " +
                    "\"headers\": [], \"body\": \"\", \"omitted\": [] }");
                using var provider = new TestRouteProvider();
                bool accept = false;
                var questions = new List<string>();
                var window = RequestComposerWindow.ForNewRequest(
                    confirm: message =>
                    {
                        questions.Add(message);
                        return accept;
                    },
                    managedReplayRoutes: provider);
                window.ChooseRequestFile = () => path;
                try
                {
                    SelectManaged(window);

                    await window.OpenRequestAsync().WaitAsync(GateCapture.Wait);

                    Assert.Single(questions);
                    Assert.Equal(RequestComposerWindow.ComposerRouteKind.ManagedCapture, window.SelectedRoute);
                    Assert.Equal(provider.Selection, window.SelectedManagedRoute);

                    accept = true;
                    await window.OpenRequestAsync().WaitAsync(GateCapture.Wait);

                    Assert.Equal(2, questions.Count);
                    Assert.Equal(RequestComposerWindow.ComposerRouteKind.Direct, window.SelectedRoute);
                    Assert.Null(window.SelectedManagedRoute);
                }
                finally
                {
                    window.Close();
                    Directory.Delete(folder, recursive: true);
                }
            });

        [Theory]
        [InlineData(true, 1120, 760, 240)]
        [InlineData(true, 800, 550, 160)]
        [InlineData(false, 1120, 760, 240)]
        [InlineData(false, 800, 550, 160)]
        public Task CompactRouteLayout_PreservesEditorsFieldsAndReachability(
            bool newLook,
            int width,
            int height,
            double minimumRouteFieldWidth) =>
            _application.RunAsync(() =>
            {
                bool previousLook = LookState.Current.IsNewLook;
                using var provider = new TestRouteProvider();
                RequestComposerWindow window = null;
                try
                {
                    LookState.Current.IsNewLook = newLook;
                    ResourceDictionary look = ThemeManager.CreateLook(newLook);
                    ThemeManager.LoadTheme(look, "Light", newLook, highContrast: false);
                    window = RequestComposerWindow.ForNewRequest(
                        confirm: NoQuestion,
                        managedReplayRoutes: provider);
                    window.Resources.MergedDictionaries.Add(look);
                    Find<TextBox>(window, "UrlBox").Text = Url;
                    Find<TextBox>(window, "HeadersBox").Text = "Accept: application/json";
                    Find<TextBox>(window, "BodyBox").Text = "short body";
                    Find<CheckBox>(window, "FollowRedirectsBox").IsChecked = true;
                    Find<CheckBox>(window, "ConnectToBox").IsChecked = true;
                    ComboBox certificates = Find<ComboBox>(window, "ClientCertificateList");
                    certificates.Items.Add(new ComboBoxItem { Content = "Synthetic certificate" });
                    certificates.SelectedIndex = 0;
                    Find<CheckBox>(window, "ClientCertificateBox").IsChecked = true;
                    ShowComposer(window, width, height);

                    AssertComposerGeometry(
                        window,
                        minimumRouteFieldWidth,
                        requireInitialRouteViewport: width == 1120,
                        largeText: false);
                    SelectManaged(window);
                    WpfTestHost.Pump();
                    AssertNoOwnLayoutClip(Find<TextBox>(window, "ProxyText"));
                    AssertNoOwnLayoutClip(Find<ComboBox>(window, "ManagedRouteBox"));

                    TextBox headers = Find<TextBox>(window, "HeadersBox");
                    TextBox body = Find<TextBox>(window, "BodyBox");
                    Grid editor = Find<Grid>(window, "RequestEditor");
                    double boundedHeight = editor.ActualHeight;
                    headers.Text = "X-Long: " + new string('h', 1000);
                    body.Text = new string('B', 1000);
                    WpfTestHost.Pump();
                    AssertUsableEditorLines(headers, 2);
                    AssertUsableEditorLines(body, 3);
                    headers.Text = string.Join("\r\n", Enumerable.Repeat("X-Long: value", 200));
                    body.Text = string.Join("\r\n", Enumerable.Repeat("long body line", 300));
                    WpfTestHost.Pump();

                    Assert.True(headers.ActualHeight >= 48);
                    Assert.True(body.ActualHeight >= 72);
                    Assert.Equal(boundedHeight, editor.ActualHeight, 1);
                    if (width == 1120)
                    {
                        double editorsBeforeResize = headers.ActualHeight + body.ActualHeight;
                        window.Height += 260;
                        WpfTestHost.Pump();
                        Assert.True(headers.ActualHeight + body.ActualHeight > editorsBeforeResize + 1);
                    }
                }
                finally
                {
                    window?.Close();
                    LookState.Current.IsNewLook = previousLook;
                }

                return Task.CompletedTask;
            });

        [Theory]
        [InlineData(true, 1024, 768, 1.5)]
        [InlineData(false, 1024, 768, 1.5)]
        [InlineData(true, 900, 760, 1.0)]
        [InlineData(false, 900, 760, 1.0)]
        [InlineData(false, 800, 550, 1.0)]
        [InlineData(false, 1024, 768, 2.25)]
        [InlineData(false, 1600, 900, 2.25)]
        [InlineData(false, 2200, 900, 2.25)]
        public Task AdvancedOptions_StackBeforeAFieldWouldBeClipped(
            bool newLook,
            int width,
            int height,
            double textScale) =>
            _application.RunAsync(() =>
            {
                bool previousLook = LookState.Current.IsNewLook;
                RequestComposerWindow window = null;
                try
                {
                    LookState.Current.IsNewLook = newLook;
                    ResourceDictionary look = ThemeManager.CreateLook(newLook);
                    ThemeManager.LoadTheme(look, "Light", newLook, highContrast: false);
                    TextScale.Apply(look, textScale);
                    window = RequestComposerWindow.ForNewRequest(confirm: NoQuestion);
                    window.Resources.MergedDictionaries.Add(look);
                    if (!newLook && !IsTextScale(textScale, 1))
                    {
                        window.Resources["BaseFontSize"] = SystemFonts.MessageFontSize * textScale;
                    }
                    ComboBox certificates = Find<ComboBox>(window, "ClientCertificateList");
                    certificates.Items.Add(new ComboBoxItem
                    {
                        Content = "Synthetic certificate " + new string('C', 80),
                    });
                    certificates.SelectedIndex = 0;
                    ShowComposer(window, width, height);

                    FrameworkElement panel =
                        Assert.IsAssignableFrom<FrameworkElement>(window.FindName("AdvancedOptionsPanel"));
                    AssertOptionPair(
                        Find<CheckBox>(window, "ConnectToBox"),
                        Find<TextBox>(window, "ConnectToText"),
                        panel);
                    AssertOptionPair(
                        Find<CheckBox>(window, "ClientCertificateBox"),
                        certificates,
                        panel);
                    if (!newLook && (width == 1600 || width == 2200))
                    {
                        const double originalInlineGap = 6;
                        Assert.Equal(
                            Visibility.Collapsed,
                            Assert.IsAssignableFrom<FrameworkElement>(
                                window.FindName("ConnectPairBreak")).Visibility);
                        ScrollViewer requestScroll =
                            Find<ScrollViewer>(window, "RequestEditorScroll");
                        double canonicalWidth =
                            requestScroll.ActualWidth -
                            SystemParameters.VerticalScrollBarWidth;
                        Rect http = BoundsIn(
                            Find<Label>(window, "HttpVersionLabel"),
                            panel);
                        Rect connectOption = BoundsIn(
                            Find<CheckBox>(window, "ConnectToBox"),
                            panel);
                        TextBox connect = Find<TextBox>(window, "ConnectToText");
                        Rect connectField = BoundsIn(
                            connect,
                            panel);
                        Assert.Equal(
                            (http.Top + http.Bottom) / 2,
                            (connectOption.Top + connectOption.Bottom) / 2,
                            1);
                        if (width == 1600)
                        {
                            Assert.True(connectOption.Right <= canonicalWidth + 1);
                            Assert.True(
                                connectOption.Left + connect.MinWidth <=
                                canonicalWidth + 1);
                            Assert.True(
                                connectOption.Right +
                                originalInlineGap +
                                connect.MinWidth > canonicalWidth);
                            Assert.Equal(connectOption.Left, connectField.Left, 1);
                            Assert.True(connectField.Top + 1 >= connectOption.Bottom);
                        }
                        else
                        {
                            Assert.True(
                                connectOption.Right +
                                originalInlineGap +
                                connect.MinWidth + 8 <= canonicalWidth);
                            Assert.Equal(
                                (connectOption.Top + connectOption.Bottom) / 2,
                                (connectField.Top + connectField.Bottom) / 2,
                                1);
                            Assert.Equal(
                                connectOption.Right + originalInlineGap,
                                connectField.Left,
                                1);
                            Grid split = Assert.IsType<Grid>(requestScroll.Parent);
                            Assert.True(
                                split.ColumnDefinitions[2].ActualWidth + 1 >=
                                split.ColumnDefinitions[2].MinWidth);
                            Assert.Equal(
                                split.ColumnDefinitions[0].ActualWidth,
                                split.ColumnDefinitions[2].ActualWidth,
                                1);
                        }
                    }
                }
                finally
                {
                    window?.Close();
                    LookState.Current.IsNewLook = previousLook;
                }

                return Task.CompletedTask;
            });

        [Theory]
        [InlineData(true, 1.0)]
        [InlineData(false, 1.0)]
        [InlineData(true, 2.25)]
        [InlineData(false, 2.25)]
        public Task RequestPane_MinWidthPreventsSplitterClipping(bool newLook, double textScale) =>
            _application.RunAsync(() =>
            {
                bool previousLook = LookState.Current.IsNewLook;
                RequestComposerWindow window = null;
                try
                {
                    LookState.Current.IsNewLook = newLook;
                    ResourceDictionary look = ThemeManager.CreateLook(newLook);
                    ThemeManager.LoadTheme(look, "Light", newLook, highContrast: false);
                    TextScale.Apply(look, textScale);
                    window = RequestComposerWindow.ForNewRequest(confirm: NoQuestion);
                    window.Resources.MergedDictionaries.Add(look);
                    if (!newLook && !IsTextScale(textScale, 1))
                    {
                        window.Resources["BaseFontSize"] = SystemFonts.MessageFontSize * textScale;
                    }
                    ShowComposer(window, 1120, 760);
                    Grid editor = Find<Grid>(window, "RequestEditor");
                    ScrollViewer scroll = Assert.Single(VisualAncestors(editor).OfType<ScrollViewer>());
                    Grid split = Assert.IsType<Grid>(VisualTreeHelper.GetParent(scroll));
                    GridSplitter splitter = Find<GridSplitter>(window, "RequestResponseSplitter");
                    Assert.True(splitter.Focus());
                    double beforeResize = split.ColumnDefinitions[0].ActualWidth;
                    Press(splitter, Key.Right);
                    WpfTestHost.Pump();
                    Assert.NotEqual(beforeResize, split.ColumnDefinitions[0].ActualWidth);
                    split.ColumnDefinitions[0].Width = new GridLength(220);
                    WpfTestHost.Pump();

                    Assert.True(split.ColumnDefinitions[0].ActualWidth >= 300);
                    foreach (FrameworkElement field in new FrameworkElement[]
                    {
                        Find<TextBox>(window, "ProxyText"),
                        Find<ComboBox>(window, "ManagedRouteBox"),
                        Find<TextBox>(window, "ConnectToText"),
                        Find<ComboBox>(window, "ClientCertificateList"),
                    })
                    {
                        AssertNoOwnLayoutClip(field);
                    }
                    ComboBox managed = Find<ComboBox>(window, "ManagedRouteBox");
                    managed.ApplyTemplate();
                    System.Windows.Shapes.Path arrow = VisualDescendants(managed)
                        .OfType<System.Windows.Shapes.Path>()
                        .First(path => path.IsVisible && path.ActualWidth > 0 && path.ActualHeight > 0);
                    Assert.True(BoundsIn(arrow, managed).Right <= managed.ActualWidth + 1);
                    if (IsTextScale(textScale, 2.25))
                    {
                        ChoiceCard managedCard = Find<ChoiceCard>(window, "ManagedRouteCard");
                        managedCard.ApplyTemplate();
                        TextBlock title = Assert.IsType<TextBlock>(
                            managedCard.Template.FindName("TitleText", managedCard));
                        Assert.True(title.ActualHeight >
                            title.FontFamily.LineSpacing * title.FontSize + 1);
                        AssertNoOwnLayoutClip(title);
                        Assert.Equal(
                            BoundsIn(title, managedCard).Left,
                            BoundsIn(managed, managedCard).Left,
                            1);
                    }
                }
                finally
                {
                    window?.Close();
                    LookState.Current.IsNewLook = previousLook;
                }

                return Task.CompletedTask;
            });

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task ViewportDecisionsFollowFirstLayoutAndOneStepResizes(bool newLook) =>
            _application.RunAsync(() =>
            {
                bool previousLook = LookState.Current.IsNewLook;
                RequestComposerWindow window = null;
                try
                {
                    LookState.Current.IsNewLook = newLook;
                    ResourceDictionary look = ThemeManager.CreateLook(newLook);
                    ThemeManager.LoadTheme(look, "Light", newLook, highContrast: false);
                    window = RequestComposerWindow.ForNewRequest(confirm: NoQuestion);
                    window.Resources.MergedDictionaries.Add(look);
                    ShowComposer(window, 1120, 760);
                    ScrollViewer scroll = Assert.IsType<ScrollViewer>(
                        window.FindName("RequestEditorScroll"));
                    Grid editor = Find<Grid>(window, "RequestEditor");

                    window.Width = 800;
                    window.Height = 550;
                    WpfTestHost.Pump();
                    Assert.Equal(Orientation.Vertical, Find<ChoiceCard>(window, "DirectRouteCard").Orientation);
                    Assert.False(FormWrapPanel.GetIsField(
                        Find<ComboBox>(window, "ClientCertificateList")));
                    AssertNoOwnLayoutClip(Find<ComboBox>(window, "ClientCertificateList"));

                    window.Width = 1120;
                    window.Height = 1020;
                    WpfTestHost.Pump();
                    Assert.Equal(0, BoundsIn(editor, scroll).Top, 1);
                    Assert.Equal(scroll.ViewportHeight, editor.ActualHeight, 1);
                }
                finally
                {
                    window?.Close();
                    LookState.Current.IsNewLook = previousLook;
                }

                return Task.CompletedTask;
            });

        [Fact]
        public Task LooklessComposer_FirstShowAppliesFloorsAndViewportDecisions() =>
            _application.RunAsync(() =>
            {
                var window = RequestComposerWindow.ForNewRequest(confirm: NoQuestion);
                try
                {
                    ShowComposer(window, 800, 550);
                    Grid editor = Find<Grid>(window, "RequestEditor");
                    ScrollViewer scroll = Find<ScrollViewer>(window, "RequestEditorScroll");
                    Assert.True(editor.RowDefinitions[4].MinHeight > 48);
                    Assert.True(editor.RowDefinitions[7].MinHeight > 72);
                    Assert.Equal(Orientation.Vertical, Find<ChoiceCard>(window, "DirectRouteCard").Orientation);
                    Assert.Equal(0, BoundsIn(editor, scroll).Top, 1);
                }
                finally
                {
                    window.Close();
                }

                return Task.CompletedTask;
            });

        [Theory]
        [InlineData(true, 1.0)]
        [InlineData(true, 1.5)]
        [InlineData(true, 2.25)]
        [InlineData(false, 1.0)]
        [InlineData(false, 1.5)]
        [InlineData(false, 2.25)]
        public Task RequestWidthSweep_IsContainedAndHistoryIndependent(bool newLook, double textScale) =>
            _application.RunAsync(() =>
            {
                bool previousLook = LookState.Current.IsNewLook;
                RequestComposerWindow window = null;
                try
                {
                    LookState.Current.IsNewLook = newLook;
                    ResourceDictionary look = ThemeManager.CreateLook(newLook);
                    ThemeManager.LoadTheme(look, "Light", newLook, highContrast: IsTextScale(textScale, 2.25));
                    TextScale.Apply(look, textScale);
                    window = RequestComposerWindow.ForNewRequest(confirm: NoQuestion);
                    window.Resources.MergedDictionaries.Add(look);
                    if (!newLook && !IsTextScale(textScale, 1))
                    {
                        window.Resources["BaseFontSize"] = SystemFonts.MessageFontSize * textScale;
                    }
                    ShowComposer(window, 1400, 900);
                    ScrollViewer scroll = Find<ScrollViewer>(window, "RequestEditorScroll");
                    Grid split = Assert.IsType<Grid>(VisualTreeHelper.GetParent(scroll));
                    var forward = new Dictionary<int, LayoutState>();
                    foreach (int width in Enumerable.Range(0, 81).Select(index => 300 + index * 4))
                    {
                        split.ColumnDefinitions[0].Width = new GridLength(width);
                        WpfTestHost.Pump();
                        forward[width] = AssertSettledWidthGeometry(window, scroll);
                    }
                    foreach (int width in Enumerable.Range(0, 81).Select(index => 620 - index * 4))
                    {
                        split.ColumnDefinitions[0].Width = new GridLength(width);
                        WpfTestHost.Pump();
                        Assert.Equal(forward[width], AssertSettledWidthGeometry(window, scroll));
                    }
                    if (IsTextScale(textScale, 1))
                    {
                        int[] transitionWidths = forward
                            .OrderBy(pair => pair.Key)
                            .Zip(
                                forward.OrderBy(pair => pair.Key).Skip(1),
                                (before, after) => (before, after))
                            .Where(pair => pair.before.Value != pair.after.Value)
                            .SelectMany(pair => new[]
                            {
                                pair.before.Key,
                                pair.after.Key,
                            })
                            .Distinct()
                            .Take(3)
                            .ToArray();
                        Assert.InRange(transitionWidths.Length, 2, 3);
                        foreach (int width in transitionWidths)
                        {
                            split.ColumnDefinitions[0].Width = new GridLength(width);
                            WpfTestHost.Pump();
                            LayoutState expectedState =
                                AssertSettledWidthGeometry(window, scroll);
                            PairGeometry expectedGeometry =
                                CapturePairGeometry(window);

                            ResourceDictionary freshLook = ThemeManager.CreateLook(newLook);
                            ThemeManager.LoadTheme(
                                freshLook,
                                "Light",
                                newLook,
                                highContrast: false);
                            TextScale.Apply(freshLook, textScale);
                            var fresh = RequestComposerWindow.ForNewRequest(confirm: NoQuestion);
                            try
                            {
                                fresh.Resources.MergedDictionaries.Add(freshLook);
                                ScrollViewer freshScroll =
                                    Find<ScrollViewer>(fresh, "RequestEditorScroll");
                                Grid freshSplit = Assert.IsType<Grid>(freshScroll.Parent);
                                freshSplit.ColumnDefinitions[0].Width = new GridLength(width);
                                ShowComposer(fresh, 1400, 900);

                                Assert.Equal(
                                    expectedState,
                                    AssertSettledWidthGeometry(fresh, freshScroll));
                                AssertPairGeometry(
                                    expectedGeometry,
                                    CapturePairGeometry(fresh));
                            }
                            finally
                            {
                                fresh.Close();
                            }
                        }
                    }
                }
                finally
                {
                    window?.Close();
                    LookState.Current.IsNewLook = previousLook;
                }

                return Task.CompletedTask;
            });

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task RouteRow_RemainsVisibleInHighContrastAt225PercentText_AndUsesCodeFontFamily(bool newLook) =>
            _application.RunAsync(async () =>
            {
                bool previousLook = LookState.Current.IsNewLook;
                using var provider = new TestRouteProvider();
                RequestComposerWindow window = null;
                try
                {
                    LookState.Current.IsNewLook = newLook;
                    ResourceDictionary look = ThemeManager.CreateLook(newLook);
                    ThemeManager.LoadTheme(look, "Light", newLook, highContrast: true);
                    TextScale.Apply(look, 2.25);
                    window = RequestComposerWindow.ForNewRequest(
                        confirm: NoQuestion,
                        managedReplayRoutes: provider);
                    window.Resources.MergedDictionaries.Add(look);
                    if (!newLook)
                    {
                        window.Resources["BaseFontSize"] = SystemFonts.MessageFontSize * 2.25;
                    }
                    Find<TextBox>(window, "UrlBox").Text = Url;
                    Find<TextBox>(window, "HeadersBox").Text = "Accept: application/json";
                    Find<TextBox>(window, "BodyBox").Text = "short body";
                    ShowComposer(window, 1024, 768);
                    TextBlock noticeText = newLook
                        ? VisualDescendants(Find<Expander>(window, "NoticeDetails"))
                            .OfType<TextBlock>()
                            .First(text => Equals(
                                text.Text,
                                Find<Expander>(window, "NoticeDetails").Header))
                        : Find<TextBlock>(window, "ReplayNotice");
                    AssertFirstLineVisible(
                        noticeText,
                        Find<ScrollViewer>(window, "NoticeScroll"));
                    AssertFirstLineVisible(
                        Find<TextBlock>(window, "CurlWarningText"),
                        Find<ScrollViewer>(window, "CurlScroll"));
                    SelectManaged(window);
                    WpfTestHost.Pump();

                    AssertComposerGeometry(
                        window,
                        minimumRouteFieldWidth: 160,
                        requireInitialRouteViewport: false,
                        largeText: true);
                    FontFamily code = Assert.IsType<FontFamily>(window.FindResource("CodeFontFamily"));
                    TextBox headers = Find<TextBox>(window, "HeadersBox");
                    TextBox rawHead = Find<TextBox>(window, "RawHeadBox");
                    TextBox body = Find<TextBox>(window, "BodyBox");
                    Assert.Equal(code, headers.FontFamily);
                    Assert.Equal(code, rawHead.FontFamily);
                    Assert.Equal(code, body.FontFamily);
                    Assert.True(headers.ActualHeight >= headers.FontSize * 2.4);
                    Assert.True(body.ActualHeight >= body.FontSize * 3.6);
                    headers.Text = "X-Long: " + new string('h', 1000);
                    body.Text = new string('B', 1000);
                    WpfTestHost.Pump();
                    AssertUsableEditorLines(headers, 2);
                    AssertUsableEditorLines(body, 3);
                    Border omissions = Find<Border>(window, "OmissionsPanel");
                    omissions.Visibility = Visibility.Visible;
                    Find<TextBlock>(window, "OmissionsText").Text =
                        string.Join(" ", Enumerable.Repeat("Supply the omitted request part.", 40));
                    Find<TextBlock>(window, "StatusText").Text =
                        string.Join(" ", Enumerable.Repeat("Long status detail.", 30));
                    WpfTestHost.Pump();
                    ScrollViewer parsedScroll =
                        Assert.Single(VisualAncestors(Find<Grid>(window, "RequestEditor")).OfType<ScrollViewer>());
                    Assert.True(parsedScroll.ViewportHeight >= body.ActualHeight);
                    AssertTabReachesInputs(window, Array.Empty<FrameworkElement>());
                    AssertKeyboardScrollable(window, Find<ScrollViewer>(window, "NoticeScroll"));
                    AssertKeyboardScrollable(window, Find<ScrollViewer>(window, "PreparationNoticeScroll"));
                    AssertKeyboardScrollable(window, Find<ScrollViewer>(window, "CurlScroll"));
                    ScrollViewer statusScroll = Find<ScrollViewer>(window, "StatusScroll");
                    AssertKeyboardScrollable(window, statusScroll);
                    TextBlock statusText = Find<TextBlock>(window, "StatusText");
                    double statusLineHeight =
                        statusText.FontFamily.LineSpacing * statusText.FontSize;
                    Assert.True(statusScroll.ActualHeight + 1 >= statusLineHeight * 2 + 8);
                    Assert.Equal(
                        new[]
                        {
                            Words("COMPOSER_NOTICE_REGION"),
                            Words("COMPOSER_PREPARATION_NOTICE_REGION"),
                            Words("COMPOSER_CURL_REGION"),
                            Words("COMPOSER_STATUS_REGION"),
                        },
                        new[]
                        {
                            AutomationProperties.GetName(Find<ScrollViewer>(window, "NoticeScroll")),
                            AutomationProperties.GetName(Find<ScrollViewer>(window, "PreparationNoticeScroll")),
                            AutomationProperties.GetName(Find<ScrollViewer>(window, "CurlScroll")),
                            AutomationProperties.GetName(Find<ScrollViewer>(window, "StatusScroll")),
                        });
                    Find<TextBlock>(window, "StatusText").Text = "Ready.";
                    WpfTestHost.Pump();
                    ScrollViewer status = Find<ScrollViewer>(window, "StatusScroll");
                    Assert.False(status.IsTabStop);
                    Assert.False(Find<Button>(window, "CopyCurlButton").IsEnabled);
                    Assert.False(Find<Button>(window, "SaveCurlButton").IsEnabled);
                    AssertTabReachesInputs(window, Array.Empty<FrameworkElement>());
                    omissions.Visibility = Visibility.Collapsed;
                    Find<ChoiceCard>(window, "DirectRouteCard").IsChecked = true;
                    await window.SwitchModeAsync().WaitAsync(GateCapture.Wait);
                    Assert.Equal(RequestComposerWindow.ComposerMode.Raw, window.Mode);
                    Assert.Equal(Words("COMPOSER_RAW_EDITING"), Status(window));
                    WpfTestHost.Pump();
                    AssertComposerGeometry(
                        window,
                        minimumRouteFieldWidth: 160,
                        requireInitialRouteViewport: false,
                        largeText: true);
                    Assert.True(rawHead.ActualHeight >= rawHead.FontSize * 2.4);
                    rawHead.Text = "GET /" + new string('x', 1000) + " HTTP/1.1";
                    WpfTestHost.Pump();
                    AssertUsableEditorLines(rawHead, 2);
                    AssertKeyboardScrollable(
                        window,
                        Find<ScrollViewer>(window, "PreparationNoticeScroll"));
                }
                finally
                {
                    window?.Close();
                    LookState.Current.IsNewLook = previousLook;
                }

            });

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task FooterActions_RemainReachableAtMinimumSizeAnd225PercentText(bool newLook) =>
            _application.RunAsync(async () =>
            {
                bool previousLook = LookState.Current.IsNewLook;
                RequestComposerWindow window = null;
                try
                {
                    LookState.Current.IsNewLook = newLook;
                    ResourceDictionary look = ThemeManager.CreateLook(newLook);
                    ThemeManager.LoadTheme(look, "Light", newLook, highContrast: true);
                    TextScale.Apply(look, 2.25);
                    window = RequestComposerWindow.ForNewRequest(confirm: NoQuestion);
                    window.Resources.MergedDictionaries.Add(look);
                    if (!newLook)
                    {
                        window.Resources["BaseFontSize"] = SystemFonts.MessageFontSize * 2.25;
                    }
                    Find<TextBox>(window, "UrlBox").Text = Url;
                    ShowComposer(window, 800, 550);
                    TextBlock noticeText = newLook
                        ? VisualDescendants(Find<Expander>(window, "NoticeDetails"))
                            .OfType<TextBlock>()
                            .First(text => Equals(text.Text, Find<Expander>(window, "NoticeDetails").Header))
                        : Find<TextBlock>(window, "ReplayNotice");
                    AssertFirstLineVisible(
                        noticeText,
                        Find<ScrollViewer>(window, "NoticeScroll"));
                    AssertFirstLineVisible(
                        Find<TextBlock>(window, "CurlWarningText"),
                        Find<ScrollViewer>(window, "CurlScroll"));

                    FrameworkElement footer =
                        Assert.IsAssignableFrom<FrameworkElement>(window.FindName("FooterActionsPanel"));
                    FrameworkElement root = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
                    Button send = Find<Button>(window, "SendButton");
                    Button sendOptions = Find<Button>(window, "SendOptionsButton");
                    Button cancel = Find<Button>(window, "CancelSendButton");
                    Button close = Find<Button>(window, "CloseButton");
                    Assert.True(BoundsIn(send, footer).Left < BoundsIn(sendOptions, footer).Left);
                    Assert.True(BoundsIn(sendOptions, footer).Left < BoundsIn(cancel, footer).Left);
                    Assert.True(BoundsIn(cancel, footer).Left < BoundsIn(close, footer).Left);
                    Assert.Equal(
                        footer.ActualWidth - close.Margin.Right,
                        BoundsIn(close, footer).Right,
                        1);
                    foreach (Button action in new[]
                    {
                        Find<Button>(window, "OpenRequestButton"),
                        Find<Button>(window, "SaveRequestButton"),
                        send,
                        sendOptions,
                        cancel,
                        close,
                    })
                    {
                        AssertNoOwnLayoutClip(action);
                        Rect bounds = BoundsIn(action, root);
                        Assert.True(bounds.Top >= -1 && bounds.Bottom <= root.ActualHeight + 1, action.Name);
                    }
                    Find<ChoiceCard>(window, "DirectRouteCard").IsChecked = true;
                    await window.SwitchModeAsync().WaitAsync(GateCapture.Wait);
                    Assert.Equal(RequestComposerWindow.ComposerMode.Raw, window.Mode);
                    Assert.Equal(Words("COMPOSER_RAW_EDITING"), Status(window));
                    Find<TextBlock>(window, "StatusText").Text =
                        string.Join(" ", Enumerable.Repeat("Long Raw status detail.", 30));
                    ScrollViewer editor = Find<ScrollViewer>(window, "RequestEditorScroll");
                    TextBox rawHead = Find<TextBox>(window, "RawHeadBox");
                    rawHead.Text =
                        "GET /" + new string('x', 1000) + " HTTP/1.1\r\n" +
                        "Host: 127.0.0.1:8081\r\n" +
                        "X-Test: " + new string('y', 1000);
                    WpfTestHost.Pump();
                    AssertTightRawJointLayout(
                        window,
                        noticeText,
                        editor,
                        rawHead);
                    rawHead.BringIntoView();
                    WpfTestHost.Pump();
                    Assert.True(rawHead.Focus());
                    Assert.NotEqual(rawHead.Text.Length, rawHead.CaretIndex);
                    AssertEditingCommandCaret(
                        EditingCommands.MoveToDocumentEnd,
                        rawHead,
                        editor,
                        rawHead.Text.Length);
                    AssertEditingCommandCaret(
                        EditingCommands.MoveToDocumentStart,
                        rawHead,
                        editor,
                        0);
                    AssertTightRawJointLayout(
                        window,
                        noticeText,
                        editor,
                        rawHead);
                }
                finally
                {
                    window?.Close();
                    LookState.Current.IsNewLook = previousLook;
                }

            });

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task FooterGroups_StackFromNaturalWidthsAt150PercentText(bool newLook) =>
            _application.RunAsync(() =>
            {
                bool previousLook = LookState.Current.IsNewLook;
                RequestComposerWindow window = null;
                try
                {
                    LookState.Current.IsNewLook = newLook;
                    ResourceDictionary look = ThemeManager.CreateLook(newLook);
                    ThemeManager.LoadTheme(look, "Light", newLook, highContrast: false);
                    TextScale.Apply(look, 1.5);
                    var model = new CaptureAppModel(Dispatcher.CurrentDispatcher);
                    var target = new ReplayRecordingTarget(
                        model,
                        action => Dispatcher.CurrentDispatcher.Invoke(action),
                        tableOf: _ => null);
                    window = RequestComposerWindow.ForNewRequest(
                        confirm: NoQuestion,
                        recording: target);
                    window.Resources.MergedDictionaries.Add(look);
                    if (!newLook)
                    {
                        window.Resources["BaseFontSize"] = SystemFonts.MessageFontSize * 1.5;
                    }
                    ShowComposer(window, 800, 550);

                    WrapPanel file = Find<WrapPanel>(window, "FooterFileActions");
                    WrapPanel commit = Find<WrapPanel>(window, "FooterCommitActions");
                    Visual parent = Assert.IsAssignableFrom<Visual>(file.Parent);
                    Assert.True(Find<TextBox>(window, "HeadersBox").FontSize <= 20);
                    Assert.Equal(Visibility.Visible, Find<Button>(window, "HistoryButton").Visibility);
                    double availableWidth = ((FrameworkElement)parent).ActualWidth;
                    double realRequiredWidth =
                        VisibleChildrenWidth(file) + VisibleChildrenWidth(commit);
                    bool realStacked =
                        BoundsIn(commit, parent).Top + 1 >=
                        BoundsIn(file, parent).Bottom;
                    Assert.Equal(realRequiredWidth > availableWidth, realStacked);
                    AssertFooterActionGeometry(window, file, commit, parent);
                    if (!realStacked)
                    {
                        Assert.Equal(
                            BoundsIn(file, parent).Top,
                            BoundsIn(commit, parent).Top,
                            1);
                    }
                    Find<Button>(window, "OpenRequestButton").Content =
                        "Open request from workspace";
                    Find<Button>(window, "SaveRequestButton").Content =
                        "Save request to workspace";
                    window.Width = 801;
                    WpfTestHost.Pump();
                    window.Width = 800;
                    WpfTestHost.Pump();
                    double naturalNeed =
                        VisibleChildrenWidth(file) + VisibleChildrenWidth(commit);
                    Assert.True(naturalNeed > ((FrameworkElement)parent).ActualWidth + 8);
                    Assert.True(BoundsIn(commit, parent).Top + 1 >= BoundsIn(file, parent).Bottom);
                    AssertFooterActionGeometry(window, file, commit, parent);

                    window.Width = 1120;
                    window.Height = 760;
                    WpfTestHost.Pump();
                    Assert.True(naturalNeed + 8 <= ((FrameworkElement)parent).ActualWidth);
                    Assert.Equal(BoundsIn(file, parent).Top, BoundsIn(commit, parent).Top, 1);
                    AssertFooterActionGeometry(window, file, commit, parent);
                    window.Width = 800;
                    window.Height = 550;
                    WpfTestHost.Pump();
                    Assert.True(BoundsIn(commit, parent).Top + 1 >= BoundsIn(file, parent).Bottom);
                    AssertFooterActionGeometry(window, file, commit, parent);
                }
                finally
                {
                    window?.Close();
                    LookState.Current.IsNewLook = previousLook;
                }

                return Task.CompletedTask;
            });

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task ManagedRoutePicker_TooltipsEllipsisAndAutomationKeepTheFullState(bool newLook) =>
            _application.RunAsync(async () =>
            {
                bool previousLook = LookState.Current.IsNewLook;
                string longName = new('L', 64);
                var eligible = new ManagedReplayRouteChoice(
                    Guid.NewGuid(),
                    Guid.NewGuid(),
                    longName,
                    "http://127.0.0.1:8080",
                    ManagedReplayRouteAvailability.Available);
                var ineligible = new ManagedReplayRouteChoice(
                    Guid.NewGuid(),
                    null,
                    "Transitioning capture",
                    null,
                    ManagedReplayRouteAvailability.IneligibleListener);
                var provider = new ListingRouteProvider([eligible, ineligible]);
                RequestComposerWindow window = null;
                try
                {
                    LookState.Current.IsNewLook = newLook;
                    ResourceDictionary look = ThemeManager.CreateLook(newLook);
                    ThemeManager.LoadTheme(look, "Light", newLook, highContrast: false);
                    window = RequestComposerWindow.ForNewRequest(
                        confirm: NoQuestion,
                        managedReplayRoutes: provider);
                    window.Resources.MergedDictionaries.Add(look);
                    Find<TextBox>(window, "UrlBox").Text = Url;
                    ShowComposer(window, 800, 550);
                    ComboBox routes = Find<ComboBox>(window, "ManagedRouteBox");
                    routes.BringIntoView();
                    WpfTestHost.Pump();
                    routes.IsDropDownOpen = true;
                    WpfTestHost.Pump();
                    routes.IsDropDownOpen = false;

                    ComboBoxItem eligibleItem = RouteItem(routes, ManagedReplayRouteAvailability.Available);
                    ComboBoxItem ineligibleItem = RouteItem(routes, ManagedReplayRouteAvailability.IneligibleListener);
                    Assert.Equal(eligibleItem.Content, eligibleItem.ToolTip);
                    Assert.Equal(ineligibleItem.Content, ineligibleItem.ToolTip);
                    Assert.True(ToolTipService.GetShowOnDisabled(ineligibleItem));

                    routes.SelectedItem = eligibleItem;
                    WpfTestHost.Pump();
                    eligibleItem = RouteItem(routes, ManagedReplayRouteAvailability.Available);
                    string eligibleLabel = Assert.IsType<string>(eligibleItem.Content);
                    Assert.Equal(eligibleLabel, routes.ToolTip);
                    ComboBoxAutomationPeer comboPeer = Assert.IsType<ComboBoxAutomationPeer>(
                        UIElementAutomationPeer.CreatePeerForElement(routes));
                    Assert.IsAssignableFrom<ISelectionProvider>(
                        comboPeer.GetPattern(PatternInterface.Selection));
                    AssertSelectedRoutePeer(comboPeer, eligibleLabel);
                    Assert.Equal(eligibleLabel, AutomationProperties.GetName(eligibleItem));
                    TextBlock rendered = VisualDescendants(routes)
                        .OfType<TextBlock>()
                        .First(text => text.IsVisible && text.Text == eligibleLabel);
                    Assert.Equal(TextTrimming.CharacterEllipsis, rendered.TextTrimming);
                    var fullText = new FormattedText(
                        eligibleLabel,
                        CultureInfo.CurrentUICulture,
                        rendered.FlowDirection,
                        new Typeface(
                            rendered.FontFamily,
                            rendered.FontStyle,
                            rendered.FontWeight,
                            rendered.FontStretch),
                        rendered.FontSize,
                        Brushes.Black,
                        VisualTreeHelper.GetDpi(rendered).PixelsPerDip);
                    Assert.True(fullText.WidthIncludingTrailingWhitespace > rendered.ActualWidth + 1);

                    provider.Routes = [ineligible];
                    routes.IsDropDownOpen = true;
                    WpfTestHost.Pump();
                    routes.IsDropDownOpen = false;
                    ComboBoxItem stale = RouteItem(routes, ManagedReplayRouteAvailability.StaleRun);
                    Assert.False(stale.IsEnabled);
                    Assert.Equal(stale.Content, stale.ToolTip);
                    Assert.True(ToolTipService.GetShowOnDisabled(stale));
                    Assert.Equal(stale.Content, routes.ToolTip);
                    Assert.Equal(
                        Assert.IsType<string>(stale.Content),
                        AutomationProperties.GetName(stale));
                    AssertSelectedRoutePeer(
                        Assert.IsType<ComboBoxAutomationPeer>(
                            UIElementAutomationPeer.CreatePeerForElement(routes)),
                        Assert.IsType<string>(stale.Content));

                    Find<ChoiceCard>(window, "DirectRouteCard").IsChecked = true;
                    provider.Routes = [];
                    routes.IsDropDownOpen = true;
                    WpfTestHost.Pump();
                    routes.IsDropDownOpen = false;
                    ComboBoxItem prompt = Assert.Single(routes.Items.Cast<ComboBoxItem>());
                    Assert.Equal(Words("COMPOSER_ROUTE_NO_ELIGIBLE"), prompt.Content);
                    Assert.Equal(prompt.Content, prompt.ToolTip);
                    Assert.Equal(
                        Words(
                            "COMPOSER_ROUTE_PROMPT_LIMIT",
                            Words("COMPOSER_ROUTE_NO_ELIGIBLE"),
                            Words("COMPOSER_ROUTE_MANAGED_LIMIT")),
                        routes.ToolTip);

                    Find<ChoiceCard>(window, "DirectRouteCard").IsChecked = true;
                    Assert.Equal(
                        Words("COMPOSER_ROUTE_NO_ELIGIBLE"),
                        Assert.IsType<ComboBoxItem>(routes.SelectedItem).Content);
                    AssertSelectedRoutePeer(
                        Assert.IsType<ComboBoxAutomationPeer>(
                            UIElementAutomationPeer.CreatePeerForElement(routes)),
                        Words("COMPOSER_ROUTE_NO_ELIGIBLE"));
                    await window.SwitchModeAsync().WaitAsync(GateCapture.Wait);
                    Assert.Equal(RequestComposerWindow.ComposerMode.Raw, window.Mode);
                    Assert.Equal(Words("COMPOSER_RAW_EDITING"), Status(window));
                    WpfTestHost.Pump();
                    Assert.Equal(Words("COMPOSER_ROUTE_RAW_OFF"), routes.ToolTip);
                    ChoiceCard managedCard = Find<ChoiceCard>(window, "ManagedRouteCard");
                    Assert.Equal(
                        Words("COMPOSER_ROUTE_RAW_OFF"),
                        UIElementAutomationPeer.CreatePeerForElement(managedCard).GetHelpText());
                    Assert.True(Find<TextBox>(window, "RawHeadBox").ActualHeight >= 48);
                }
                finally
                {
                    window?.Close();
                    LookState.Current.IsNewLook = previousLook;
                }
            });

        [Fact]
        public Task RedirectHopThatStaysBusy_NamesTheAttemptedHopWithoutUndoingTheFirst() =>
            _application.RunAsync(async () =>
            {
                using var provider = new TestRouteProvider((hop, _, _) =>
                    hop.Hop == 0
                        ? ValueTask.FromResult<ManagedReplayStream>(new AnsweringStream(
                            "HTTP/1.1 302 Found\r\nLocation: /next\r\nContent-Length: 0\r\n\r\n"u8.ToArray()))
                        : throw new ManagedReplayRouteException(ReplayOperation.ManagedRouteBusyCode));
                using var direct = new CountingHandler();
                using var client = new RequestReplayClient(new HttpClient(direct));
                var window = RequestComposerWindow.ForNewRequest(
                    client,
                    _ => true,
                    managedReplayRoutes: provider);
                try
                {
                    Find<TextBox>(window, "UrlBox").Text = Url;
                    Find<CheckBox>(window, "FollowRedirectsBox").IsChecked = true;
                    SelectManaged(window);

                    await window.SendAsync().WaitAsync(GateCapture.Wait);

                    Assert.Contains(
                        Words("COMPOSER_MANAGED_ROUTE_BUSY_REDIRECT", 1),
                        Status(window),
                        StringComparison.Ordinal);
                    Assert.Equal(0, direct.Calls);
                    Assert.True(provider.Opens > 1);
                }
                finally
                {
                    window.Close();
                }
            });

        [Fact]
        public Task SequenceBusyRedirect_UsesTheFailedItemsAttemptedHop() =>
            _application.RunAsync(async () =>
            {
                using var provider = new TestRouteProvider((hop, _, _) =>
                    hop.Hop == 0
                        ? ValueTask.FromResult<ManagedReplayStream>(new AnsweringStream(
                            "HTTP/1.1 302 Found\r\nLocation: /next\r\nContent-Length: 0\r\n\r\n"u8.ToArray()))
                        : throw new ManagedReplayRouteException(ReplayOperation.ManagedRouteBusyCode));
                var window = RequestComposerWindow.ForNewRequest(
                    confirm: _ => true,
                    managedReplayRoutes: provider);
                try
                {
                    Find<TextBox>(window, "UrlBox").Text = "http://127.0.0.1:8081/item/#";
                    Find<CheckBox>(window, "FollowRedirectsBox").IsChecked = true;
                    window.ChooseSequence = () => "1-1";
                    SelectManaged(window);

                    await window.SendAsync().WaitAsync(GateCapture.Wait);

                    Assert.Contains(
                        Words("COMPOSER_MANAGED_ROUTE_BUSY_REDIRECT", 1),
                        Status(window),
                        StringComparison.Ordinal);
                    Assert.Contains("Earlier hops may already have reached the server.", Status(window), StringComparison.Ordinal);
                    Assert.True(provider.Opens > 1);
                }
                finally
                {
                    window.Close();
                }
            });

        [Fact]
        public Task UnrecordedBusyRedirect_UsesTheRecordedItemsAttemptedHop() =>
            _application.RunAsync(async () =>
            {
                using var provider = new TestRouteProvider((hop, _, _) =>
                    hop.Hop == 0
                        ? ValueTask.FromResult<ManagedReplayStream>(new AnsweringStream(
                            "HTTP/1.1 302 Found\r\nLocation: /next\r\nContent-Length: 0\r\n\r\n"u8.ToArray()))
                        : throw new ManagedReplayRouteException(ReplayOperation.ManagedRouteBusyCode));
                var model = new CaptureAppModel(Dispatcher.CurrentDispatcher);
                var target = new ReplayRecordingTarget(
                    model,
                    _ => { },
                    tableOf: _ => null);
                var window = RequestComposerWindow.ForNewRequest(
                    confirm: _ => true,
                    recording: target,
                    managedReplayRoutes: provider);
                try
                {
                    Find<TextBox>(window, "UrlBox").Text = Url;
                    Find<CheckBox>(window, "FollowRedirectsBox").IsChecked = true;
                    SelectManaged(window);

                    await window.SendAsync().WaitAsync(GateCapture.Wait);

                    Assert.Contains(
                        Words("COMPOSER_MANAGED_ROUTE_BUSY_REDIRECT", 1),
                        Status(window),
                        StringComparison.Ordinal);
                    Assert.Contains("Earlier hops may already have reached the server.", Status(window), StringComparison.Ordinal);
                    Assert.Contains(
                        Words("COMPOSER_NOT_RECORDED", CaptureAppModel.ReplayContextName),
                        Status(window),
                        StringComparison.Ordinal);
                    Assert.True(provider.Opens > 1);
                }
                finally
                {
                    window.Close();
                    await RemoveAllAsync(model).WaitAsync(GateCapture.Wait);
                }
            });

        [Fact]
        public void ClosedPreparationWithoutItems_UsesUnavailableWording_WhileUserCancellationWins()
        {
            ManagedReplayRouteState state = GateBroker.Route((_, _, _) =>
                throw new ManagedReplayRouteException(ReplayOperation.ManagedRouteClosedCode));
            using ManagedReplayRouteLease lease = state.Acquire();
            var plan = new ReplayPlanPreview(
                new RequestReplayDraft { Url = Url },
                null,
                1,
                false,
                false,
                new ReplayTransportOptions(ReplayHttpVersion.Http11, ManagedRoute: lease));
            var closed = new OperationDiagnostic(
                ReplayOperation.ManagedRouteClosedCode,
                OperationDiagnosticSeverity.Info,
                "The route ended.");
            var cancelled = new OperationDiagnostic(
                "replay.cancelled",
                OperationDiagnosticSeverity.Info,
                "Replay was cancelled.");
            var closedBatch = new RequestReplayBatchResult(
                OperationResult<ReplayResult>.Failure(OperationOutcome.Cancelled, closed),
                Sends: 0,
                LastItem: null,
                LastExchange: null);
            var cancelledBatch = new RequestReplayBatchResult(
                OperationResult<ReplayResult>.Failure(OperationOutcome.Cancelled, cancelled),
                Sends: 0,
                LastItem: null,
                LastExchange: null);

            Assert.Equal(
                Words("COMPOSER_MANAGED_ROUTE_UNAVAILABLE"),
                RequestComposerWindow.ManagedRouteCancellationText(plan, closedBatch, cancelledByUser: false));
            Assert.Null(
                RequestComposerWindow.ManagedRouteCancellationText(plan, cancelledBatch, cancelledByUser: false));
            Assert.Null(
                RequestComposerWindow.ManagedRouteCancellationText(plan, closedBatch, cancelledByUser: true));
            state.Invalidate();
        }

        [Fact]
        public Task RestartedRun_StaysStaleUntilReselected_AndIsNeverAdopted() =>
            _application.RunAsync(async () =>
            {
                using var provider = new TestRouteProvider();
                using var direct = new CountingHandler();
                using var client = new RequestReplayClient(new HttpClient(direct));
                var questions = new List<string>();
                var window = RequestComposerWindow.ForNewRequest(
                    client,
                    message =>
                    {
                        questions.Add(message);
                        return true;
                    },
                    managedReplayRoutes: provider);
                try
                {
                    window.Left = -12000;
                    window.Top = -12000;
                    window.Show();
                    Find<TextBox>(window, "UrlBox").Text = Url;
                    SelectManaged(window);
                    ManagedReplayRouteSelection old = window.SelectedManagedRoute;
                    provider.Restart();
                    ComboBox routes = Find<ComboBox>(window, "ManagedRouteBox");
                    routes.IsDropDownOpen = true;
                    WpfTestHost.Pump();
                    routes.IsDropDownOpen = false;

                    ComboBoxItem stale = routes.Items.Cast<ComboBoxItem>().Single(item =>
                        item.Tag is ManagedReplayRouteChoice choice &&
                        choice.RunId == old.RunId);
                    ComboBoxItem replacement = routes.Items.Cast<ComboBoxItem>().Single(item =>
                        item.Tag is ManagedReplayRouteChoice choice &&
                        choice.RunId == provider.Selection.RunId);
                    Assert.False(stale.IsEnabled);
                    Assert.True(replacement.IsEnabled);
                    Assert.Equal(old, window.SelectedManagedRoute);

                    await window.SendAsync().WaitAsync(GateCapture.Wait);

                    Assert.Equal(Words("COMPOSER_MANAGED_ROUTE_UNAVAILABLE"), Status(window));
                    Assert.Empty(questions);
                    Assert.Equal(0, provider.Opens);
                    Assert.Equal(0, direct.Calls);
                    replacement = routes.Items.Cast<ComboBoxItem>().Single(item =>
                        item.Tag is ManagedReplayRouteChoice choice &&
                        choice.RunId == provider.Selection.RunId);
                    routes.SelectedItem = replacement;

                    await window.SendAsync().WaitAsync(GateCapture.Wait);

                    Assert.Single(questions);
                    Assert.Equal(provider.Selection, window.SelectedManagedRoute);
                    Assert.Equal(1, provider.Opens);
                    Assert.Equal(0, direct.Calls);
                }
                finally
                {
                    window.Close();
                }
            });

        internal static bool IsTextScale(double textScale, double expected) =>
            Math.Abs(textScale - expected) < 1e-6;

        private static void ShowComposer(RequestComposerWindow window, double width, double height)
        {
            window.Width = 640;
            window.Height = 480;
            window.Left = -12000;
            window.Top = -12000;
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.ShowInTaskbar = false;
            WpfTestHost.AllowSizesBeyondTheScreen(window);
            window.Width = width;
            window.Height = height;
            window.Show();
            WpfTestHost.Pump();
        }

        private static void AssertComposerGeometry(
            RequestComposerWindow window,
            double minimumRouteFieldWidth,
            bool requireInitialRouteViewport,
            bool largeText)
        {
            Grid editor = Find<Grid>(window, "RequestEditor");
            TextBox headers = Find<TextBox>(window, "HeadersBox");
            TextBox rawHead = Find<TextBox>(window, "RawHeadBox");
            TextBox body = Find<TextBox>(window, "BodyBox");
            TextBox proxy = Find<TextBox>(window, "ProxyText");
            ComboBox managed = Find<ComboBox>(window, "ManagedRouteBox");
            ChoiceCard directCard = Find<ChoiceCard>(window, "DirectRouteCard");
            ChoiceCard proxyCard = Find<ChoiceCard>(window, "ProxyRouteCard");
            ChoiceCard managedCard = Find<ChoiceCard>(window, "ManagedRouteCard");
            ScrollViewer scroll = VisualAncestors(editor).OfType<ScrollViewer>().FirstOrDefault();
            FrameworkElement viewport = scroll ??
                Assert.IsAssignableFrom<FrameworkElement>(VisualTreeHelper.GetParent(editor));
            GridSplitter splitter = Find<GridSplitter>(window, "RequestResponseSplitter");
            Assert.Equal(
                Words("COMPOSER_SPLITTER_REQUEST_RESPONSE"),
                UIElementAutomationPeer.CreatePeerForElement(splitter).GetName());

            TextBox visibleHead = headers.Visibility == Visibility.Visible ? headers : rawHead;
            Assert.True(visibleHead.ActualHeight >= 48);
            Assert.True(body.ActualHeight >= 72);
            Assert.True(visibleHead.ActualHeight >=
                visibleHead.FontSize * 2.4 + SystemParameters.HorizontalScrollBarHeight);
            Assert.True(body.ActualHeight >=
                body.FontSize * 3.6 + SystemParameters.HorizontalScrollBarHeight);
            Assert.True(proxy.ActualWidth >= minimumRouteFieldWidth);
            Assert.True(managed.ActualWidth >= minimumRouteFieldWidth);
            if (largeText)
            {
                Assert.True(visibleHead.ActualHeight >= visibleHead.FontSize * 2.4);
                Assert.True(body.ActualHeight >= body.FontSize * 3.6);
            }

            FrameworkElement[] inputs =
            [
                Find<Button>(window, "ModeButton"),
                Find<TextBox>(window, "MethodBox"),
                Find<TextBox>(window, "UrlBox"),
                headers,
                Find<TextBox>(window, "RawTargetBox"),
                rawHead,
                Find<Button>(window, "UploadFileButton"),
                Find<Button>(window, "BuildFormButton"),
                Find<Button>(window, "FixContentLengthButton"),
                Find<Button>(window, "ClearBodyButton"),
                Find<CheckBox>(window, "Base64Box"),
                body,
                Find<CheckBox>(window, "FollowRedirectsBox"),
                Find<ComboBox>(window, "RedirectLimitBox"),
                Find<CheckBox>(window, "InspectSessionBox"),
                directCard,
                proxyCard,
                managedCard,
                proxy,
                managed,
                Find<ComboBox>(window, "HttpVersionBox"),
                Find<CheckBox>(window, "ConnectToBox"),
                Find<TextBox>(window, "ConnectToText"),
                Find<CheckBox>(window, "ClientCertificateBox"),
                Find<ComboBox>(window, "ClientCertificateList"),
                Find<CheckBox>(window, "WindowsAuthBox"),
            ];
            foreach (FrameworkElement input in inputs.Where(input => input.Visibility == Visibility.Visible))
            {
                AssertNoOwnLayoutClip(input);
            }

            managed.ApplyTemplate();
            System.Windows.Shapes.Path arrow = VisualDescendants(managed)
                .OfType<System.Windows.Shapes.Path>()
                .FirstOrDefault(path => path.IsVisible && path.ActualWidth > 0 && path.ActualHeight > 0);
            Assert.NotNull(arrow);
            Rect arrowBounds = BoundsIn(arrow, managed);
            Assert.True(arrowBounds.Left >= -1 && arrowBounds.Right <= managed.ActualWidth + 1);
            FrameworkElement focusEdge =
                Assert.IsAssignableFrom<FrameworkElement>(
                    directCard.Template.FindName("FocusEdge", directCard));
            if (directCard.IsEnabled)
            {
                Assert.True(directCard.Focus());
                WpfTestHost.Pump();
                Assert.Equal(Visibility.Visible, focusEdge.Visibility);
                Rect focusBounds = BoundsIn(focusEdge, directCard);
                Assert.True(
                    focusBounds.Left >= -1 &&
                    focusBounds.Top >= -1 &&
                    focusBounds.Right <= directCard.ActualWidth + 1 &&
                    focusBounds.Bottom <= directCard.ActualHeight + 1);
            }
            else
            {
                Assert.False(directCard.Focus());
                Assert.False(directCard.IsTabStop);
                Assert.Equal(Words("COMPOSER_ROUTE_RAW_OFF"), directCard.ToolTip);
                Assert.Equal(Visibility.Collapsed, focusEdge.Visibility);
            }

            if (requireInitialRouteViewport)
            {
                foreach (FrameworkElement element in new FrameworkElement[]
                {
                    headers,
                    body,
                    directCard,
                    proxyCard,
                    managedCard,
                })
                {
                    AssertWithinViewport(element, viewport, scroll);
                }
            }

            ScrollViewer editorScroll = Assert.IsAssignableFrom<ScrollViewer>(scroll);
            Assert.True(editorScroll.ViewportHeight + 1 >=
                Math.Max(visibleHead.ActualHeight, body.ActualHeight));
            foreach (FrameworkElement input in inputs.Where(input => input.Visibility == Visibility.Visible))
            {
                input.BringIntoView();
                WpfTestHost.Pump();
                AssertWithinViewport(input, viewport, scroll);
            }
            AssertTabReachesInputs(window, inputs);
            editorScroll.ScrollToTop();
            WpfTestHost.Pump();

            FrameworkElement windowContent =
                Assert.IsAssignableFrom<FrameworkElement>(window.Content);
            FrameworkElement[] actions =
            [
                Find<Button>(window, "CopyCurlButton"),
                Find<Button>(window, "SaveCurlButton"),
                Find<Button>(window, "OpenRequestButton"),
                Find<Button>(window, "SaveRequestButton"),
                Find<Button>(window, "HistoryButton"),
                Find<Button>(window, "SendButton"),
                Find<Button>(window, "SendOptionsButton"),
                Find<Button>(window, "CancelSendButton"),
                Find<Button>(window, "CloseButton"),
            ];
            Assert.All(
                actions.Where(action => action.Name != "HistoryButton"),
                action => Assert.Equal(Visibility.Visible, action.Visibility));
            foreach (FrameworkElement action in actions.Where(
                action => action.Visibility == Visibility.Visible))
            {
                AssertNoOwnLayoutClip(action);
                Rect bounds = BoundsIn(action, windowContent);
                Assert.True(bounds.Left >= -1 && bounds.Right <= windowContent.ActualWidth + 1, action.Name);
                Assert.True(bounds.Top >= -1 && bounds.Bottom <= windowContent.ActualHeight + 1, action.Name);
            }
            if (!largeText &&
                window.Width >= 1120 &&
                window.FindName("FooterActionsPanel") is FrameworkElement footer)
            {
                Rect send = BoundsIn(Find<Button>(window, "SendButton"), footer);
                Rect sendOptions = BoundsIn(Find<Button>(window, "SendOptionsButton"), footer);
                Rect cancel = BoundsIn(Find<Button>(window, "CancelSendButton"), footer);
                Rect close = BoundsIn(Find<Button>(window, "CloseButton"), footer);
                Assert.True(send.Left < sendOptions.Left && sendOptions.Left < cancel.Left);
                Assert.True(cancel.Left < close.Left);
                Assert.Equal(footer.ActualWidth - Find<Button>(window, "CloseButton").Margin.Right, close.Right, 1);
            }
        }

        private static void AssertNoOwnLayoutClip(FrameworkElement element)
        {
            Assert.True(element.ActualWidth > 0 && element.ActualHeight > 0, element.Name);
            Rect slot = LayoutInformation.GetLayoutSlot(element);
            Assert.True(slot.Width + 1 >= element.ActualWidth, element.Name);
            Assert.True(slot.Height + 1 >= element.ActualHeight, element.Name);
            Geometry clip = LayoutInformation.GetLayoutClip(element);
            if (clip != null)
            {
                Assert.True(clip.Bounds.Width + 1 >= element.ActualWidth, element.Name);
                Assert.True(clip.Bounds.Height + 1 >= element.ActualHeight, element.Name);
            }
        }

        private static double VisibleChildrenWidth(Panel panel) =>
            panel.Children
                .OfType<FrameworkElement>()
                .Where(child => child.Visibility == Visibility.Visible)
                .Sum(child =>
                    child.ActualWidth +
                    child.Margin.Left +
                    child.Margin.Right);

        private static void AssertFooterActionGeometry(
            Window window,
            WrapPanel file,
            WrapPanel commit,
            Visual parent)
        {
            Button open = Find<Button>(window, "OpenRequestButton");
            Button save = Find<Button>(window, "SaveRequestButton");
            Button history = Find<Button>(window, "HistoryButton");
            Button send = Find<Button>(window, "SendButton");
            Button sendOptions = Find<Button>(window, "SendOptionsButton");
            Button cancel = Find<Button>(window, "CancelSendButton");
            Button close = Find<Button>(window, "CloseButton");
            foreach (Button button in new[]
            {
                open,
                save,
                history,
                send,
                sendOptions,
                cancel,
                close,
            })
            {
                AssertNoOwnLayoutClip(button);
                Assert.True(
                    button.ActualWidth +
                    button.Margin.Left +
                    button.Margin.Right + 1 >= button.DesiredSize.Width,
                    button.Name);
            }
            Assert.True(BoundsIn(open, file).Left < BoundsIn(save, file).Left);
            Assert.True(BoundsIn(save, file).Left < BoundsIn(history, file).Left);
            Assert.True(BoundsIn(send, commit).Left < BoundsIn(sendOptions, commit).Left);
            Assert.True(BoundsIn(sendOptions, commit).Left < BoundsIn(cancel, commit).Left);
            Assert.True(BoundsIn(cancel, commit).Left < BoundsIn(close, commit).Left);
            Assert.Equal(
                ((FrameworkElement)parent).ActualWidth - close.Margin.Right,
                BoundsIn(close, parent).Right,
                1);
        }

        private static LayoutState AssertSettledWidthGeometry(
            RequestComposerWindow window,
            ScrollViewer scroll)
        {
            TextBox proxy = Find<TextBox>(window, "ProxyText");
            ComboBox managed = Find<ComboBox>(window, "ManagedRouteBox");
            TextBox connect = Find<TextBox>(window, "ConnectToText");
            ComboBox certificate = Find<ComboBox>(window, "ClientCertificateList");
            foreach (FrameworkElement field in new FrameworkElement[]
            {
                proxy,
                managed,
                connect,
                certificate,
            })
            {
                AssertNoOwnLayoutClip(field);
                Rect bounds = BoundsIn(field, scroll);
                Assert.True(bounds.Left >= -1 && bounds.Right <= scroll.ViewportWidth + 1, field.Name);
            }
            managed.ApplyTemplate();
            System.Windows.Shapes.Path arrow = VisualDescendants(managed)
                .OfType<System.Windows.Shapes.Path>()
                .First(path => path.IsVisible && path.ActualWidth > 0 && path.ActualHeight > 0);
            Assert.True(BoundsIn(arrow, managed).Right <= managed.ActualWidth + 1);

            FrameworkElement panel =
                Assert.IsAssignableFrom<FrameworkElement>(window.FindName("AdvancedOptionsPanel"));
            CheckBox connectOption = Find<CheckBox>(window, "ConnectToBox");
            CheckBox certificateOption = Find<CheckBox>(window, "ClientCertificateBox");
            AssertOptionPair(connectOption, connect, panel);
            AssertOptionPair(certificateOption, certificate, panel);
            ChoiceCard direct = Find<ChoiceCard>(window, "DirectRouteCard");
            bool connectInline = SameLine(connectOption, connect, panel);
            bool certificateInline = SameLine(certificateOption, certificate, panel);
            return new LayoutState(
                direct.Orientation,
                FormWrapPanel.GetIsField(certificate),
                connectInline,
                certificateInline);
        }

        private static bool SameLine(
            FrameworkElement first,
            FrameworkElement second,
            FrameworkElement ancestor)
        {
            Rect firstBounds = BoundsIn(first, ancestor);
            Rect secondBounds = BoundsIn(second, ancestor);
            return Math.Abs((firstBounds.Top + firstBounds.Bottom) / 2 -
                (secondBounds.Top + secondBounds.Bottom) / 2) <= 1;
        }

        private static void AssertUsableEditorLines(TextBox editor, int lines)
        {
            editor.ApplyTemplate();
            ScrollViewer contentHost = Assert.IsType<ScrollViewer>(
                editor.Template.FindName("PART_ContentHost", editor));
            Assert.Equal(Visibility.Visible, contentHost.ComputedHorizontalScrollBarVisibility);
            double lineHeight = editor.FontFamily.LineSpacing * editor.FontSize;
            Assert.True(contentHost.ViewportHeight + 1 >= lineHeight * lines);
        }

        private static void AssertFirstLineVisible(
            TextBlock text,
            ScrollViewer region)
        {
            Point top = text.TranslatePoint(new Point(), region);
            double lineHeight = text.FontFamily.LineSpacing * text.FontSize;
            Assert.True(top.Y >= -1);
            Assert.True(top.Y + lineHeight <= region.ViewportHeight + 1);
        }

        private static void AssertTightRawJointLayout(
            RequestComposerWindow window,
            TextBlock noticeText,
            ScrollViewer editorViewport,
            TextBox rawHead)
        {
            AssertFirstLineVisible(
                noticeText,
                Find<ScrollViewer>(window, "NoticeScroll"));
            AssertFirstLineVisible(
                Find<TextBlock>(window, "RawWarningText"),
                Find<ScrollViewer>(window, "PreparationNoticeScroll"));
            AssertFirstLineVisible(
                Find<TextBlock>(window, "CurlWarningText"),
                Find<ScrollViewer>(window, "CurlScroll"));

            ScrollViewer statusViewport =
                Find<ScrollViewer>(window, "StatusScroll");
            TextBlock status = Find<TextBlock>(window, "StatusText");
            double statusLineHeight = Math.Max(
                status.FontFamily.LineSpacing * status.FontSize,
                status.FontSize);
            Assert.True(
                statusViewport.ActualHeight + 1 >=
                statusLineHeight * 2 + 8);
            Assert.True(
                statusViewport.ViewportHeight + 1 >=
                statusLineHeight * 2 + 8);

            AssertNoOwnLayoutClip(editorViewport);
            AssertUsableEditorLines(rawHead, 2);
            AssertEditorLineFloor(Find<TextBox>(window, "BodyBox"), 3);

            double lineReserve =
                Math.Max(
                    rawHead.FontFamily.LineSpacing * rawHead.FontSize,
                    rawHead.FontSize) +
                SystemParameters.HorizontalScrollBarHeight + 12;
            FrameworkElement[] genuineSingleLineControls =
            [
                Find<Button>(window, "ModeButton"),
                Find<TextBox>(window, "MethodBox"),
                Find<TextBox>(window, "UrlBox"),
                Find<TextBox>(window, "RawTargetBox"),
                Find<Button>(window, "UploadFileButton"),
                Find<Button>(window, "BuildFormButton"),
                Find<Button>(window, "FixContentLengthButton"),
                Find<Button>(window, "ClearBodyButton"),
                Find<ComboBox>(window, "RedirectLimitBox"),
                Find<TextBox>(window, "ProxyText"),
                Find<ComboBox>(window, "ManagedRouteBox"),
                Find<ComboBox>(window, "HttpVersionBox"),
                Find<TextBox>(window, "ConnectToText"),
                Find<ComboBox>(window, "ClientCertificateList"),
            ];
            FrameworkElement[] visibleSingleLineControls =
                genuineSingleLineControls
                    .Where(control => control.IsVisible)
                    .ToArray();
            double requiredEditorHeight = Math.Max(
                lineReserve,
                visibleSingleLineControls
                    .Select(control => control.DesiredSize.Height)
                    .DefaultIfEmpty(0)
                    .Max());
            Assert.True(
                editorViewport.ViewportHeight + 1 >= requiredEditorHeight);
            Assert.True(
                LayoutInformation.GetLayoutSlot(editorViewport).Height + 1 >=
                requiredEditorHeight);
            foreach (FrameworkElement control in visibleSingleLineControls)
            {
                AssertNoOwnLayoutClip(control);
                control.BringIntoView();
                WpfTestHost.Pump();
                AssertWithinViewport(
                    control,
                    editorViewport,
                    editorViewport);
            }

            AssertFooterInsideRoot(window);
        }

        private static void AssertEditorLineFloor(TextBox editor, int lines)
        {
            editor.ApplyTemplate();
            ScrollViewer contentHost = Assert.IsType<ScrollViewer>(
                editor.Template.FindName("PART_ContentHost", editor));
            double lineHeight = Math.Max(
                editor.FontFamily.LineSpacing * editor.FontSize,
                editor.FontSize);
            Assert.True(
                contentHost.ViewportHeight + 1 >= lineHeight * lines,
                editor.Name);
        }

        private static void AssertFooterInsideRoot(Window window)
        {
            FrameworkElement root =
                Assert.IsAssignableFrom<FrameworkElement>(window.Content);
            Border footer = Find<Border>(window, "FooterBorder");
            AssertNoOwnLayoutClip(footer);
            AssertInside(BoundsIn(footer, root), root, footer.Name);
            foreach (Button action in new[]
            {
                Find<Button>(window, "OpenRequestButton"),
                Find<Button>(window, "SaveRequestButton"),
                Find<Button>(window, "HistoryButton"),
                Find<Button>(window, "SendButton"),
                Find<Button>(window, "SendOptionsButton"),
                Find<Button>(window, "CancelSendButton"),
                Find<Button>(window, "CloseButton"),
            }.Where(action => action.Visibility == Visibility.Visible))
            {
                AssertNoOwnLayoutClip(action);
                AssertInside(BoundsIn(action, root), root, action.Name);
            }
        }

        private static void AssertInside(
            Rect bounds,
            FrameworkElement container,
            string name)
        {
            Assert.True(
                bounds.Left >= -1 &&
                bounds.Top >= -1 &&
                bounds.Right <= container.ActualWidth + 1 &&
                bounds.Bottom <= container.ActualHeight + 1,
                name);
        }

        private static void AssertEditingCommandCaret(
            RoutedUICommand command,
            TextBox editor,
            ScrollViewer outerViewport,
            int expectedIndex)
        {
            Assert.True(command.CanExecute(null, editor));
            command.Execute(null, editor);
            WpfTestHost.Pump();
            Assert.Equal(expectedIndex, editor.CaretIndex);

            editor.ApplyTemplate();
            ScrollViewer innerViewport = Assert.IsType<ScrollViewer>(
                editor.Template.FindName("PART_ContentHost", editor));
            innerViewport.ApplyTemplate();
            ScrollContentPresenter innerPresenter = Assert.Single(
                VisualDescendants(innerViewport).OfType<ScrollContentPresenter>());
            Assert.True(VisualTreeHelper.GetChildrenCount(innerPresenter) > 0);
            int characterIndex = expectedIndex == editor.Text.Length && expectedIndex > 0
                ? expectedIndex - 1
                : expectedIndex;
            bool trailingEdge = expectedIndex == editor.Text.Length && expectedIndex > 0;
            Rect localCaret = editor.GetRectFromCharacterIndex(characterIndex, trailingEdge);
            editor.BringIntoView(localCaret);
            WpfTestHost.Pump();
            localCaret = editor.GetRectFromCharacterIndex(characterIndex, trailingEdge);
            Assert.False(localCaret.IsEmpty);
            Assert.True(
                double.IsFinite(localCaret.X) &&
                double.IsFinite(localCaret.Y) &&
                double.IsFinite(localCaret.Height) &&
                localCaret.Height > 0);
            AssertContained(
                editor.TransformToVisual(innerPresenter).TransformBounds(localCaret),
                EffectiveClip(innerPresenter),
                editor.Name + " inner caret");
            AssertContained(
                editor.TransformToVisual(outerViewport).TransformBounds(localCaret),
                new Rect(
                    0,
                    0,
                    outerViewport.ViewportWidth,
                    outerViewport.ViewportHeight),
                editor.Name + " outer caret");
        }

        private static void AssertContained(
            Rect bounds,
            Rect viewport,
            string name)
        {
            Assert.True(
                double.IsFinite(bounds.X) &&
                double.IsFinite(bounds.Y) &&
                double.IsFinite(bounds.Width) &&
                double.IsFinite(bounds.Height),
                name);
            Assert.True(
                bounds.Left >= viewport.Left - 0.5 &&
                bounds.Top >= viewport.Top - 0.5 &&
                bounds.Right <= viewport.Right + 0.5 &&
                bounds.Bottom <= viewport.Bottom + 0.5,
                name);
        }

        private static Rect EffectiveClip(FrameworkElement element)
        {
            var effective = new Rect(element.RenderSize);
            Geometry layoutClip = LayoutInformation.GetLayoutClip(element);
            if (layoutClip != null)
            {
                effective.Intersect(layoutClip.Bounds);
            }
            if (element.Clip != null)
            {
                effective.Intersect(element.Clip.Bounds);
            }
            Assert.False(effective.IsEmpty);
            return effective;
        }

        private static void AssertKeyboardScrollable(
            Window window,
            ScrollViewer region) =>
            AssertOverflowRegionKeyboardReachable(
                region,
                Find<Button>(window, "CloseButton"));

        internal static void AssertOverflowRegionKeyboardReachable(
            ScrollViewer region,
            FrameworkElement tabStart,
            FrameworkElement mustNotReachFirst = null)
        {
            if (region.ScrollableHeight <= 0.5)
            {
                Assert.False(region.IsTabStop);
                return;
            }

            Assert.True(region.Focusable && region.IsTabStop);
            Assert.NotNull(region.FocusVisualStyle);
            Assert.False(string.IsNullOrEmpty(AutomationProperties.GetName(region)));
            region.ScrollToVerticalOffset(0);
            WpfTestHost.Pump();
            Assert.True(region.VerticalOffset < region.ScrollableHeight);

            InputDevice used = UseLast(Keyboard.PrimaryDevice);
            try
            {
                Assert.True(tabStart.Focus());
                for (int step = 0;
                     step < 200 && !ReferenceEquals(Keyboard.FocusedElement, region);
                     step++)
                {
                    if (mustNotReachFirst != null)
                    {
                        Assert.NotSame(mustNotReachFirst, Keyboard.FocusedElement);
                    }
                    Assert.True(
                        ((UIElement)Keyboard.FocusedElement)
                            .MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)));
                }
                if (mustNotReachFirst != null)
                {
                    Assert.NotSame(mustNotReachFirst, Keyboard.FocusedElement);
                }
                Assert.Same(region, Keyboard.FocusedElement);
                WpfTestHost.Pump();
                AdornerLayer layer = AdornerLayer.GetAdornerLayer(region);
                Assert.NotNull(layer);
                Adorner[] adorners = layer.GetAdorners(region);
                Assert.NotNull(adorners);
                Assert.Contains(adorners, adorner =>
                {
                    if (!adorner.IsVisible)
                    {
                        return false;
                    }

                    Rect drawn = VisualTreeHelper.GetDescendantBounds(adorner);
                    if (drawn.IsEmpty ||
                        !double.IsFinite(drawn.X) ||
                        !double.IsFinite(drawn.Y) ||
                        !double.IsFinite(drawn.Width) ||
                        !double.IsFinite(drawn.Height) ||
                        drawn.Width <= 0 ||
                        drawn.Height <= 0)
                    {
                        return false;
                    }

                    bool withinAdorner =
                        drawn.Left >= -0.5 &&
                        drawn.Top >= -0.5 &&
                        drawn.Right <= adorner.RenderSize.Width + 0.5 &&
                        drawn.Bottom <= adorner.RenderSize.Height + 0.5;
                    Rect inRegion =
                        adorner.TransformToVisual(region).TransformBounds(drawn);
                    return withinAdorner &&
                        inRegion.Left >= -0.5 &&
                        inRegion.Top >= -0.5 &&
                        inRegion.Right <= region.ActualWidth + 0.5 &&
                        inRegion.Bottom <= region.ActualHeight + 0.5;
                });
                double before = region.VerticalOffset;
                Press(region, Key.PageDown);
                WpfTestHost.Pump();
                Assert.True(region.VerticalOffset > before);
            }
            finally
            {
                UseLast(used);
                region.ScrollToTop();
            }
        }

        private static InputDevice UseLast(InputDevice device)
        {
            InputDevice before = InputManager.Current.MostRecentInputDevice;
            typeof(InputManager).GetProperty(nameof(InputManager.MostRecentInputDevice))
                .GetSetMethod(nonPublic: true).Invoke(InputManager.Current, new object[] { device });
            return before;
        }

        private static void AssertOptionPair(
            CheckBox option,
            FrameworkElement field,
            FrameworkElement panel)
        {
            AssertNoOwnLayoutClip(option);
            AssertNoOwnLayoutClip(field);
            Rect optionBounds = BoundsIn(option, panel);
            Rect fieldBounds = BoundsIn(field, panel);
            bool sameLine =
                Math.Abs((optionBounds.Top + optionBounds.Bottom) / 2 -
                    (fieldBounds.Top + fieldBounds.Bottom) / 2) <= 1 &&
                fieldBounds.Left + 1 >= optionBounds.Right;
            bool stacked =
                fieldBounds.Top + 1 >= optionBounds.Bottom &&
                Math.Abs(fieldBounds.Left - optionBounds.Left) <= 1;
            Assert.True(sameLine || stacked, option.Name + " / " + field.Name);
        }

        private static void AssertTabReachesInputs(
            RequestComposerWindow window,
            IEnumerable<FrameworkElement> inputs)
        {
            Button mode = Find<Button>(window, "ModeButton");
            Assert.True(mode.Focus());
            var reached = new HashSet<IInputElement> { Keyboard.FocusedElement };
            bool completedCycle = false;
            for (int step = 0; step < 200 && Keyboard.FocusedElement is UIElement focused; step++)
            {
                if (!focused.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)))
                {
                    break;
                }
                if (ReferenceEquals(Keyboard.FocusedElement, mode))
                {
                    completedCycle = true;
                    break;
                }
                reached.Add(Keyboard.FocusedElement);
            }
            Assert.True(completedCycle);

            Assert.All(
                inputs.Where(input =>
                    input.Visibility == Visibility.Visible &&
                    input.IsEnabled &&
                    input.Focusable &&
                    KeyboardNavigation.GetIsTabStop(input)),
                input => Assert.Contains(input, reached));
            Assert.All(
                reached.OfType<ScrollViewer>(),
                region =>
                {
                    Assert.True(region.ActualWidth > 0 && region.ActualHeight > 0);
                    Assert.True(region.ScrollableHeight > 0.5);
                });
            Assert.DoesNotContain(reached, element => element is RepeatButton);
            Assert.All(
                reached.OfType<FrameworkElement>(),
                element =>
                {
                    Assert.True(element.ActualWidth > 0 && element.ActualHeight > 0);
                    if (element is UIElement input)
                    {
                        AutomationPeer peer = UIElementAutomationPeer.CreatePeerForElement(input);
                        Assert.False(string.IsNullOrEmpty(peer?.GetName()), element.GetType().Name);
                    }
                });
        }

        private static void AssertWithinViewport(
            FrameworkElement element,
            FrameworkElement viewport,
            ScrollViewer scroll)
        {
            Rect bounds = BoundsIn(element, viewport);
            double width = scroll?.ViewportWidth ?? viewport.ActualWidth;
            double height = scroll?.ViewportHeight ?? viewport.ActualHeight;
            Assert.True(bounds.Left >= -1 && bounds.Right <= width + 1, element.Name);
            Assert.True(bounds.Top >= -1 && bounds.Bottom <= height + 1, element.Name);
        }

        private static Rect BoundsIn(FrameworkElement element, Visual ancestor) =>
            element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));

        private static IEnumerable<DependencyObject> VisualAncestors(DependencyObject element)
        {
            for (DependencyObject parent = VisualTreeHelper.GetParent(element);
                 parent != null;
                 parent = VisualTreeHelper.GetParent(parent))
            {
                yield return parent;
            }
        }

        private static IEnumerable<DependencyObject> VisualDescendants(DependencyObject root)
        {
            for (int index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, index);
                yield return child;
                foreach (DependencyObject descendant in VisualDescendants(child))
                {
                    yield return descendant;
                }
            }
        }

        private static ComboBoxItem RouteItem(
            ComboBox routes,
            ManagedReplayRouteAvailability availability) =>
            routes.Items.Cast<ComboBoxItem>().Single(item =>
                item.Tag is ManagedReplayRouteChoice choice &&
                choice.Availability == availability);

        private static void AssertSelectedRoutePeer(
            ComboBoxAutomationPeer comboPeer,
            string expectedName)
        {
            comboPeer.ResetChildrenCache();
            SelectorItemAutomationPeer selected = Assert.Single(
                comboPeer.GetChildren().OfType<SelectorItemAutomationPeer>(),
                peer => ((ISelectionItemProvider)peer).IsSelected);
            Assert.Same(
                Assert.IsType<ComboBox>(comboPeer.Owner).SelectedItem,
                selected.Item);
            Assert.Equal(expectedName, selected.GetName());
        }

        private static PairGeometry CapturePairGeometry(Window window)
        {
            FrameworkElement panel =
                Assert.IsAssignableFrom<FrameworkElement>(
                    window.FindName("AdvancedOptionsPanel"));
            Rect connectOption = BoundsIn(Find<CheckBox>(window, "ConnectToBox"), panel);
            Rect connectField = BoundsIn(Find<TextBox>(window, "ConnectToText"), panel);
            Rect certificateOption =
                BoundsIn(Find<CheckBox>(window, "ClientCertificateBox"), panel);
            Rect certificateField =
                BoundsIn(Find<ComboBox>(window, "ClientCertificateList"), panel);
            return new PairGeometry(
                connectOption.Left,
                connectOption.Top,
                connectField.Left,
                connectField.Top,
                certificateOption.Left,
                certificateOption.Top,
                certificateField.Left,
                certificateField.Top);
        }

        private static void AssertPairGeometry(
            PairGeometry expected,
            PairGeometry actual)
        {
            Assert.Equal(expected.ConnectOptionLeft, actual.ConnectOptionLeft, 1);
            Assert.Equal(expected.ConnectOptionTop, actual.ConnectOptionTop, 1);
            Assert.Equal(expected.ConnectFieldLeft, actual.ConnectFieldLeft, 1);
            Assert.Equal(expected.ConnectFieldTop, actual.ConnectFieldTop, 1);
            Assert.Equal(expected.CertificateOptionLeft, actual.CertificateOptionLeft, 1);
            Assert.Equal(expected.CertificateOptionTop, actual.CertificateOptionTop, 1);
            Assert.Equal(expected.CertificateFieldLeft, actual.CertificateFieldLeft, 1);
            Assert.Equal(expected.CertificateFieldTop, actual.CertificateFieldTop, 1);
        }

        private readonly record struct LayoutState(
            Orientation RouteOrientation,
            bool Paired,
            bool ConnectInline,
            bool CertificateInline);

        private readonly record struct PairGeometry(
            double ConnectOptionLeft,
            double ConnectOptionTop,
            double ConnectFieldLeft,
            double ConnectFieldTop,
            double CertificateOptionLeft,
            double CertificateOptionTop,
            double CertificateFieldLeft,
            double CertificateFieldTop);

        private static void SelectManaged(Window window)
        {
            Find<ChoiceCard>(window, "ManagedRouteCard").IsChecked = true;
            ComboBox routes = Find<ComboBox>(window, "ManagedRouteBox");
            routes.SelectedItem = routes.Items.Cast<ComboBoxItem>().Single(item => item.IsEnabled);
        }

        private static string Status(Window window) => Find<TextBlock>(window, "StatusText").Text;

        private static bool Press(UIElement target, Key key, bool system = false)
        {
            bool handled = false;
            foreach (KeyEventArgs args in new[] { Keyboard.PreviewKeyDownEvent, Keyboard.KeyDownEvent }
                .Select(routed => new KeyEventArgs(
                    Keyboard.PrimaryDevice,
                    PresentationSource.FromVisual(target),
                    0,
                    key)
                {
                    RoutedEvent = routed,
                }))
            {
                if (system)
                {
                    MethodInfo markSystem = typeof(KeyEventArgs).GetMethod(
                        "MarkSystem",
                        BindingFlags.Instance | BindingFlags.NonPublic);
                    Assert.NotNull(markSystem);
                    markSystem.Invoke(args, null);
                }

                target.RaiseEvent(args);
                handled |= args.Handled;
                if (args.Handled)
                    break;
            }
            WpfTestHost.Pump();
            return handled;
        }

        private static void PressSpace(UIElement target)
        {
            foreach (RoutedEvent routed in new[] { Keyboard.KeyDownEvent, Keyboard.KeyUpEvent })
            {
                target.RaiseEvent(new KeyEventArgs(
                    Keyboard.PrimaryDevice,
                    PresentationSource.FromVisual(target),
                    0,
                    Key.Space)
                {
                    RoutedEvent = routed,
                });
            }
            WpfTestHost.Pump();
        }

        private static int RoutedHandlerCount(UIElement element, RoutedEvent routedEvent)
        {
            PropertyInfo storeProperty = typeof(UIElement).GetProperty(
                "EventHandlersStore",
                BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(storeProperty);
            object store = storeProperty.GetValue(element);
            if (store == null)
            {
                return 0;
            }

            MethodInfo getHandlers = store.GetType().GetMethod(
                "GetRoutedEventHandlers",
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.NotNull(getHandlers);
            return (getHandlers.Invoke(store, new object[] { routedEvent }) as Array)?.Length ?? 0;
        }

        private static string Words(string key, params object[] args) =>
            Localization.GetLocalizedString(key, args);

        private static readonly Func<string, bool> NoQuestion =
            message => throw new Xunit.Sdk.XunitException("Nothing needs confirmation here: " + message);

        private static T Find<T>(Window window, string name) where T : class =>
            Assert.IsType<T>(window.FindName(name));

        private static WebServiceDeviceCaptureController Replays(CaptureAppModel model) =>
            (WebServiceDeviceCaptureController)model.GetOrAddReplayContext().CaptureController;

        private static async Task RemoveAllAsync(CaptureAppModel model)
        {
            foreach (ICaptureDeviceContext context in model.CaptureDeviceContexts.ToList())
            {
                await model.RemoveDeviceContextAsync(context).WaitAsync(GateCapture.Wait);
            }
        }

        private sealed class ListingRouteProvider(
            IReadOnlyList<ManagedReplayRouteChoice> routes) : IManagedReplayRouteProvider
        {
            internal IReadOnlyList<ManagedReplayRouteChoice> Routes { get; set; } = routes;

            public IReadOnlyList<ManagedReplayRouteChoice> GetRoutes() => Routes;

            public ManagedReplayRouteAcquisition TryAcquire(ManagedReplayRouteSelection selection) => null;
        }

        private sealed class TestRouteProvider : IManagedReplayRouteProvider, IDisposable
        {
            private readonly ManagedReplayOpener _opener;
            private ManagedReplayRouteState _state;

            internal TestRouteProvider(ManagedReplayOpener opener = null)
            {
                _opener = opener ?? (ManagedReplayOpener)((_, _, _) =>
                    ValueTask.FromResult<ManagedReplayStream>(
                        new AnsweringStream(
                            "HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\nok"u8.ToArray())));
                _state = CreateState();
                Selection = new ManagedReplayRouteSelection(
                    _state.CaptureId,
                    _state.RunId,
                    "Local test",
                    _state.Proxy.ToString());
            }

            internal ManagedReplayRouteSelection Selection { get; private set; }
            internal int Acquisitions { get; private set; }
            internal int Opens { get; private set; }
            internal ManagedReplayRouteAcquisition LastAcquisition { get; private set; }
            internal bool RefuseAcquisition { get; set; }

            public IReadOnlyList<ManagedReplayRouteChoice> GetRoutes() =>
            [
                new(
                    Selection.CaptureId,
                    Selection.RunId,
                    Selection.DisplayName,
                    Selection.Endpoint,
                    _state.IsCurrent
                        ? ManagedReplayRouteAvailability.Available
                        : ManagedReplayRouteAvailability.Unavailable),
            ];

            public ManagedReplayRouteAcquisition TryAcquire(ManagedReplayRouteSelection selection)
            {
                Acquisitions++;
                if (RefuseAcquisition ||
                    !_state.IsCurrent ||
                    selection.CaptureId != Selection.CaptureId ||
                    selection.RunId != Selection.RunId)
                {
                    return null;
                }

                LastAcquisition = new ManagedReplayRouteAcquisition(Selection, _state.Acquire());
                return LastAcquisition;
            }

            internal void Invalidate() => _state.Invalidate();

            internal void Restart()
            {
                Guid captureId = Selection.CaptureId;
                _state.Invalidate();
                _state = CreateState(captureId);
                Selection = Selection with { RunId = _state.RunId };
            }

            private ManagedReplayRouteState CreateState(Guid captureId = default)
            {
                Assert.True(ReplayProxy.TryParse("http://127.0.0.1:8080", out ReplayProxy proxy));
                return new ManagedReplayRouteState(
                    captureId == Guid.Empty ? Guid.NewGuid() : captureId,
                    Guid.NewGuid(),
                    proxy,
                    (hop, client, token) =>
                    {
                        Opens++;
                        return _opener(hop, client, token);
                    });
            }

            public void Dispose() => _state.Invalidate();
        }

        private sealed class CountingHandler : HttpMessageHandler
        {
            internal int Calls { get; private set; }

            protected override Task<HttpResponseMessage> SendAsync(
                HttpRequestMessage request,
                CancellationToken cancellationToken)
            {
                Calls++;
                return Task.FromResult(Ok());

                static HttpResponseMessage Ok() => new(HttpStatusCode.OK);
            }
        }
    }
}
