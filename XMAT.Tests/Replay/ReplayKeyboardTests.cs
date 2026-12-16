// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using XMAT.Models;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;

namespace XMAT.Tests.Replay
{
    // R reissues the selected rows in list order and Shift+R opens the Direct counts, through the menu's preparation;
    // only a first press with no modifier but Shift and no composition counts, where the item is available.
    [Collection(CaptureUiApplicationCollection.Name)]
    public sealed class ReplayKeyboardTests
    {
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

        private readonly CaptureUiApplicationFixture _application;

        public ReplayKeyboardTests(CaptureUiApplicationFixture application) => _application = application;

        static ReplayKeyboardTests() => Localization.LoadLanguage("en-us");

        // Whatever is selected while it asks; declined, it sends nothing, and it never asks for a managed route.
        [Fact]
        public Task R_ReissuesTheSelectedRowsInListOrder_AsTheyAreWhenItIsPressed() => _application.RunAsync(async () =>
        {
            await using var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
            var model = new CaptureAppModel(Dispatcher.CurrentDispatcher);
            var routes = new CountingRoutes();
            var questions = new List<string>();
            var messages = new List<string>();
            bool accept = false;
            ProxyConnectionModel first = Capture(1, server.Port, "/one", "POST");
            ProxyConnectionModel second = Capture(2, server.Port, "/two", "POST");
            ProxyConnectionModel third = Capture(3, server.Port, "/three", "POST");
            DataGrid grid = null;
            CaptureConnectionView view = View(model, routes, messages, message =>
            {
                questions.Add(message);
                grid.SelectedItems.Clear();
                grid.SelectedItems.Add(second);
                return accept;
            }, first, second, third);
            Window host = Host(view);
            try
            {
                grid = (DataGrid)view.FindName("ConnectionList");
                DataGridCell cell = Cell(grid, third);
                Assert.True(cell.Focus());
                Select(grid, third, first);
                string expected = await QuestionAsync(new ReissueRequest(new[] { first, third }));

                Assert.True(Press(cell, Key.R));
                await WaitUntilAsync(() => questions.Count == 1 && Idle(view, first));
                Assert.Equal(expected, questions[0]);
                Assert.Equal(0, server.Connections);

                accept = true;
                Select(grid, third, first);
                Assert.True(Press(cell, Key.R));
                await WaitUntilAsync(() => server.Requests.Count == 2 && Idle(view, first));

                Assert.Equal(new[] { expected, expected }, questions);
                Assert.Equal(
                    new[] { "POST /one", "POST /three" },
                    server.Requests.Select(request => request.Method + " " + request.Target));
                Assert.Equal(0, routes.Asked);
                Assert.Empty(messages);
            }
            finally
            {
                host.Close();
                await RemoveAllAsync(model);
            }
        });

