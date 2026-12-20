// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using XMAT.Operations.Replay;
using XMAT.Operations.Storage;
using XMAT.SharedInterfaces;
using XMAT.Tests.Cli;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;

namespace XMAT.Tests.Replay
{
    [Collection(CaptureUiApplicationCollection.Name)]
    public class CodeExportUiTests
    {
        private const string Url = "http://127.0.0.1:9/items/7?page=2";

        private const string NamePattern = "^xmat-code-20261219-162209-[0-9a-f]{8}$";

        private static readonly DateTimeOffset Now = new(2026, 12, 19, 16, 22, 9, TimeSpan.FromHours(-8));

        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

        private static readonly Func<string, bool> NoQuestion =
            message => throw new Xunit.Sdk.XunitException("Nothing needs confirmation here: " + message);

        private readonly CaptureUiApplicationFixture _application;

        public CodeExportUiTests(CaptureUiApplicationFixture application)
        {
            _application = application;
        }

        static CodeExportUiTests()
        {
            Localization.LoadLanguage("en-us");
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public Task ExportAsCode_OpensAMenuWhoseNoteSaysWhatCodeHolds_BeforeAnyRow(bool newLook) =>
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
                var copied = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                window.CopyText = code => copied.TrySetResult(code);
                Find<TextBox>(window, "UrlBox").Text = Url;
                Show(window, 1120, 760);
                var button = Find<Button>(window, "ExportCodeButton");
                var menu = Find<ContextMenu>(window, "ExportCodeMenu");
                string label = Localization.GetLocalizedString("COMPOSER_CODE_BUTTON");
                string warning = Localization.GetLocalizedString("COMPOSER_CODE_WARNING");

                Assert.Same(Find<WrapPanel>(window, "CurlPanel"), button.Parent);
                Assert.Equal(label, Find<TextBlock>(window, "ExportCodeText").Text);
                Assert.Equal(label, AutomationProperties.GetName(button));
                Assert.Equal(warning, AutomationProperties.GetHelpText(button));
                Assert.Equal(Localization.GetLocalizedString("COMPOSER_CODE_HINT"), button.ToolTip);
                Assert.Equal(label, AutomationProperties.GetName(menu));
                Assert.True(Find<Button>(window, "SaveCurlButton").Focus());
                Find<Button>(window, "SaveCurlButton").MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
                Assert.True(button.IsKeyboardFocused);

                button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                WpfTestHost.Pump();

                Assert.True(menu.IsOpen);
                Assert.Same(button, menu.PlacementTarget);
                Assert.Equal(PlacementMode.Top, menu.Placement);
                FrameworkElement[] shown = menu.Items.OfType<FrameworkElement>()
                    .Where(item => item.Visibility == Visibility.Visible)
                    .ToArray();
                if (newLook)
                {
                    MenuNote note = Assert.IsType<MenuNote>(shown[0]);
                    Assert.Equal(warning, note.Text);
                    Assert.False(note.Focusable);
                }
                else
                {
                    MenuItem note = Assert.IsType<MenuItem>(shown[0]);
                    Assert.Equal(warning, AutomationProperties.GetName(note));
                    Assert.False(note.IsEnabled);
                }

                Assert.IsType<Separator>(shown[1]);
                MenuItem[] rows = shown.OfType<MenuItem>().Where(item => item.Tag is CodeLanguage).ToArray();
                Assert.Equal(
                    RequestCodeExportOperation.Languages.Select(language => CopyRow(window, language))
                        .Concat(RequestCodeExportOperation.Languages.Select(language => SaveRow(window, language))),
                    rows);
                foreach (CodeLanguage language in RequestCodeExportOperation.Languages)
                {
                    string name = Localization.GetLocalizedString(LanguageKey(language));
                    object copyLabel = Localization.GetLocalizedString("COMPOSER_COPY_CODE", name);
                    object saveLabel = Localization.GetLocalizedString("COMPOSER_SAVE_CODE", name);
                    MenuItem copy = CopyRow(window, language);
                    MenuItem save = SaveRow(window, language);
                    Assert.Equal(
                        (copyLabel, (object)language, warning),
                        (copy.Header, copy.Tag, AutomationProperties.GetHelpText(copy)));
                    Assert.Equal(
                        (saveLabel, (object)language, warning),
                        (save.Header, save.Tag, AutomationProperties.GetHelpText(save)));
                }

                CopyRow(window, CodeLanguage.Python).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                menu.IsOpen = false;
                string program = await copied.Task.WaitAsync(Patience);

                Assert.Contains("http.client", program, StringComparison.Ordinal);
                Assert.Equal(Localization.GetLocalizedString("COMPOSER_CODE_COPIED"), Status(window));
            }
            finally
            {
                window?.Close();
                LookState.Current.IsNewLook = previousLook;
            }
        });

        [Theory]
        [InlineData(true, 1120, 760, 1.0)]
        [InlineData(false, 1120, 760, 1.0)]
        [InlineData(true, 1024, 768, 2.25)]
        [InlineData(false, 1024, 768, 2.25)]
        [InlineData(true, 800, 550, 2.25)]
        [InlineData(false, 800, 550, 2.25)]
        public Task ExportAsCode_SharesTheCurlRow_AndNeverMovesTheWarningDown(
            bool newLook, int width, int height, double textScale) => _application.RunAsync(() =>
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
                if (!newLook && textScale > 1)
                {
                    window.Resources["BaseFontSize"] = SystemFonts.MessageFontSize * textScale;
                }

                Find<TextBox>(window, "UrlBox").Text = Url;
                Show(window, width, height);
                var panel = Find<WrapPanel>(window, "CurlPanel");
                Rect Edge(string name)
                {
                    var element = Assert.IsAssignableFrom<FrameworkElement>(window.FindName(name));
                    Rect bounds = Bounds(element, panel);
                    Thickness margin = element.Margin;
                    return new Rect(
                        bounds.Left - margin.Left,
                        bounds.Top - margin.Top,
                        bounds.Width + margin.Left + margin.Right,
                        bounds.Height + margin.Top + margin.Bottom);
                }

                Rect copy = Edge("CopyCurlButton");
                Rect save = Edge("SaveCurlButton");
                Rect code = Edge("ExportCodeButton");
                Rect warning = Edge("CurlWarningText");
                double firstLine = Math.Max(copy.Bottom, save.Bottom);
                bool besideButtons = code.Top < firstLine;
                bool afterWarning = code.Top + 1 >= warning.Bottom;

                Assert.True(besideButtons ^ afterWarning);
                Assert.True(!besideButtons || code.Left + 1 >= save.Right);
                if (warning.Top < firstLine)
                {
                    Assert.True(warning.Left + 1 >= (besideButtons ? code.Right : save.Right));
                }
                else
                {
                    double lineBottom = Math.Max(firstLine, besideButtons ? code.Bottom : 0);
                    Assert.InRange(warning.Top, firstLine - 1, lineBottom + 1);
                }

                if (width == 1120)
                {
                    Assert.True(besideButtons);
                    Assert.True(panel.ActualHeight <= Math.Max(firstLine, warning.Bottom) + 1);
                }
                else if (width == 1024)
                {
                    Assert.True(besideButtons);
                }
            }
            finally
            {
                window?.Close();
                LookState.Current.IsNewLook = previousLook;
            }

            return Task.CompletedTask;
        });

        [Fact]
        public Task Availability_SaysWhyForEachLanguage_FromWhatCostsNothing() => _application.RunAsync(async () =>
        {
            var window = RequestComposerWindow.ForNewRequest(confirm: NoQuestion);
            window.PrepareCode = (_, _) => throw new Xunit.Sdk.XunitException("Availability prepares nothing.");
            try
            {
                var url = Find<TextBox>(window, "UrlBox");
                (bool, object, bool, object) Rows(CodeLanguage language) =>
                    (CopyRow(window, language).IsEnabled, CopyRow(window, language).ToolTip,
                        SaveRow(window, language).IsEnabled, SaveRow(window, language).ToolTip);
                (bool, object, bool, object) Neither(string key) =>
                    (false, Localization.GetLocalizedString(key), false, Localization.GetLocalizedString(key));
                (bool, object, bool, object) both = (true, null, true, null);
                void AllLanguages((bool, object, bool, object) expected) => Assert.All(
                    RequestCodeExportOperation.Languages, language => Assert.Equal(expected, Rows(language)));

                Assert.All(CodeRows(window), row => Assert.True(ToolTipService.GetShowOnDisabled(row)));
                url.Text = Url;
                Find<CheckBox>(window, "Base64Box").IsChecked = true;
                Find<TextBox>(window, "BodyBox").Text = "%%% is not Base64";
                AllLanguages(both);

                ChooseVersion(window, ReplayHttpVersion.Http2);
                url.Text = "https://127.0.0.1:9/items";
                Assert.Equal(both, Rows(CodeLanguage.PowerShell));
                Assert.Equal(both, Rows(CodeLanguage.CSharp));
                Assert.Equal(Neither("COMPOSER_CODE_HTTP2"), Rows(CodeLanguage.Python));
                ChooseVersion(window, ReplayHttpVersion.Auto);
                Assert.Equal(both, Rows(CodeLanguage.CSharp));
                Assert.Equal(Neither("COMPOSER_CODE_HTTP2_NEGOTIATED"), Rows(CodeLanguage.Python));
                ChooseVersion(window, ReplayHttpVersion.Http11);
                AllLanguages(both);
                ChooseVersion(window, ReplayHttpVersion.Auto);
                url.Text = Url;
                AllLanguages(both);

                url.Text = "http://127.0.0.1:9/items/#";
                AllLanguages(Neither("COMPOSER_CODE_NUMBERED_URL"));
                url.Text = Url;

                Find<CheckBox>(window, "FollowRedirectsBox").IsChecked = true;
                AllLanguages(Neither("COMPOSER_CODE_REDIRECTS"));
                Find<CheckBox>(window, "FollowRedirectsBox").IsChecked = false;

                Find<CheckBox>(window, "ConnectToBox").IsChecked = true;
                AllLanguages(Neither("COMPOSER_CODE_CONNECT_TO"));
                Find<CheckBox>(window, "ConnectToBox").IsChecked = false;

                Find<TextBox>(window, "ProxyText").Text = "not a proxy";
                Find<ChoiceCard>(window, "ProxyRouteCard").IsChecked = true;
                AllLanguages(Neither("COMPOSER_CODE_PROXY"));
                Find<ChoiceCard>(window, "DirectRouteCard").IsChecked = true;

                Find<CheckBox>(window, "ClientCertificateBox").IsChecked = true;
                AllLanguages(Neither("COMPOSER_CODE_CLIENT_CERT"));
                Find<CheckBox>(window, "ClientCertificateBox").IsChecked = false;

                Find<CheckBox>(window, "WindowsAuthBox").IsChecked = true;
                AllLanguages(Neither("COMPOSER_CODE_WINDOWS_AUTH"));
                Find<CheckBox>(window, "WindowsAuthBox").IsChecked = false;
                AllLanguages(both);

                byte[] held = new byte[RequestCodeExportOperation.MaxInlineBodyBytes + 1];
                window.ChooseBodyFile = () => Path.Join(AppContext.BaseDirectory, "held.bin");
                window.ReadBodyFile = (_, _) => Task.FromResult(new ReplayBodyRead(held, null));
                await window.UploadBodyAsync();
                string large = Localization.GetLocalizedString("COMPOSER_CODE_LARGE_BODY");
                AllLanguages((false, large, true, null));

                held = new byte[RequestCodeExportOperation.MaxBodyFileBytes + 1];
                await window.UploadBodyAsync();
                AllLanguages((false, large, false, Localization.GetLocalizedString("COMPOSER_CODE_BODY_TOO_LARGE")));

                held = new byte[RequestCodeExportOperation.MaxInlineBodyBytes];
                await window.UploadBodyAsync();
                AllLanguages(both);
            }
            finally
            {
                window.Close();
            }
        });

        [Fact]
        public Task AManagedRoute_LeavesNeitherExport() => _application.RunAsync(async () =>
        {
            var provider = new ListingRouteProvider();
            var window = RequestComposerWindow.ForNewRequest(confirm: NoQuestion, managedReplayRoutes: provider);
            var copied = new List<string>();
            window.CopyText = copied.Add;
            window.PrepareCode = (_, _) => throw new Xunit.Sdk.XunitException("A managed route prepares no code.");
            window.ChooseCodeFolder = _ => throw new Xunit.Sdk.XunitException("A managed route saves no code.");
            try
            {
                string managed = Localization.GetLocalizedString("COMPOSER_CODE_MANAGED_ROUTE");
                Find<TextBox>(window, "UrlBox").Text = Url;
                Find<ChoiceCard>(window, "ManagedRouteCard").IsChecked = true;
                ComboBox routes = Find<ComboBox>(window, "ManagedRouteBox");
                routes.SelectedItem = routes.Items.Cast<ComboBoxItem>().Single(item => item.IsEnabled);

                foreach (CodeLanguage language in RequestCodeExportOperation.Languages)
                {
                    MenuItem copy = CopyRow(window, language);
                    MenuItem save = SaveRow(window, language);
                    Assert.Equal(
                        (false, managed, false, managed), (copy.IsEnabled, copy.ToolTip, save.IsEnabled, save.ToolTip));
                    await window.CopyCodeAsync(language);
                    Assert.Equal(managed, Status(window));
                    await window.SaveCodeAsync(language);
                    Assert.Equal(managed, Status(window));
                }

                Assert.Empty(copied);
            }
            finally
            {
                window.Close();
            }
        });

        [Fact]
        public Task NeitherExport_IsAvailableInRawMode_AndBothComeBackWithParsedMode() =>
            _application.RunAsync(async () =>
        {
            var window = RequestComposerWindow.ForNewRequest(confirm: NoQuestion);
            var copied = new List<string>();
            window.CopyText = copied.Add;
            window.PrepareCode = (_, _) => throw new Xunit.Sdk.XunitException("Raw mode prepares no code.");
            window.ChooseCodeFolder = _ => throw new Xunit.Sdk.XunitException("Raw mode saves no code.");
            try
            {
                string raw = Localization.GetLocalizedString("COMPOSER_CODE_RAW");
                Find<TextBox>(window, "UrlBox").Text = Url;
                ChooseVersion(window, ReplayHttpVersion.Http11);
                await window.SwitchModeAsync();

                Assert.All(CodeRows(window), row => Assert.Equal((false, (object)raw), (row.IsEnabled, row.ToolTip)));
                await window.CopyCodeAsync(CodeLanguage.Python);
                Assert.Equal(raw, Status(window));
                Find<TextBlock>(window, "StatusText").Text = "-";
                await window.SaveCodeAsync(CodeLanguage.CSharp);
                Assert.Equal(raw, Status(window));
                Assert.Empty(copied);

                await window.SwitchModeAsync();

                Assert.All(CodeRows(window), row => Assert.Equal((true, (object)null), (row.IsEnabled, row.ToolTip)));
            }
            finally
            {
                window.Close();
            }
        });

        [Theory]
        [InlineData("powershell", "System.Net.Http.HttpClient")]
        [InlineData("csharp", "System.Net.Http.HttpClient")]
        [InlineData("python", "http.client")]
        public Task CopyCode_CopiesTheRequestAsItWasWhenSelected_PreparedAndRenderedOffTheUiThread(
            string name, string client) => _application.RunAsync(async () =>
            {
                CodeLanguage language = CodeExports.Language(name);
                var window = RequestComposerWindow.ForNewRequest(confirm: NoQuestion);
                var copied = new List<string>();
                var work = new List<string>();
                var requests = new List<CodeExportRequest>();
                var preparing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var proceed = new ManualResetEventSlim();
                window.CopyText = copied.Add;
                window.PrepareCode = (request, token) =>
                {
                    work.Add("prepare on the UI thread: " + window.Dispatcher.CheckAccess());
                    requests.Add(request);
                    preparing.TrySetResult();
                    Assert.True(proceed.Wait(Patience));
                    return CodeExports.ExecuteAsync(request, token);
                };
                window.WriteCode = (export, bodyFile, stream, token) =>
                {
                    string where = bodyFile == null ? "inline" : bodyFile.RelativePath;
                    work.Add($"write {where}, on the UI thread: " + window.Dispatcher.CheckAccess());
                    RequestCodeRenderer.Write(export, bodyFile, stream, token);
                };
                try
                {
                    Find<TextBox>(window, "MethodBox").Text = "PUT";
                    Find<TextBox>(window, "UrlBox").Text = Url;
                    Find<TextBox>(window, "HeadersBox").Text = "X-Test: copied";
                    Find<TextBox>(window, "BodyBox").Text = "copied body";
                    ChooseVersion(window, ReplayHttpVersion.Http11);

                    Task copying = window.CopyCodeAsync(language);

                    await preparing.Task.WaitAsync(Patience);
                    Assert.Equal(Localization.GetLocalizedString("COMPOSER_CODE_PREPARING"), Status(window));
                    Assert.All(CodeRows(window), row => Assert.False(row.IsEnabled));
                    Assert.True(Find<Button>(window, "CancelSendButton").IsEnabled);
                    Find<TextBox>(window, "UrlBox").Text = "http://127.0.0.1:9/changed";
                    Find<TextBox>(window, "HeadersBox").Text = "X-Test: changed";
                    ChooseVersion(window, ReplayHttpVersion.Auto);
                    proceed.Set();
                    await copying.WaitAsync(Patience);

                    Assert.Equal(
                        new[] { "prepare on the UI thread: False", "write inline, on the UI thread: False" }, work);
                    CodeExportRequest request = Assert.Single(requests);
                    Assert.Equal(
                        (language, ReplayHttpVersion.Http11, 0, true, Url),
                        (request.Language, request.Transport.HttpVersion, request.FollowRedirects, request.Inline,
                            request.Draft.Url));
                    string code = Assert.Single(copied);
                    Assert.Contains(client, code, StringComparison.Ordinal);
                    Assert.Contains(CodeExports.Literal(language, "copied"), code, StringComparison.Ordinal);
                    string body = Convert.ToBase64String(Encoding.UTF8.GetBytes("copied body"));
                    Assert.Contains(body, code, StringComparison.Ordinal);
                    Assert.DoesNotContain("changed", code, StringComparison.Ordinal);
                    Assert.DoesNotContain("curl", code, StringComparison.OrdinalIgnoreCase);
                    Assert.Equal(Localization.GetLocalizedString("COMPOSER_CODE_COPIED"), Status(window));
                }
                finally
                {
                    proceed.Set();
                    window.Close();
                }
            });

        [Theory]
        [InlineData(64 * 1024)]
        [InlineData(64 * 1024 + 1)]
        public Task CopyCode_HoldsABodyInTheEditorTo64KiB_WhenItIsPrepared(int length) =>
            _application.RunAsync(async () =>
        {
            var window = RequestComposerWindow.ForNewRequest(confirm: NoQuestion);
            var copied = new List<string>();
            var prepared = new List<bool>();
            window.CopyText = copied.Add;
            window.PrepareCode = (request, token) =>
            {
                prepared.Add(window.Dispatcher.CheckAccess());
                return CodeExports.ExecuteAsync(request, token);
            };
            try
            {
                Find<TextBox>(window, "MethodBox").Text = "POST";
                Find<TextBox>(window, "UrlBox").Text = Url;
                Find<TextBox>(window, "BodyBox").Text = new string('a', length);
                Assert.True(CopyRow(window, CodeLanguage.Python).IsEnabled);

                await window.CopyCodeAsync(CodeLanguage.Python);

                Assert.Equal(new[] { false }, prepared);
                if (length <= RequestCodeExportOperation.MaxInlineBodyBytes)
                {
                    Assert.Single(copied);
                    Assert.Equal(Localization.GetLocalizedString("COMPOSER_CODE_COPIED"), Status(window));
                }
                else
                {
                    Assert.Empty(copied);
                    Assert.Equal(Localization.GetLocalizedString("COMPOSER_CODE_LARGE_BODY"), Status(window));
                }
            }
            finally
            {
                window.Close();
            }
        });

        [Theory]
        [InlineData("powershell", ".ps1")]
        [InlineData("csharp", ".cs")]
        [InlineData("python", ".py")]
        public Task SaveCode_AsksWhereThenForTheContentOfANamedNewFolder_AndPublishesTheBundleThere(
            string name, string extension) => _application.RunAsync(async () =>
            {
                CodeLanguage language = CodeExports.Language(name);
                string parent = Path.Join(AppContext.BaseDirectory, "request-code");
                var steps = new List<string>();
                var answers = new Queue<bool>(new[] { false, true });
                var window = RequestComposerWindow.ForNewRequest(confirm: message =>
                {
                    steps.Add(message);
                    return answers.Dequeue();
                });
                var requests = new List<CodeExportRequest>();
                var published = new List<(string Path, IReadOnlyList<(string Path, byte[] Bytes)> Files, bool Ui)>();
                window.CodeClock = () => Now;
                window.PrepareCode = (request, token) =>
                {
                    requests.Add(request);
                    return CodeExports.ExecuteAsync(request, token);
                };
                window.ChooseCodeFolder = chosen =>
                {
                    steps.Add("where " + chosen);
                    return parent;
                };
                window.PublishCodeBundle = (path, files, _) =>
                {
                    published.Add((path, Written(files), window.Dispatcher.CheckAccess()));
                    return PrivateFilePublication.Published;
                };
                try
                {
                    byte[] body = Encoding.UTF8.GetBytes("canary-body");
                    Find<TextBox>(window, "MethodBox").Text = "POST";
                    Find<TextBox>(window, "UrlBox").Text = Url;
                    Find<TextBox>(window, "BodyBox").Text = "canary-body";

                    await window.SaveCodeAsync(language);

                    Assert.Equal(2, steps.Count);
                    Assert.Equal("where " + language, steps[0]);
                    Assert.Contains(
                        Path.Join(parent, "xmat-code-20261219-162209-"), steps[1], StringComparison.Ordinal);
                    Assert.Equal(Localization.GetLocalizedString("COMPOSER_SAVE_CANCELLED"), Status(window));
                    Assert.Empty(published);

                    await window.SaveCodeAsync(language);

                    Assert.Equal(4, steps.Count);
                    Assert.Equal("where " + language, steps[2]);
                    Assert.All(requests, request => Assert.False(request.Inline));
                    (string path, IReadOnlyList<(string Path, byte[] Bytes)> files, bool onUiThread) =
                        Assert.Single(published);
                    Assert.False(onUiThread);
                    Assert.Equal(parent, Path.GetDirectoryName(path));
                    Assert.Matches(NamePattern, Path.GetFileName(path));
                    Assert.Equal(
                        Localization.GetLocalizedString("COMPOSER_SAVE_CODE_CONSENT", body.Length, path), steps[3]);
                    Assert.NotEqual(steps[1], steps[3]);
                    Assert.Equal(
                        new[] { "code/00001" + extension, "bodies/00001.bin" }, files.Select(file => file.Path));
                    Assert.Equal(body, files[1].Bytes);
                    string code = Encoding.UTF8.GetString(files[0].Bytes);
                    string bodyFile = CodeExports.Literal(language, "../bodies/00001.bin");
                    Assert.Contains(bodyFile, code, StringComparison.Ordinal);
                    Assert.Contains(
                        Convert.ToHexString(SHA256.HashData(body)), code, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain(Convert.ToBase64String(body), code, StringComparison.Ordinal);
                    Assert.Equal(Localization.GetLocalizedString("COMPOSER_SAVED_CODE", path), Status(window));
                }
                finally
                {
                    window.Close();
                }
            });

        [Fact]
        public Task SaveCode_NamesEachNewFolderUniquely_WithinOneSecond() => _application.RunAsync(async () =>
        {
            string parent = Path.Join(AppContext.BaseDirectory, "unique-code");
            var consents = new List<string>();
            var published = new List<string>();
            var window = RequestComposerWindow.ForNewRequest(confirm: message =>
            {
                consents.Add(message);
                return true;
            });
            window.CodeClock = () => Now;
            window.ChooseCodeFolder = _ => parent;
            window.PublishCodeBundle = (path, _, _) =>
            {
                published.Add(path);
                return PrivateFilePublication.Published;
            };
            try
            {
                Find<TextBox>(window, "UrlBox").Text = Url;

                for (int save = 1; save <= 3; save++)
                {
                    await window.SaveCodeAsync(CodeLanguage.Python);

                    Assert.Equal(save, published.Count);
                    Assert.Equal(Localization.GetLocalizedString("COMPOSER_SAVED_CODE", published[^1]), Status(window));
                }

                Assert.Equal(3, published.Distinct(StringComparer.OrdinalIgnoreCase).Count());
                Assert.All(published, path => Assert.Equal(parent, Path.GetDirectoryName(path)));
                Assert.All(published, path => Assert.Matches(NamePattern, Path.GetFileName(path)));
                Assert.Equal(
                    published.Select(path => Localization.GetLocalizedString("COMPOSER_SAVE_CODE_CONSENT", 0, path)),
                    consents);
            }
            finally
            {
                window.Close();
            }
        });

        [Theory]
        [InlineData(0, true)]
        [InlineData(1, false)]
        public Task SaveCode_ShowsTheWholePathThatItTakes_AndRefusesALongerOne(int over, bool taken) =>
            _application.RunAsync(async () =>
        {
            const string Hostile = "\u202E\u200B\u0301\uE000";
            const string FolderName = "xmat-code-20261219-162209-0123abcd";
            int parentChars = PrivateFolderPublisher.MaxPathChars + over - 1 - FolderName.Length;
            string parent = "C:\\" + new string(
                Enumerable.Range(0, parentChars - 3).Select(index => Hostile[index % Hostile.Length]).ToArray());
            var questions = new List<string>();
            var published = new List<string>();
            var window = RequestComposerWindow.ForNewRequest(confirm: taken
                ? message =>
                {
                    questions.Add(message);
                    return true;
                }
                : NoQuestion);
            window.CodeClock = () => Now;
            window.ChooseCodeFolder = _ => parent;
            window.PublishCodeBundle = (path, _, _) =>
            {
                published.Add(path);
                return PrivateFilePublication.Published;
            };
            try
            {
                Find<TextBox>(window, "UrlBox").Text = Url;

                await window.SaveCodeAsync(CodeLanguage.Python);

                if (taken)
                {
                    string path = Assert.Single(published);
                    string shown = UntrustedText.Show(path, int.MaxValue);
                    Assert.Equal(PrivateFolderPublisher.MaxPathChars, path.Length);
                    Assert.Matches(NamePattern, Path.GetFileName(path));
                    Assert.Equal(
                        path.Length + (parentChars - 3) * (UntrustedText.MaxShownCharsPerUnit - 1), shown.Length);
                    Assert.EndsWith("\\" + Path.GetFileName(path), shown, StringComparison.Ordinal);
                    Assert.Equal(
                        Localization.GetLocalizedString("COMPOSER_SAVE_CODE_CONSENT", 0, shown),
                        Assert.Single(questions));
                    Assert.Equal(Localization.GetLocalizedString("COMPOSER_SAVED_CODE", shown), Status(window));
                }
                else
                {
                    int longest = PrivateFolderPublisher.MaxPathChars - FolderName.Length - 1;
                    Assert.Equal(longest, RequestComposerWindow.MaxCodeParentChars);
                    Assert.Empty(published);
                    Assert.Equal(
                        Localization.GetLocalizedString("COMPOSER_SAVE_PATH_TOO_LONG", longest), Status(window));
                }
            }
            finally
            {
                window.Close();
            }
        });

        [Fact]
        public Task NewFolderNames_AreAllOneLength() => _application.RunAsync(() =>
        {
            DateTimeOffset[] times = [DateTimeOffset.MinValue, Now, DateTimeOffset.MaxValue];
            foreach (DateTimeOffset time in times)
            {
                string name = RequestComposerWindow.CodeFolderName(time);
                Assert.Matches("^xmat-code-[0-9]{8}-[0-9]{6}-[0-9a-f]{8}$", name);
                Assert.Equal(RequestComposerWindow.CodeFolderNameChars, name.Length);
            }

            return Task.CompletedTask;
        });

        [Fact]
        public Task SaveCode_OfARequestWithoutABody_PublishesTheProgramAlone() => _application.RunAsync(async () =>
        {
            var window = RequestComposerWindow.ForNewRequest(confirm: _ => true);
            var published = new List<IReadOnlyList<(string Path, byte[] Bytes)>>();
            window.ChooseCodeFolder = _ => Path.Join(AppContext.BaseDirectory, "empty-code");
            window.PublishCodeBundle = (_, files, _) =>
            {
                published.Add(Written(files));
                return PrivateFilePublication.Published;
            };
            try
            {
                Find<TextBox>(window, "UrlBox").Text = Url;

                await window.SaveCodeAsync(CodeLanguage.Python);

                Assert.Equal(new[] { "code/00001.py" }, Assert.Single(published).Select(file => file.Path));
            }
            finally
            {
                window.Close();
            }
        });

        [Theory]
        [InlineData(64 * 1024 * 1024, true)]
        [InlineData(64 * 1024 * 1024 + 1, false)]
        public Task SaveCode_HoldsABodyTo64MiB(int length, bool saved) => _application.RunAsync(async () =>
        {
            var window = RequestComposerWindow.ForNewRequest(confirm: saved ? _ => true : NoQuestion);
            byte[] held = new byte[length];
            string sha256 = Convert.ToHexString(SHA256.HashData(held));
            var bodies = new List<(string Path, long Length, string Sha256)>();
            window.ChooseBodyFile = () => Path.Join(AppContext.BaseDirectory, "held.bin");
            window.ReadBodyFile = (_, _) => Task.FromResult(new ReplayBodyRead(held, null));
            window.ChooseCodeFolder = _ => saved
                ? Path.Join(AppContext.BaseDirectory, "large-code")
                : throw new Xunit.Sdk.XunitException("Nothing is asked for a body that is too large.");
            window.PublishCodeBundle = (path, files, _) =>
            {
                using var sink = new HashingSink();
                files.Single(file => file.Folder == "bodies").Write(sink);
                bodies.Add((path, sink.Written, sink.Sha256));
                return PrivateFilePublication.Published;
            };
            try
            {
                Find<TextBox>(window, "MethodBox").Text = "PUT";
                Find<TextBox>(window, "UrlBox").Text = Url;
                await window.UploadBodyAsync();

                await window.SaveCodeAsync(CodeLanguage.CSharp);

                if (saved)
                {
                    (string path, long written, string hash) = Assert.Single(bodies);
                    Assert.Equal(((long)length, sha256), (written, hash));
                    Assert.Equal(Localization.GetLocalizedString("COMPOSER_SAVED_CODE", path), Status(window));
                }
                else
                {
                    Assert.Empty(bodies);
                    Assert.Equal(Localization.GetLocalizedString("COMPOSER_CODE_BODY_TOO_LARGE"), Status(window));
                }
            }
            finally
            {
                window.Close();
            }
        });

        [Fact]
        public Task SaveCode_PublishesANewPrivateFolderEachTime() => _application.RunAsync(async () =>
        {
            using var directory = new CliTestDirectory();
            var window = RequestComposerWindow.ForNewRequest(confirm: _ => true);
            window.CodeClock = () => Now;
            window.ChooseCodeFolder = _ => directory.Root;
            try
            {
                Find<TextBox>(window, "MethodBox").Text = "POST";
                Find<TextBox>(window, "UrlBox").Text = Url;
                Find<TextBox>(window, "BodyBox").Text = "canary-body";

                await window.SaveCodeAsync(CodeLanguage.PowerShell);

                string first = Assert.Single(directory.Entries());
                string bundle = Path.Join(directory.Root, first);
                Assert.Matches(NamePattern, first);
                Assert.Equal(Localization.GetLocalizedString("COMPOSER_SAVED_CODE", bundle), Status(window));
                Assert.Equal(
                    new[] { "bodies/00001.bin", "code/00001.ps1" },
                    Directory.GetFiles(bundle, "*", SearchOption.AllDirectories)
                        .Select(file => Path.GetRelativePath(bundle, file).Replace('\\', '/'))
                        .Order(StringComparer.Ordinal));
                Assert.Equal("canary-body"u8.ToArray(), File.ReadAllBytes(Path.Join(bundle, "bodies", "00001.bin")));
                CliAssert.OnlyCurrentUserCanOpen(bundle);
                string program = Path.Join(bundle, "code", "00001.ps1");
                string before = CliAssert.Sha256(program);

                await window.SaveCodeAsync(CodeLanguage.PowerShell);

                string[] entries = directory.Entries();
                Assert.Equal(2, entries.Length);
                Assert.Contains(first, entries);
                Assert.All(entries, entry => Assert.Matches(NamePattern, entry));
                Assert.Equal(before, CliAssert.Sha256(program));
            }
            finally
            {
                window.Close();
            }
        });

        [Theory]
        [InlineData("relative")]
        [InlineData("dot-dot")]
        [InlineData("line-break")]
        [InlineData("nul")]
        public Task SaveCode_InAFolderThatIsNoPlainPath_SavesNothing(string kind) => _application.RunAsync(async () =>
        {
            using var directory = new CliTestDirectory();
            string folder = kind switch
            {
                "relative" => @"..\..\" + directory.Name,
                "dot-dot" => Path.Join(directory.Root, "bodies", ".."),
                "line-break" => Path.Join(directory.Root, "bun\r\ndle"),
                _ => Path.Join(directory.Root, "bun\0dle"),
            };
            var window = RequestComposerWindow.ForNewRequest(confirm: _ => true);
            window.ChooseCodeFolder = _ => folder;
            try
            {
                Find<TextBox>(window, "MethodBox").Text = "POST";
                Find<TextBox>(window, "UrlBox").Text = Url;
                Find<TextBox>(window, "BodyBox").Text = "canary-body";

                await window.SaveCodeAsync(CodeLanguage.Python);

                Assert.Equal(Localization.GetLocalizedString("COMPOSER_SAVE_UNSUPPORTED"), Status(window));
                Assert.Empty(directory.Entries());
                if (kind == "relative")
                {
                    Assert.False(Directory.Exists(Path.Join(Environment.CurrentDirectory, folder)));
                }
            }
            finally
            {
                window.Close();
            }
        });

        [Theory]
        [InlineData("copy")]
        [InlineData("save")]
        public Task AnotherOrigin_IsExportedOnlyOnceAllowed_AndDecliningExportsNothing(string action) =>
            _application.RunAsync(async () =>
            {
                var steps = new List<string>();
                var answers = new Queue<bool>(action == "copy" ? new[] { false, true } : new[] { false, true, true });
                var window = new RequestComposerWindow(Capture(), confirm: message =>
                {
                    steps.Add(message);
                    return answers.Dequeue();
                });
                var copied = new List<string>();
                var published = new List<string>();
                window.CopyText = copied.Add;
                window.ChooseCodeFolder = _ =>
                {
                    steps.Add("where");
                    return Path.Join(AppContext.BaseDirectory, "moved-code");
                };
                window.PublishCodeBundle = (path, files, _) =>
                {
                    Assert.Equal(new[] { "code/00001.py" }, Written(files).Select(file => file.Path));
                    published.Add(path);
                    return PrivateFilePublication.Published;
                };
                try
                {
                    Find<TextBox>(window, "UrlBox").Text = "http://127.0.0.2:9/data";
                    string origin = Localization.GetLocalizedString("COMPOSER_CURL_ORIGIN", "http://127.0.0.2:9");
                    Func<Task> export = action == "copy"
                        ? () => window.CopyCodeAsync(CodeLanguage.Python)
                        : () => window.SaveCodeAsync(CodeLanguage.Python);

                    await export();

                    Assert.Equal(action == "copy" ? new[] { origin } : new[] { "where", origin }, steps);
                    Assert.Empty(copied);
                    Assert.Empty(published);

                    steps.Clear();
                    await export();

                    Assert.Equal(action == "copy" ? 1 : 0, copied.Count);
                    Assert.Equal(action == "copy" ? 0 : 1, published.Count);
                    string consent = action == "copy"
                        ? null
                        : Localization.GetLocalizedString("COMPOSER_SAVE_CODE_CONSENT", 0, published[0]);
                    Assert.Equal(action == "copy" ? new[] { origin } : new[] { "where", origin, consent }, steps);
                    Assert.Empty(answers);
                }
                finally
                {
                    window.Close();
                }
            });

        [Theory]
        [InlineData("copy", "cancel")]
        [InlineData("copy", "close")]
        [InlineData("copy", "late")]
        [InlineData("save", "cancel")]
        [InlineData("save", "close")]
        [InlineData("save", "late")]
        public Task Exporting_StopsWhenCancelledOrClosed_AndDropsALateResult(string action, string stop) =>
            _application.RunAsync(async () =>
            {
                var window = RequestComposerWindow.ForNewRequest(confirm: NoQuestion);
                var copied = new List<string>();
                var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                bool closed = false;
                window.CopyText = copied.Add;
                window.ChooseCodeFolder = _ => throw new Xunit.Sdk.XunitException("Nothing is asked after a cancel.");
                window.PublishCodeBundle =
                    (_, _, _) => throw new Xunit.Sdk.XunitException("Nothing is saved after a cancel.");
                window.PrepareCode = (request, token) =>
                {
                    started.TrySetResult(window.Dispatcher.CheckAccess());
                    bool cancelled = token.WaitHandle.WaitOne(Patience);
                    if (stop != "late")
                        token.ThrowIfCancellationRequested();
                    Assert.True(cancelled);
                    return CodeExports.ExecuteAsync(request, CancellationToken.None);
                };
                try
                {
                    Find<TextBox>(window, "UrlBox").Text = Url;

                    Task working = action == "copy"
                        ? window.CopyCodeAsync(CodeLanguage.CSharp)
                        : window.SaveCodeAsync(CodeLanguage.CSharp);

                    Assert.False(await started.Task.WaitAsync(Patience));
                    Assert.Equal(Localization.GetLocalizedString("COMPOSER_CODE_PREPARING"), Status(window));
                    Assert.False(Find<Grid>(window, "RequestEditor").IsEnabled);
                    Assert.All(CodeRows(window), row => Assert.False(row.IsEnabled));
                    Assert.True(Find<Button>(window, "CancelSendButton").IsEnabled);
                    if (stop == "close")
                    {
                        window.Close();
                        closed = true;
                    }
                    else
                    {
                        window.CancelSend();
                    }

                    await working.WaitAsync(Patience);

                    Assert.Empty(copied);
                    if (!closed)
                    {
                        Assert.Equal(
                            Localization.GetLocalizedString(
                                action == "copy" ? "COMPOSER_COPY_CURL_CANCELLED" : "COMPOSER_SAVE_CANCELLED"),
                            Status(window));
                        Assert.All(CodeRows(window), row => Assert.True(row.IsEnabled));
                    }
                }
                finally
                {
                    if (!closed)
                    {
                        window.Close();
                    }
                }
            });

        [Theory]
        [InlineData("Published", "COMPOSER_SAVED_CODE")]
        [InlineData("Exists", "COMPOSER_SAVE_CODE_EXISTS")]
        [InlineData("Unsupported", "COMPOSER_SAVE_UNSUPPORTED")]
        [InlineData("Cancelled", "COMPOSER_SAVE_CANCELLED")]
        [InlineData("Failed", "COMPOSER_SAVE_CODE_FAILED")]
        [InlineData("CleanupFailed", "COMPOSER_SAVE_CODE_CLEANUP_FAILED")]
        public Task EveryPublicationOutcome_IsWorded_AlsoAfterALateCancel(string outcome, string key) =>
            _application.RunAsync(async () =>
            {
                var window = RequestComposerWindow.ForNewRequest(confirm: _ => true);
                var publishing = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                window.ChooseCodeFolder = _ => Path.Join(AppContext.BaseDirectory, "program-code");
                window.PublishCodeBundle = (path, _, token) =>
                {
                    publishing.TrySetResult(window.Dispatcher.CheckAccess() ? null : path);
                    Assert.True(token.WaitHandle.WaitOne(Patience));
                    return Enum.Parse<PrivateFilePublication>(outcome);
                };
                try
                {
                    Find<TextBox>(window, "UrlBox").Text = Url;

                    Task saving = window.SaveCodeAsync(CodeLanguage.CSharp);

                    string path = await publishing.Task.WaitAsync(Patience);
                    Assert.NotNull(path);
                    Assert.Equal(Localization.GetLocalizedString("COMPOSER_SAVING", path), Status(window));
                    window.CancelSend();
                    await saving.WaitAsync(Patience);

                    Assert.Equal(Localization.GetLocalizedString(key, path), Status(window));
                }
                finally
                {
                    window.Close();
                }
            });

        [Theory]
        [InlineData("head-body", "COMPOSER_CODE_HEAD_BODY")]
        [InlineData("control-header", "COMPOSER_CURL_CONTROL_HEADER")]
        [InlineData("http2-cleartext", "COMPOSER_HTTP_VERSION_HTTPS")]
        [InlineData("non-ascii-header", "COMPOSER_CURL_INVALID")]
        [InlineData("not-base64", "COMPOSER_CURL_INVALID")]
        public Task WhatTheOperationRefuses_IsSaid_AndNothingIsExported(string refusal, string key) =>
            _application.RunAsync(async () =>
            {
                var window = RequestComposerWindow.ForNewRequest(confirm: NoQuestion);
                var copied = new List<string>();
                window.CopyText = copied.Add;
                window.ChooseCodeFolder = _ => throw new Xunit.Sdk.XunitException("Nothing is asked about a refusal.");
                try
                {
                    Find<TextBox>(window, "MethodBox").Text = refusal == "head-body" ? "HEAD" : "POST";
                    Find<TextBox>(window, "UrlBox").Text = Url;
                    Find<TextBox>(window, "HeadersBox").Text = refusal switch
                    {
                        "control-header" => "Fiddler-Host: 127.0.0.2",
                        "non-ascii-header" => "X-Test: caf\u00e9",
                        _ => "X-Test: refused",
                    };
                    Find<CheckBox>(window, "Base64Box").IsChecked = refusal == "not-base64";
                    Find<TextBox>(window, "BodyBox").Text = refusal == "not-base64" ? "%%%" : "body";
                    if (refusal == "http2-cleartext")
                    {
                        ChooseVersion(window, ReplayHttpVersion.Http2);
                    }

                    await window.CopyCodeAsync(CodeLanguage.PowerShell);
                    string notCopied = Status(window);
                    await window.SaveCodeAsync(CodeLanguage.PowerShell);

                    Assert.Equal(notCopied, Status(window));
                    if (key == "COMPOSER_CURL_INVALID")
                    {
                        string invalid = Localization.GetLocalizedString(key, string.Empty);
                        Assert.StartsWith(invalid, notCopied, StringComparison.Ordinal);
                    }
                    else
                    {
                        Assert.Equal(Localization.GetLocalizedString(key), notCopied);
                    }

                    Assert.Empty(copied);
                }
                finally
                {
                    window.Close();
                }
            });

        private static ProxyConnectionModel Capture() =>
            new(7, "200", DateTime.UtcNow, TimeSpan.Zero, "http", "127.0.0.1:9", "GET", "/data",
                "GET /data HTTP/1.1\r\nHost: 127.0.0.1:9\r\nAuthorization: Bearer canary-credential\r\n", [],
                "HTTP/1.1 200 OK\r\n", [], "127.0.0.1");

        private static IReadOnlyList<(string Path, byte[] Bytes)> Written(IReadOnlyList<PrivateFolderFile> files) =>
            files.Select(file =>
            {
                using var stream = new MemoryStream();
                file.Write(stream);
                return (file.Folder == null ? file.Name : file.Folder + "/" + file.Name, stream.ToArray());
            }).ToList();

        private static void ChooseVersion(Window window, ReplayHttpVersion version)
        {
            var box = Find<ComboBox>(window, "HttpVersionBox");
            box.SelectedItem = box.Items.Cast<ComboBoxItem>().Single(item => version.Equals(item.Tag));
        }

        private static MenuItem CopyRow(Window window, CodeLanguage language) =>
            Find<MenuItem>(window, "Copy" + language + "CodeItem");

        private static MenuItem SaveRow(Window window, CodeLanguage language) =>
            Find<MenuItem>(window, "Save" + language + "CodeItem");

        private static IEnumerable<MenuItem> CodeRows(Window window) =>
            RequestCodeExportOperation.Languages.SelectMany(language => new[]
            {
                CopyRow(window, language),
                SaveRow(window, language),
            });

        private static string LanguageKey(CodeLanguage language) => language switch
        {
            CodeLanguage.PowerShell => "COMPOSER_CODE_LANGUAGE_POWERSHELL",
            CodeLanguage.CSharp => "COMPOSER_CODE_LANGUAGE_CSHARP",
            _ => "COMPOSER_CODE_LANGUAGE_PYTHON",
        };

        private static void Show(Window window, int width, int height)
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
            window.Activate();
            WpfTestHost.Pump();
        }

        private static Rect Bounds(FrameworkElement element, Visual ancestor) =>
            element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));

        private static T Find<T>(Window window, string name) where T : class => Assert.IsType<T>(window.FindName(name));

        private static string Status(Window window) => Find<TextBlock>(window, "StatusText").Text;

        private sealed class ListingRouteProvider : IManagedReplayRouteProvider
        {
            private readonly ManagedReplayRouteChoice _route = new(
                Guid.NewGuid(),
                Guid.NewGuid(),
                "Local test",
                "127.0.0.1:8080",
                ManagedReplayRouteAvailability.Available);

            public IReadOnlyList<ManagedReplayRouteChoice> GetRoutes() => [_route];

            public ManagedReplayRouteAcquisition TryAcquire(ManagedReplayRouteSelection selection) => null;
        }
    }
}