        // Under the row, asking nothing: Esc closes them back to the cell, the arrows move, and Enter on a count asks the
        // menu's question about that run, then sends it. They close with the view, sending nothing.
        [Fact]
        public Task ShiftR_OpensTheDirectCounts_WhichSendNothingUntilOneIsChosen() => _application.RunAsync(async () =>
        {
            await using var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
            var model = new CaptureAppModel(Dispatcher.CurrentDispatcher);
            var routes = new CountingRoutes();
            var questions = new List<string>();
            var messages = new List<string>();
            ProxyConnectionModel first = Capture(1, server.Port, "/one", "POST");
            ProxyConnectionModel second = Capture(2, server.Port, "/two", "POST");
            ProxyConnectionModel third = Capture(3, server.Port, "/three", "POST");
            bool accept = false;
            CaptureConnectionView view = View(model, routes, messages, message =>
            {
                questions.Add(message);
                return accept;
            }, first, second, third);
            view.ReadModifiers = () => ModifierKeys.Shift;
            Window host = Host(view);
            try
            {
                var grid = (DataGrid)view.FindName("ConnectionList");
                DataGridCell cell = Cell(grid, third);
                Assert.True(cell.Focus());
                Select(grid, third, first);

                Assert.True(Press(cell, Key.R));
                ContextMenu counts = await OpenedAsync(view);
                Assert.Same(HostListUiTests.Row(grid, third), counts.PlacementTarget);
                Assert.Equal(Words("REPLAY_REISSUE_SEVERAL"), AutomationProperties.GetName(counts));
                MenuItem[] items = counts.Items.OfType<MenuItem>().ToArray();
                Assert.Equal(new[] { 2, 5, 10, 25, 100 }, items.Select(item => Request(item).Repeat));
                Assert.All(items, item =>
                {
                    ReissueRequest request = Request(item);
                    Assert.Equal(new[] { first, third }, request.Captures);
                    Assert.Equal((false, false), (request.Unconditional, request.Verify));
                    Assert.Null(request.ManagedRoute);
                    Assert.Equal(Words("REPLAY_REISSUE_TIMES", request.Repeat), item.Header);
                    Assert.Same(WebServiceProxyCommands.Reissue, item.Command);
                    Assert.Same(view, item.CommandTarget);
                });
                Assert.Empty(questions);
                Assert.Equal(0, server.Connections);

                Assert.True(Press(counts, Key.Down));
                Assert.Same(items[0], Keyboard.FocusedElement);
                Assert.True(Press(items[0], Key.Escape));
                await WaitUntilAsync(() => !counts.IsOpen && view.ReissueCountsMenu == null);
                WpfTestHost.Pump();
                Assert.True(cell.IsKeyboardFocused);
                Assert.Null(counts.PlacementTarget);
                Assert.Empty(questions);
                Assert.Equal(0, server.Connections);

                accept = true;
                string expected = await QuestionAsync(new ReissueRequest(new[] { first, third }, Repeat: 2));
                Assert.True(Press(cell, Key.R));
                counts = await OpenedAsync(view);
                items = counts.Items.OfType<MenuItem>().ToArray();
                Assert.True(Press(counts, Key.Down));
                Assert.True(Press(items[0], Key.Down));
                Assert.Same(items[1], Keyboard.FocusedElement);
                Assert.True(Press(items[1], Key.Up));
                Assert.Same(items[0], Keyboard.FocusedElement);
                Assert.True(Press(items[0], Key.Enter));
                await WaitUntilAsync(() => server.Requests.Count == 4 && Idle(view, first));

                Assert.Equal(expected, Assert.Single(questions));
                Assert.Equal(
                    new[] { "/one", "/three", "/one", "/three" },
                    server.Requests.Select(request => request.Target));

                Assert.True(Press(cell, Key.R));
                counts = await OpenedAsync(view);
                host.Content = null;
                await WaitUntilAsync(() => !counts.IsOpen && view.ReissueCountsMenu == null);
                WpfTestHost.Pump();
                Assert.Single(questions);
                Assert.Equal(4, server.Requests.Count);
                Assert.Equal(0, routes.Asked);
                Assert.Empty(messages);
            }
            finally
            {
                view.ReissueCountsMenu?.SetCurrentValue(ContextMenu.IsOpenProperty, false);
                host.Close();
                await RemoveAllAsync(model);
            }
        });

        // Not in the search box or on a header, with Ctrl, Alt or Windows, or when taken by an input method or dead key;
        // nor with nothing replayable selected, while the Replays tab can't record, or while a replay is being prepared.
        [Fact]
        public Task TheKeys_DoNothing_WhereReplayCouldNotActOrTheKeyIsNotTheirs() => _application.RunAsync(async () =>
        {
            await using var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
            var model = new CaptureAppModel(Dispatcher.CurrentDispatcher);
            var routes = new CountingRoutes();
            var questions = new List<string>();
            var messages = new List<string>();
            ProxyConnectionModel get = Capture(1, server.Port, "/one");
            ProxyConnectionModel tunnel = Capture(2, server.Port, "127.0.0.1:443", "CONNECT");
            CaptureConnectionView view = View(model, routes, messages, message =>
            {
                questions.Add(message);
                return true;
            }, get, tunnel);
            ModifierKeys held = ModifierKeys.None;
            view.ReadModifiers = () => held;
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Window host = Host(view);
            try
            {
                var grid = (DataGrid)view.FindName("ConnectionList");
                DataGridCell cell = Cell(grid, get);
                Assert.True(cell.Focus());
                Select(grid, get);

                foreach (ModifierKeys modifiers in new[]
                {
                    ModifierKeys.Control,
                    ModifierKeys.Alt,
                    ModifierKeys.Windows,
                    ModifierKeys.Control | ModifierKeys.Shift,
                })
                {
                    held = modifiers;
                    Assert.False(Press(cell, Key.R), modifiers.ToString());
                }

                held = ModifierKeys.None;
                Assert.False(Press(cell, Key.R, repeat: true));
                Assert.False(Press(cell, Key.R, mark: "MarkImeProcessed"));
                Assert.False(Press(cell, Key.R, mark: "MarkDeadCharProcessed"));
                Assert.False(Press(Assert.IsAssignableFrom<UIElement>(view.FindName("SearchBox")), Key.R));
                DataGridColumnHeader header =
                    Descendants(grid).OfType<DataGridColumnHeader>().First(item => item.Column != null);
                Assert.False(Press(header, Key.R));

                foreach (ModifierKeys modifiers in new[] { ModifierKeys.None, ModifierKeys.Shift })
                {
                    held = modifiers;
                    Select(grid);
                    Assert.False(Press(cell, Key.R), $"{modifiers} with nothing selected");
                    DataGridCell tunnelCell = Cell(grid, tunnel);
                    Assert.True(tunnelCell.Focus());
                    Select(grid, tunnel);
                    Assert.False(Press(tunnelCell, Key.R), $"{modifiers} on a row that can't be replayed");
                    Assert.True(cell.Focus());
                    Select(grid, get);
                    Assert.True(model.TryBeginCaptureDataOperation(out IDisposable operation));
                    using (operation)
                    {
                        Assert.False(Press(cell, Key.R), $"{modifiers} while the Replays tab can't record");
                    }
                }

                held = ModifierKeys.None;
                view.PrepareReplayMenu = async (snapshot, acquisition, token) =>
                {
                    entered.TrySetResult();
                    await release.Task.WaitAsync(token);
                    return await CaptureConnectionView.PreviewReplayMenuAsync(
                        snapshot, acquisition, cancellationToken: token);
                };
                Assert.True(Press(cell, Key.R));
                await entered.Task.WaitAsync(Patience);
                Assert.False(Press(cell, Key.R));
                held = ModifierKeys.Shift;
                Assert.False(Press(cell, Key.R));
                held = ModifierKeys.None;
                release.TrySetResult();
                await WaitUntilAsync(() => server.Requests.Count == 1 && Idle(view, get));
                WpfTestHost.Pump();

                Assert.Equal(
                    new[] { "GET /one" },
                    server.Requests.Select(request => request.Method + " " + request.Target));
                Assert.Null(view.ReissueCountsMenu);
                Assert.Empty(questions);
                Assert.Equal(0, routes.Asked);
                Assert.Empty(messages);
            }
            finally
            {
                release.TrySetResult();
                host.Close();
                await RemoveAllAsync(model);
            }
        });

        // From start to completion (TextCompositionManager) R and Shift+R stay the composition's; a fresh R afterwards
        // reissues, and an abandoned composition holds the keys no longer once the focus moves.
        [Fact]
        public Task ACompositionInProgress_KeepsR_UntilItCompletes() => _application.RunAsync(async () =>
        {
            await using var server = new LoopbackHttpServer(_ => LoopbackResponse.Ok());
            var model = new CaptureAppModel(Dispatcher.CurrentDispatcher);
            var questions = new List<string>();
            var messages = new List<string>();
            ProxyConnectionModel first = Capture(1, server.Port, "/one");
            ProxyConnectionModel second = Capture(2, server.Port, "/two");
            CaptureConnectionView view = View(model, new CountingRoutes(), messages, message =>
            {
                questions.Add(message);
                return true;
            }, first, second);
            Window host = Host(view);
            var grid = (DataGrid)view.FindName("ConnectionList");
            TextComposition composition = null;
            int starts = 0;
            int updates = 0;
            int completions = 0;
            TextCompositionEventHandler started = (_, e) =>
                starts += ReferenceEquals(e.TextComposition, composition) ? 1 : 0;
            TextCompositionEventHandler updated = (_, e) =>
                updates += ReferenceEquals(e.TextComposition, composition) ? 1 : 0;
            TextCompositionEventHandler completed = (_, e) =>
                completions += ReferenceEquals(e.TextComposition, composition) ? 1 : 0;
            grid.AddHandler(TextCompositionManager.PreviewTextInputStartEvent, started, true);
            grid.AddHandler(TextCompositionManager.PreviewTextInputUpdateEvent, updated, true);
            grid.AddHandler(TextCompositionManager.PreviewTextInputEvent, completed, true);
            try
            {
                DataGridCell cell = Cell(grid, first);
                Assert.True(cell.Focus());
                Select(grid, first);

                composition = new TextComposition(InputManager.Current, cell, "r", TextCompositionAutoComplete.Off);
                TextCompositionManager.StartComposition(composition);
                TextCompositionManager.UpdateComposition(composition);
                Assert.Equal((1, 1, 0), (starts, updates, completions));

                Assert.False(Press(cell, Key.R));
                view.ReadModifiers = () => ModifierKeys.Shift;
                Assert.False(Press(cell, Key.R));
                view.ReadModifiers = () => ModifierKeys.None;
                Assert.Null(view.ReissueCountsMenu);
                Assert.Equal(0, server.Connections);
                Assert.Equal((1, 1, 0), (starts, updates, completions));

                TextCompositionManager.CompleteComposition(composition);
                WpfTestHost.Pump();
                Assert.Equal(1, completions);
                Assert.Equal(0, server.Connections);

                Assert.True(Press(cell, Key.R));
                await WaitUntilAsync(() => server.Requests.Count == 1 && Idle(view, first));

                composition = new TextComposition(
                    InputManager.Current, cell, "abandoned", TextCompositionAutoComplete.Off);
                starts = updates = completions = 0;
                TextCompositionManager.StartComposition(composition);
                Assert.Equal(1, starts);
                Assert.False(Press(cell, Key.R));
                DataGridCell other = Cell(grid, second);
                Assert.True(other.Focus());
                Select(grid, second);
                Assert.True(Press(other, Key.R));
                await WaitUntilAsync(() => server.Requests.Count == 2 && Idle(view, second));

                Assert.Equal(new[] { "/one", "/two" }, server.Requests.Select(request => request.Target));
                Assert.Equal(0, completions);
                Assert.Empty(questions);
                Assert.Empty(messages);
            }
            finally
            {
                if (composition != null && completions == 0)
                {
                    TextCompositionManager.CompleteComposition(composition);
                }

                grid.RemoveHandler(TextCompositionManager.PreviewTextInputStartEvent, started);
                grid.RemoveHandler(TextCompositionManager.PreviewTextInputUpdateEvent, updated);
                grid.RemoveHandler(TextCompositionManager.PreviewTextInputEvent, completed);
                host.Close();
                await RemoveAllAsync(model);
            }
        });

        // Only Reissue shows R and Reissue several times Shift+R, also to assistive technology: beside the label in the
        // original look and under it, taking no room, in the new; every label and key is whole.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void OnlyTheDirectItems_ShowTheKeys_WhereTheLookShowsThem(bool newLook)
        {
            _application.Run(window =>
            {
                bool previousLook = LookState.Current.IsNewLook;
                try
                {
                    LookState.Current.IsNewLook = newLook;
                    window.Resources.MergedDictionaries.Add(Look(newLook));
                    ProxyConnectionModel row = Capture(1, 8081, "/one");
                    CaptureConnectionView view = HostListUiTests.CaptureView(new HostListPolicy(), row);
                    view.ManagedReplayRoutes = new CountingRoutes();
                    HostListUiTests.ShowCaptureView(window, view);
                    var grid = (DataGrid)view.FindName("ConnectionList");
                    ContextMenu menu = HostListUiTests.Open(HostListUiTests.Row(grid, row));
                    try
                    {
                        (MenuItem replay, MenuItem reissue, MenuItem several) = ReplayItems(menu);
                        AssertKey(reissue, "R", newLook);
                        AssertKey(several, "Shift+R", newLook);
                        MenuItem[] others = Flatten(replay).Except(new[] { reissue, several }).ToArray();
                        Assert.Contains(
                            others,
                            item => (item.CommandParameter as ReissueRequest)?.ManagedRoute != null);
                        Assert.All(others, item =>
                        {
                            Assert.Equal(string.Empty, item.InputGestureText);
                            Assert.Null(MenuRow.GetDescription(item));
                            Assert.Equal(
                                string.Empty,
                                UIElementAutomationPeer.CreatePeerForElement(item).GetAcceleratorKey());
                        });

                        replay.IsSubmenuOpen = true;
                        PumpUntil(() => replay.IsSubmenuOpen && Realized(reissue) && Realized(several));
                        AssertReadable(reissue, "R", newLook);
                        AssertReadable(several, "Shift+R", newLook);
                        replay.IsSubmenuOpen = false;
                    }
                    finally
                    {
                        menu.IsOpen = false;
                        WpfTestHost.Pump();
                    }
                }
                finally
                {
                    LookState.Current.IsNewLook = previousLook;
                }
            });
        }

        // Labels and keys are whole, the keys under the labels taking no room beside them, and Shift+R's counts too.
        [Fact]
        public void At225PercentText_TheKeysTakeNoRoomFromTheLabels_AndShiftRsCountsAreWhole()
        {
            _application.Run(window =>
            {
                bool previousLook = LookState.Current.IsNewLook;
                try
                {
                    LookState.Current.IsNewLook = true;
                    ResourceDictionary look = Look(newLook: true, highContrast: true);
                    double fontSize = (double)look["BaseFontSize"] * 2.25;
                    TextScale.Apply(look, 2.25);
                    window.Resources.MergedDictionaries.Add(look);
                    ProxyConnectionModel row = Capture(1, 8081, "/one");
                    CaptureConnectionView view = HostListUiTests.CaptureView(new HostListPolicy(), row);
                    view.ManagedReplayRoutes = new CountingRoutes();
                    view.ReplayTarget = new ReplayRecordingTarget(
                        new CaptureAppModel(Dispatcher.CurrentDispatcher), UiThread(), tableOf: _ => null);
                    view.ReadModifiers = () => ModifierKeys.Shift;
                    HostListUiTests.ShowCaptureView(window, view);
                    var grid = (DataGrid)view.FindName("ConnectionList");
                    ContextMenu menu = HostListUiTests.Open(HostListUiTests.Row(grid, row));
                    try
                    {
                        (MenuItem replay, MenuItem reissue, MenuItem several) = ReplayItems(menu);
                        replay.IsSubmenuOpen = true;
                        PumpUntil(() => replay.IsSubmenuOpen && Realized(reissue) && Realized(several));
                        Assert.Equal(fontSize, AssertReadable(reissue, "R", newLook: true).FontSize, 3);
                        Assert.Equal(fontSize, AssertReadable(several, "Shift+R", newLook: true).FontSize, 3);
                        replay.IsSubmenuOpen = false;
                    }
                    finally
                    {
                        menu.IsOpen = false;
                        WpfTestHost.Pump();
                    }

                    DataGridCell cell = Cell(grid, row);
                    Assert.True(cell.Focus());
                    Select(grid, row);
                    Assert.True(Press(cell, Key.R));
                    ContextMenu counts = Assert.IsType<ContextMenu>(view.ReissueCountsMenu);
                    try
                    {
                        PumpUntil(() => counts.IsOpen && counts.Items.OfType<MenuItem>().All(Realized));
                        Assert.Same(counts.FindResource(GroupedMenu.SurfaceStyleKey), counts.Style);
                        MenuGroupHeader heading = Assert.Single(counts.Items.OfType<MenuGroupHeader>());
                        TextBlock title = Assert.Single(
                            Descendants(heading).OfType<TextBlock>(),
                            text => text.IsVisible && text.Text == Words("REPLAY_REISSUE_SEVERAL"));
                        AssertWhole(title, title.Text);
                        AssertShown(title);
                        Assert.All(
                            counts.Items.OfType<MenuItem>(),
                            item => Assert.Equal(fontSize, AssertReadable(item, null, newLook: true).FontSize, 3));
                    }
                    finally
                    {
                        counts.IsOpen = false;
                        WpfTestHost.Pump();
                    }
                }
                finally
                {
                    LookState.Current.IsNewLook = previousLook;
                }
            });
        }

        private static (MenuItem Replay, MenuItem Reissue, MenuItem Several) ReplayItems(ContextMenu menu)
        {
            MenuItem replay = Assert.Single(Flatten(menu), item => Equals(item.Header, Words("REPLAY_MENU")));
            MenuItem[] items = replay.Items.OfType<MenuItem>().ToArray();
            return (
                replay,
                Assert.Single(items, item => Equals(item.Header, Words("REPLAY_REISSUE"))),
                Assert.Single(items, item => Equals(item.Header, Words("REPLAY_REISSUE_SEVERAL"))));
        }

        // Beside its label in the original look, under it in the new; as its accelerator key, with no help text.
        private static void AssertKey(MenuItem item, string key, bool newLook)
        {
            Assert.Equal(newLook ? string.Empty : key, item.InputGestureText);
            Assert.Equal(newLook ? key : null, MenuRow.GetDescription(item));
            AutomationPeer peer = UIElementAutomationPeer.CreatePeerForElement(item);
            Assert.Equal(key, peer.GetAcceleratorKey());
            Assert.Equal(item.Header, peer.GetName());
            Assert.Equal(string.Empty, peer.GetHelpText());
        }

        // As its open menu lays it out at its font size and DPI: the header's label whole in its row, and KEY once and
        // whole, under the label in the new look or in the key column in the original, neither cut off. Returns the label.
        private static TextBlock AssertReadable(MenuItem item, string key, bool newLook)
        {
            TextBlock label = HeaderText(item);
            Assert.Equal(Unmarked(Assert.IsType<string>(item.Header)), label.Text);
            AssertWhole(label, label.Text);
            AssertShown(label);
            if (key == null)
            {
                return label;
            }

            var shown = Assert.IsType<TextBlock>(item.Template.FindName(newLook ? "Description" : "IGT", item));
            Assert.True(shown.IsVisible);
            Assert.Equal(key, shown.Text);
            Assert.Same(
                shown,
                Assert.Single(Descendants(item).OfType<TextBlock>(), text => text.IsVisible && text.Text == key));
            AssertWhole(shown, key);
            AssertShown(shown);
            Rect labelBounds = BoundsIn(label, item);
            Rect keyBounds = BoundsIn(shown, item);
            Assert.True(new Rect(-0.5, -0.5, item.ActualWidth + 1, item.ActualHeight + 1).Contains(keyBounds));
            if (newLook)
            {
                Assert.True(keyBounds.Top + 0.5 >= labelBounds.Bottom);
                Assert.Equal(0, Assert.IsType<ColumnDefinition>(item.Template.FindName("IGTCol", item)).ActualWidth);
            }
            else
            {
                Assert.True(keyBounds.Left + 0.5 >= labelBounds.Right);
            }

            return label;
        }

        // Its template applied and its header presented, with a size.
        private static bool Realized(MenuItem item) =>
            item.IsVisible &&
            item.Template?.FindName("HeaderHost", item) is ContentPresenter { ActualWidth: > 0, ActualHeight: > 0 } host &&
            VisualTreeHelper.GetChildrenCount(host) == 1;

        // The TextBlock that HeaderHost shows, plain or inside AccessText; never the key or a submenu's label.
        private static TextBlock HeaderText(MenuItem item)
        {
            Assert.True(Realized(item), $"'{item.Header}' isn't laid out in its open menu.");
            var host = (ContentPresenter)item.Template.FindName("HeaderHost", item);
            DependencyObject shown = VisualTreeHelper.GetChild(host, 0);
            return shown switch
            {
                AccessText access => Assert.Single(Descendants(access).OfType<TextBlock>()),
                TextBlock text => text,
                _ => throw new Xunit.Sdk.XunitException(
                    $"'{item.Header}' is shown by a {shown?.GetType().Name}, not by text."),
            };
        }

        // HEADER as a menu shows it: without the underscore that marks an access key, and with a doubled underscore once.
        private static string Unmarked(string header)
        {
            var shown = new StringBuilder(header.Length);
            bool marked = false;
            for (int index = 0; index < header.Length; index++)
            {
                if (header[index] == '_' && index + 1 < header.Length)
                {
                    if (header[index + 1] == '_')
                    {
                        index++;
                    }
                    else if (!marked)
                    {
                        marked = true;
                        continue;
                    }
                }

                shown.Append(header[index]);
            }

            return shown.ToString();
        }

        // SHOWN shows all of TEXT: on one line, or wrapped onto the lines that it has room for.
        private static void AssertWhole(TextBlock shown, string text)
        {
            var formatted = new FormattedText(
                text,
                System.Globalization.CultureInfo.CurrentUICulture,
                shown.FlowDirection,
                new Typeface(shown.FontFamily, shown.FontStyle, shown.FontWeight, shown.FontStretch),
                shown.FontSize,
                Brushes.Black,
                VisualTreeHelper.GetDpi(shown).PixelsPerDip);
            bool wraps = shown.TextWrapping != TextWrapping.NoWrap;
            if (wraps)
            {
                formatted.MaxTextWidth = shown.ActualWidth;
            }

            double width = wraps ? formatted.MinWidth : formatted.WidthIncludingTrailingWhitespace;
            Assert.True(
                shown.ActualWidth + 0.5 >= width && shown.ActualHeight + 0.5 >= formatted.Height,
                $"'{text}' has {shown.ActualWidth:0.###} x {shown.ActualHeight:0.###} DIPs of the " +
                $"{width:0.###} x {formatted.Height:0.###} that it needs.");
        }

        // Inside its menu's scroll viewer: an over-wide element is cut off at full width, so its size proves nothing.
        private static void AssertShown(FrameworkElement element)
        {
            DependencyObject parent = VisualTreeHelper.GetParent(element);
            while (parent != null && parent is not ScrollViewer)
            {
                parent = VisualTreeHelper.GetParent(parent);
            }

            ScrollViewer viewport = Assert.IsAssignableFrom<ScrollViewer>(parent);
            Rect bounds = BoundsIn(element, viewport);
            Assert.True(
                new Rect(-0.5, -0.5, viewport.ActualWidth + 1, viewport.ActualHeight + 1).Contains(bounds),
                $"'{(element as TextBlock)?.Text}' at {bounds} is cut off by its menu's " +
                $"{viewport.ActualWidth:0.###} x {viewport.ActualHeight:0.###} DIPs.");
        }

        // A capture's view of ROWS that records into MODEL and asks and tells the test, never a message box.
        private static CaptureConnectionView View(
            CaptureAppModel model,
            IManagedReplayRouteProvider routes,
            List<string> messages,
            Func<string, bool> confirm,
            params ProxyConnectionModel[] rows)
        {
            CaptureConnectionView view = HostListUiTests.CaptureView(new HostListPolicy(), rows);
            view.ManagedReplayRoutes = routes;
            view.ReplayTarget = new ReplayRecordingTarget(model, UiThread(), tableOf: _ => null);
            view.ConfirmReplay = confirm;
            view.ShowReplayMessage = (message, _) => messages.Add(message);
            return view;
        }

        // Shows VIEW off screen at its designed size, also on a smaller screen.
        private static Window Host(CaptureConnectionView view)
        {
            var host = new Window
            {
                Width = 700,
                Height = 220,
                Left = -12000,
                Top = -12000,
                WindowStartupLocation = WindowStartupLocation.Manual,
                ShowInTaskbar = false,
            };
            WpfTestHost.AllowSizesBeyondTheScreen(host);
            host.Width = 1280;
            host.Height = 720;
            host.Content = view;
            host.Show();
            WpfTestHost.Pump();
            return host;
        }

        private static ResourceDictionary Look(bool newLook, bool highContrast = false)
        {
            ResourceDictionary look = ThemeManager.CreateLook(newLook);
            ThemeManager.LoadTheme(look, "Light", newLook, highContrast);
            return look;
        }

        // The question that Replay > Reissue asks about REQUEST, from the menu's shared preview.
        private static async Task<string> QuestionAsync(ReissueRequest request)
        {
            var preview = await CaptureConnectionView.PreviewReplayMenuAsync(
                ReplaySnapshot.Of(request, "Test device"), acquisition: null);
            Assert.True(preview.Succeeded, preview.Diagnostics.FirstOrDefault()?.Code);
            return CaptureConnectionView.ConfirmationMessage(preview.Value);
        }

        private static async Task<ContextMenu> OpenedAsync(CaptureConnectionView view)
        {
            ContextMenu menu = Assert.IsType<ContextMenu>(view.ReissueCountsMenu);
            await WaitUntilAsync(() => menu.IsOpen && PresentationSource.FromVisual(menu) != null);
            menu.UpdateLayout();
            WpfTestHost.Pump();
            return menu;
        }

        // Whether Replay > Reissue of ROW could run now: no replay is being prepared or run, and the Replays tab can record.
        private static bool Idle(CaptureConnectionView view, ProxyConnectionModel row) =>
            WebServiceProxyCommands.Reissue.CanExecute(new ReissueRequest(new[] { row }), view);

        private static DataGridCell Cell(DataGrid grid, ProxyConnectionModel row) =>
            Assert.IsType<DataGridCell>(grid.Columns[0].GetCellContent(HostListUiTests.Row(grid, row))?.Parent);

        private static void Select(DataGrid grid, params ProxyConnectionModel[] rows)
        {
            grid.SelectedItems.Clear();
            Array.ForEach(rows, row => grid.SelectedItems.Add(row));
            WpfTestHost.Pump();
        }

        // As the keyboard raises it on the focused TARGET: the preview, then the press unless taken. REPEAT marks a held
        // repeat, and MARK a press that an input method or dead key took. True when something took it.
        private static bool Press(UIElement target, Key key, string mark = null, bool repeat = false)
        {
            foreach (KeyEventArgs args in new[] { Keyboard.PreviewKeyDownEvent, Keyboard.KeyDownEvent }
                .Select(routed => new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target), 0, key)
                {
                    RoutedEvent = routed,
                }))
            {
                if (repeat)
                {
                    Internal(args, "SetRepeat", true);
                }

                if (mark != null)
                {
                    Internal(args, mark);
                }

                target.RaiseEvent(args);
                if (args.Handled)
                {
                    WpfTestHost.Pump();
                    return true;
                }
            }

            WpfTestHost.Pump();
            return false;
        }

        private static void Internal(KeyEventArgs args, string name, params object[] arguments)
        {
            MethodInfo method = typeof(KeyEventArgs).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(method);
            method.Invoke(args, arguments);
        }

        private static ReissueRequest Request(MenuItem item) => Assert.IsType<ReissueRequest>(item.CommandParameter);

        private static IEnumerable<MenuItem> Flatten(ItemsControl menu)
        {
            foreach (MenuItem item in menu.Items.OfType<MenuItem>())
            {
                yield return item;
                foreach (MenuItem child in Flatten(item))
                {
                    yield return child;
                }
            }
        }

        private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
        {
            for (int index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, index);
                yield return child;
                foreach (DependencyObject descendant in Descendants(child))
                {
                    yield return descendant;
                }
            }
        }

        private static Rect BoundsIn(FrameworkElement element, Visual ancestor) =>
            element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));

        private static Action<Action> UiThread()
        {
            Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
            return action => dispatcher.Invoke(action);
        }

        private static ProxyConnectionModel Capture(long number, int port, string path, string method = "GET") =>
            new(number, "200", DateTime.UtcNow, TimeSpan.Zero, "http", $"127.0.0.1:{port}", method, path,
                $"{method} {path} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\n", [], "HTTP/1.1 200 OK\r\n", [], "127.0.0.1");

        private static string Words(string key, params object[] args) =>
            args.Length == 0 ? Localization.GetLocalizedString(key) : Localization.GetLocalizedString(key, args);

        private static async Task WaitUntilAsync(Func<bool> condition)
        {
            var clock = Stopwatch.StartNew();
            while (!condition())
            {
                Assert.True(clock.Elapsed < Patience, "The condition did not hold in time.");
                await Task.Delay(10);
            }
        }

        // As WaitUntilAsync, for a test that runs on the dispatcher without awaiting: menus open over a few layout passes.
        private static void PumpUntil(Func<bool> condition)
        {
            var clock = Stopwatch.StartNew();
            while (!condition())
            {
                Assert.True(clock.Elapsed < Patience, "The condition did not hold in time.");
                WpfTestHost.Pump();
            }
        }

        private static async Task RemoveAllAsync(CaptureAppModel model)
        {
            foreach (ICaptureDeviceContext context in model.CaptureDeviceContexts.ToList())
            {
                await model.RemoveDeviceContextAsync(context);
            }
        }

        // Listed under Reissue through capture, counting each request for routes or acquisition.
        private sealed class CountingRoutes : IManagedReplayRouteProvider
        {
            private readonly ManagedReplayRouteChoice _available = new(
                Guid.NewGuid(), Guid.NewGuid(), "Local test", "http://127.0.0.1:8080", ManagedReplayRouteAvailability.Available);

            internal int Asked { get; private set; }

            public IReadOnlyList<ManagedReplayRouteChoice> GetRoutes()
            {
                Asked++;
                return new[] { _available };
            }

            public ManagedReplayRouteAcquisition TryAcquire(ManagedReplayRouteSelection selection)
            {
                Asked++;
                return null;
            }
        }
    }
}
