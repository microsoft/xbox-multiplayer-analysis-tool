// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using NetworkTraceCaptureControls;
using XMAT.Models;
using XMAT.NetworkTrace;
using XMAT.NetworkTrace.Models;
using XMAT.SharedInterfaces;

namespace XMAT.Tests
{
    [Collection(CaptureUiApplicationCollection.Name)]
    public class NetworkTraceCaptureControllerTests(CaptureUiApplicationFixture application)
    {
        private const string NetBiosPacket = """
            {"event":{"processId":4,"threadId":308,"timestamp":"2026-01-01T12:00:00Z"},
             "packet":{"mediaType":"ethernet","flags":["start","end","receive"],
             "data":"////////xJ3tqEMCCABFAABOT/wAAIARZlDAqAEDwKgB/wCJAIkAOvm7/+ABEAABAAAAAAAAIEVKRUlGRUVQRUtFRUVPRUtGQkNBQ0FDQUNBQ0FDQUFBAAAgAAE="}}
            """;

        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        [Theory]
        [InlineData("start")]
        [InlineData("stop")]
        [InlineData("download")]
        public void FailedTransition_BlocksCloseAndResumesAtFailedPhase(string phase)
        {
            application.Run(window =>
            {
                using var database = CaptureInvestigationTestData.NetworkDatabase();
                var model = new CaptureAppModel { ActiveDatabase = database };
                var factory = new FakeTraceEngineFactory();
                var engine = new FakeTraceEngine();
                factory.Engines.Enqueue(engine);
                var target = CreateTarget(model, factory);
                using var controller = target.Controller;
                var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var expected = new IOException("Trace operation failed.");
                switch (phase)
                {
                    case "start":
                        engine.Start = () => pending.Task;
                        break;
                    case "stop":
                        engine.Stop = () => pending.Task;
                        break;
                    case "download":
                        engine.Download = _ => pending.Task;
                        break;
                }

                var starting = phase == "start";
                if (!starting)
                    Assert.True(Complete(model.CaptureOperations.SetRunningAsync(target, true)).Succeeded);
                var operation = model.CaptureOperations.SetRunningAsync(target, starting);
                WaitFor(() => phase switch
                {
                    "start" => engine.StartCount == 1,
                    "stop" => engine.StopCount == 1,
                    _ => engine.DownloadCount == 1
                });
                Assert.False(operation.IsCompleted);
                Assert.True(controller.IsTransitioning);
                Assert.True(controller.IsRunning);
                Assert.False(Complete(controller.CanCloseAsync()));
                Assert.Equal(phase == "download" ? 1 : 0, engine.Subscribers);

                pending.SetException(expected);
                Assert.Same(expected, Assert.Throws<IOException>(() => Complete(operation)));
                Assert.False(controller.IsTransitioning);
                Assert.True(controller.IsCapturing);
                Assert.True(controller.IsRunning);
                Assert.Equal(DeviceStatusEnum.RecoveryRequired, controller.DeviceStatus);
                Assert.Equal(phase == "download" ? CaptureTraceRecoveryPhase.Download : CaptureTraceRecoveryPhase.Stop,
                    controller.RecoveryPhase);
                Assert.Equal(phase != "download", controller.MayBeTracing);
                Assert.False(Complete(controller.CanCloseAsync()));
                Assert.Equal(CaptureOperationFailure.RecoveryRequired,
                    Complete(model.CaptureOperations.SetRunningAsync(target, true)).Failure);
                Assert.Equal(0, engine.Subscribers);

                engine.Stop = () => Task.CompletedTask;
                engine.Download = _ => Task.CompletedTask;
                Assert.True(Complete(model.CaptureOperations.SetRunningAsync(target, false)).Succeeded);
                Assert.Equal(1, factory.ConnectCount);
                Assert.Equal(1, factory.DisconnectCount);
                Assert.Equal(1, engine.StartCount);
                Assert.Equal(phase == "stop" ? 2 : 1, engine.StopCount);
                Assert.Equal(phase == "download" ? 2 : 1, engine.DownloadCount);
                Assert.Equal(0, engine.Subscribers);
                Assert.False(controller.IsRunning);
                Assert.False(controller.RecoveryRequired);
                Assert.True(Complete(controller.CanCloseAsync()));
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ConsoleDisconnect_BlocksCloseUntilCleanupCompletes(bool disconnectFails)
        {
            application.Run(window =>
            {
                using var database = CaptureInvestigationTestData.NetworkDatabase();
                var model = new CaptureAppModel { ActiveDatabase = database };
                var factory = new FakeTraceEngineFactory();
                var engine = new FakeTraceEngine();
                var nextEngine = new FakeTraceEngine();
                factory.Engines.Enqueue(engine);
                factory.Engines.Enqueue(nextEngine);
                var target = CreateTarget(model, factory, DeviceType.XboxConsole);
                using var controller = target.Controller;
                var errors = new List<Exception>();
                var view = new NetworkTraceCaptureView(model, errors.Add) { DataContext = target };
                WpfTestHost.Show(window, view);
                Assert.True(Complete(model.CaptureOperations.SetRunningAsync(target, true)).Succeeded);

                var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                factory.BeforeDisconnect = () => pending.Task;
                var operation = model.CaptureOperations.SetRunningAsync(target, false);
                WaitFor(() => factory.DisconnectCount == 1);
                Assert.False(operation.IsCompleted);
                Assert.Equal(DeviceStatusEnum.Disconnecting, controller.DeviceStatus);
                Assert.True(controller.IsRunning);
                Assert.False(controller.MayBeTracing);
                Assert.False(Complete(controller.CanCloseAsync()));
                Assert.False(NetworkTraceCommands.StartStopCapture.CanExecute(null, view));
                Assert.Equal(CaptureOperationFailure.CaptureBusy,
                    Complete(model.CaptureOperations.SetRunningAsync(target, true)).Failure);
                Assert.Equal(CaptureOperationFailure.CaptureBusy,
                    Complete(model.CaptureOperations.SetRunningAsync(target, false)).Failure);
                Assert.Equal(0, engine.Subscribers);

                factory.BeforeDisconnect = () => Task.CompletedTask;
                if (disconnectFails)
                {
                    var expected = new IOException("Disconnect failed.");
                    pending.SetException(expected);
                    Assert.Same(expected, Assert.Throws<IOException>(() => Complete(operation)));
                    Assert.Equal(CaptureTraceRecoveryPhase.Disconnect, controller.RecoveryPhase);
                    Assert.False(Complete(controller.CanCloseAsync()));
                    Assert.True(NetworkTraceCommands.StartStopCapture.CanExecute(null, view));
                    ExecuteCaptureCommand(view);
                    WaitFor(() => !controller.IsTransitioning &&
                        (controller.DeviceStatus == DeviceStatusEnum.Idle || errors.Count > 0));
                }
                else
                {
                    pending.SetResult();
                    Assert.True(Complete(operation).Succeeded);
                }

                Assert.Empty(errors);
                Assert.Equal(1, engine.StopCount);
                Assert.Equal(1, engine.DownloadCount);
                Assert.Equal(disconnectFails ? 2 : 1, factory.DisconnectCount);
                Assert.True(Complete(controller.CanCloseAsync()));
                Assert.True(NetworkTraceCommands.StartStopCapture.CanExecute(null, view));
                Assert.True(Complete(model.CaptureOperations.SetRunningAsync(target, true)).Succeeded);
                Assert.True(Complete(model.CaptureOperations.SetRunningAsync(target, false)).Succeeded);
                Assert.Equal(2, factory.ConnectCount);
                Assert.Equal(1, nextEngine.StartCount);
                Assert.Equal(0, nextEngine.Subscribers);
            });
        }

        // In the new look, a quiet divider separates the packets from their data, as it separates the traffic from the
        // inspector in a web proxy capture.
        [Fact]
        public void PacketSplitter_DrawsTheNewLooksColumnDivider()
        {
            application.Run(window =>
            {
                System.Windows.ResourceDictionary look = ThemeManager.CreateLook(newLook: true);
                ThemeManager.LoadTheme(look, "Light", newLook: true, highContrast: false);
                window.Resources = look;
                using var database = CaptureInvestigationTestData.NetworkDatabase();
                var model = new CaptureAppModel { ActiveDatabase = database };
                var target = CreateTarget(model, new FakeTraceEngineFactory());
                using var controller = target.Controller;
                var view = new NetworkTraceCaptureView(model) { DataContext = target };
                WpfTestHost.Show(window, view);

                var splitter = (GridSplitter)view.FindName("PacketSplitter");
                var line = Assert.IsType<Border>(splitter.Template.FindName("RestLine", splitter));
                Assert.Equal(((System.Windows.Media.SolidColorBrush)look["ColumnDividerBrush"]).Color,
                    Assert.IsType<System.Windows.Media.SolidColorBrush>(line.Background).Color);
                Assert.True(line.ActualHeight > 0, "The divider has no height.");
            });
        }

        // In the new look, as in the original, the packet table builds rows only for the packets in view, so a long
        // trace shows as soon as it's read instead of freezing the window.
        [Fact]
        public void PacketTable_BuildsRowsOnlyForThePacketsInView_InTheNewLook()
        {
            application.Run(window =>
            {
                using var database = CaptureInvestigationTestData.NetworkDatabase();
                var model = new CaptureAppModel { ActiveDatabase = database };
                System.Windows.ResourceDictionary look = ThemeManager.CreateLook(newLook: true);
                ThemeManager.LoadTheme(look, "Light", newLook: true, highContrast: false);
                window.Resources = look;
                window.Height = 400;
                var target = CreatePacketTarget(model, Enumerable.Repeat(NetBiosPacket, 200));
                using var controller = target.Controller;
                var view = new NetworkTraceCaptureView(model) { DataContext = target };
                WpfTestHost.Show(window, view);

                Assert.True(Complete(model.CaptureOperations.SetRunningAsync(target, true)).Succeeded);
                Assert.True(Complete(model.CaptureOperations.SetRunningAsync(target, false)).Succeeded);
                WpfTestHost.Pump();

                var grid = (DataGrid)view.FindName("PacketList");
                Assert.Equal(200, grid.Items.Count);
                int rows = Rows(grid);
                Assert.True(rows < 50, $"The table built {rows} rows for 200 packets.");
            });
        }

        // In the new look, the flag columns are wide enough for their names, and Packet Data, beside the packets at the
        // default window size, for a row of 16 bytes in hex, which it writes 16 to a line.
        [Fact]
        public void FlagNames_AndWholeHexRows_Show_InTheNewLook()
        {
            application.Run(window =>
            {
                using var database = CaptureInvestigationTestData.NetworkDatabase();
                var model = new CaptureAppModel { ActiveDatabase = database };
                System.Windows.ResourceDictionary look = ThemeManager.CreateLook(newLook: true);
                ThemeManager.LoadTheme(look, "Light", newLook: true, highContrast: false);
                window.Resources = look;
                window.Width = 1340;
                window.Height = 860;
                var target = CreatePacketTarget(model, new[] { NetBiosPacket });
                using var controller = target.Controller;
                var view = new NetworkTraceCaptureView(model) { DataContext = target };
                WpfTestHost.Show(window, view);
                Assert.True(Complete(model.CaptureOperations.SetRunningAsync(target, true)).Succeeded);
                Assert.True(Complete(model.CaptureOperations.SetRunningAsync(target, false)).Succeeded);
                WpfTestHost.Pump();
                var grid = (DataGrid)view.FindName("PacketList");
                grid.SelectedIndex = 0;
                WpfTestHost.Pump();

                DataGridColumnHeader[] headers = Descendants(grid).OfType<DataGridColumnHeader>().ToArray();
                foreach (DataGridColumn flag in grid.Columns.Skip(2).Take(5))
                {
                    DataGridColumnHeader header = headers.Single(header => header.Column == flag);
                    var name = new TextBlock { Text = (string)flag.Header, FontSize = header.FontSize, FontFamily = header.FontFamily };
                    name.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
                    ContentPresenter shown = Descendants(header).OfType<ContentPresenter>().First();
                    Assert.True(shown.ActualWidth >= name.DesiredSize.Width, $"The {flag.Header} column cuts off its name.");
                }

                var data = (TextBox)view.FindName("PayloadRawText");
                Assert.Equal(16, data.GetLineText(0).Trim().Split(' ').Length);
            });
        }

        // A drag of the splitter gives the packets or Packet Data a width of their own. Turning the new look on or off
        // after a drag gives both the look's widths again, so in either look one of them takes the rest of the width:
        // the packets in the new look, Packet Data in the original look.
        [Fact]
        public void SwitchingLooks_AfterADragOfTheSplitter_LeavesAColumnThatTakesTheRest()
        {
            application.Run(window =>
            {
                bool newLook = LookState.Current.IsNewLook;
                try
                {
                    LookState.Current.IsNewLook = true;
                    window.Width = 1340;
                    window.Height = 860;
                    using var database = CaptureInvestigationTestData.NetworkDatabase();
                    var model = new CaptureAppModel { ActiveDatabase = database };
                    var target = CreateTarget(model, new FakeTraceEngineFactory());
                    using var controller = target.Controller;
                    var view = new NetworkTraceCaptureView(model) { DataContext = target };
                    WpfTestHost.Show(window, view);
                    var splitter = (GridSplitter)view.FindName("PacketSplitter");
                    ColumnDefinitionCollection columns = ((Grid)splitter.Parent).ColumnDefinitions;

                    Drag(splitter, -60);
                    Assert.Equal(444, columns[2].Width.Value, 1);
                    LookState.Current.IsNewLook = false;
                    WpfTestHost.Pump();
                    Assert.True(columns[0].Width.IsAuto, "The packets don't take their columns' width in the original look.");
                    Assert.True(columns[2].Width.IsStar, "Packet Data doesn't take the rest in the original look.");

                    Drag(splitter, 60);
                    Assert.True(columns[0].Width.IsAbsolute, "The drag didn't give the packets a width of their own.");
                    LookState.Current.IsNewLook = true;
                    WpfTestHost.Pump();
                    Assert.True(columns[0].Width.IsStar, "The packets don't take the rest in the new look.");
                    Assert.Equal(new System.Windows.GridLength(384), columns[2].Width);
                }
                finally
                {
                    LookState.Current.IsNewLook = newLook;
                }
            });
        }

        // At the narrowest capture tab (600 px) the original toolbar sizes to its actions, so More actions is hidden.
        [Fact]
        public void OriginalLookToolbar_ShowsEveryAction_AtTheNarrowestCaptureTab()
        {
            application.Run(window =>
            {
                bool newLook = LookState.Current.IsNewLook;
                try
                {
                    LookState.Current.IsNewLook = false;
                    System.Windows.ResourceDictionary look = ThemeManager.CreateLook(newLook: false);
                    ThemeManager.LoadTheme(look, "Light", newLook: false, highContrast: false);
                    window.Resources = look;
                    window.Width = 600;
                    window.Height = 720;
                    using var database = CaptureInvestigationTestData.NetworkDatabase();
                    var model = new CaptureAppModel { ActiveDatabase = database };
                    var target = CreateTarget(model, new FakeTraceEngineFactory());
                    using var controller = target.Controller;
                    var view = new NetworkTraceCaptureView(model) { DataContext = target };
                    WpfTestHost.Show(window, view);
                    var toolbar = ((Grid)view.Content).Children.OfType<ToolBar>().Single();
                    var more = Assert.IsType<ToggleButton>(toolbar.Template.FindName("OverflowButton", toolbar));

                    Assert.False(toolbar.HasOverflowItems, "An action moved to the menu.");
                    Assert.False(more.IsVisible, "More actions shows.");
                    foreach (System.Windows.FrameworkElement action in new System.Windows.FrameworkElement[]
                        { view.StartStopButton, view.AnalyzeCaptureButton, view.ClearCapturesButton })
                    {
                        System.Windows.Rect shown = action.TransformToAncestor(view)
                            .TransformBounds(new System.Windows.Rect(action.RenderSize));
                        Assert.True(action.IsVisible && shown.Left >= 0 && shown.Right <= view.ActualWidth,
                            $"{action.Name} spans {shown.Left:F1} to {shown.Right:F1} of {view.ActualWidth:F1} pixels.");
                    }
                }
                finally
                {
                    LookState.Current.IsNewLook = newLook;
                }
            });
        }

        [Fact]
        public void NewLookToolbar_KeepsActiveIndicatorsOutsideOverflow()
        {
            application.Run(window =>
            {
                bool newLook = LookState.Current.IsNewLook;
                try
                {
                    LookState.Current.IsNewLook = true;
                    System.Windows.ResourceDictionary look = ThemeManager.CreateLook(newLook: true);
                    ThemeManager.LoadTheme(look, "Light", newLook: true, highContrast: false);
                    window.Resources = look;
                    window.Width = 1200;
                    window.Height = 720;
                    using var database = CaptureInvestigationTestData.NetworkDatabase();
                    var model = new CaptureAppModel
                    {
                        ActiveDatabase = database,
                    };
                    var factory = new FakeTraceEngineFactory();
                    var engine = new FakeTraceEngine
                    {
                        Start = () => Task.FromException(new IOException("uncertain start")),
                    };
                    factory.Engines.Enqueue(engine);
                    var target = CreateTarget(model, factory);
                    using var controller = target.Controller;
                    Assert.Throws<IOException>(() => Complete(model.CaptureOperations.SetRunningAsync(target, true)));
                    Assert.True(controller.IsRunning);
                    Assert.True(controller.RecoveryRequired);
                    var view = new NetworkTraceCaptureView(model)
                    {
                        DataContext = target,
                    };
                    WpfTestHost.Show(window, view);
                    var toolbar = ((Grid)view.Content).Children.OfType<ToolBar>().Single();
                    var capturing = (RecordingIndicator)view.FindName("CapturingIndicator");
                    var recovery = (TextBlock)view.FindName("RecoveryStatusText");
                    var more = Assert.IsType<ToggleButton>(toolbar.Template.FindName("OverflowButton", toolbar));
                    for (double width = window.Width;
                        !ToolBar.GetIsOverflowItem(view.StartStopButton) && width > 400;
                        width -= 20)
                    {
                        window.Width = width - 20;
                        WpfTestHost.Pump();
                    }

                    Assert.True(toolbar.HasOverflowItems);
                    Assert.True(ToolBar.GetIsOverflowItem(view.StartStopButton));
                    Assert.True(capturing.IsActive);
                    Assert.False(string.IsNullOrEmpty(recovery.Text));
                    foreach (System.Windows.FrameworkElement indicator in
                        new System.Windows.FrameworkElement[]
                        {
                            capturing,
                            recovery,
                        })
                    {
                        Assert.True(indicator.IsVisible);
                        Assert.False(ToolBar.GetIsOverflowItem(indicator));
                        System.Windows.Rect bounds =
                            indicator.TransformToAncestor(toolbar).TransformBounds(
                                    new System.Windows.Rect(indicator.RenderSize));
                        Assert.True(
                            bounds.Width > 1 && bounds.Left >= 0 && bounds.Right <= toolbar.ActualWidth + 1,
                            $"{indicator.Name} spans {bounds.Left:F1} to {bounds.Right:F1} of {toolbar.ActualWidth:F1} pixels.");
                    }
                    Assert.True(ToolBar.GetIsOverflowItem(view.AcknowledgeRecoveryButton));
                    Assert.True(view.AcknowledgeRecoveryButton.IsEnabled);
                    Assert.True(more.IsVisible);
                    System.Windows.Rect moreBounds =
                        more.TransformToAncestor(toolbar).TransformBounds(new System.Windows.Rect(more.RenderSize));
                    Assert.True(moreBounds.Left >= 0 && moreBounds.Right <= toolbar.ActualWidth + 1);

                    toolbar.IsOverflowOpen = true;
                    WpfTestHost.Pump();
                    Assert.True(view.StartStopButton.IsVisible);
                    System.Windows.Automation.Peers.AutomationPeer startPeer =
                        System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(
                            view.StartStopButton);
                    Assert.NotNull(startPeer);
                    Assert.IsAssignableFrom<System.Windows.Automation.Provider.IInvokeProvider>(
                        startPeer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke));
                    Button[] overflowed =
                        toolbar.Items.OfType<Button>().Where(
                                action =>
                                    ToolBar.GetIsOverflowItem(action) &&
                                    action.Visibility == System.Windows.Visibility.Visible)
                            .ToArray();
                    Assert.NotEmpty(overflowed);
                    Assert.Contains(view.AcknowledgeRecoveryButton, overflowed);
                    Assert.All(overflowed, action =>
                    {
                        Assert.True(action.IsVisible);
                        System.Windows.Automation.Peers.AutomationPeer peer =
                            System.Windows.Automation.Peers.UIElementAutomationPeer.CreatePeerForElement(action);
                        Assert.NotNull(peer);
                        Assert.IsAssignableFrom<System.Windows.Automation.Provider.IInvokeProvider>(
                            peer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke));
                    });
                }
                finally
                {
                    LookState.Current.IsNewLook = newLook;
                }
            });
        }

        // The packet table summarizes the columns whose values repeat, protocols by name, and choosing a PID, TID,
        // protocol or address sets that filter to the value alone, as in a web proxy capture's traffic table.
        [Fact]
        public void ColumnSummaries_CoverRepeatedValues_AndChoosingOneFiltersThePackets()
        {
            application.Run(window =>
            {
                using var database = CaptureInvestigationTestData.NetworkDatabase();
                var model = new CaptureAppModel { ActiveDatabase = database };
                var target = CreatePacketTarget(model, new[]
                {
                    NetBiosPacket, NetBiosPacket,
                    NetBiosPacket.Replace("\"processId\":4", "\"processId\":7", StringComparison.Ordinal)
                });
                using var controller = target.Controller;
                var view = new NetworkTraceCaptureView(model) { DataContext = target };
                WpfTestHost.Show(window, view);
                Assert.True(Complete(model.CaptureOperations.SetRunningAsync(target, true)).Succeeded);
                Assert.True(Complete(model.CaptureOperations.SetRunningAsync(target, false)).Succeeded);
                WpfTestHost.Pump();

                var grid = (DataGrid)view.FindName("PacketList");
                Assert.Equal(
                    new[] { "PROTO", "SRC IP", "DEST IP", "SRC MAC", "DEST MAC", "TYPE", "PID", "TID" },
                    grid.Columns.Where(column => ColumnSummary.Describe(grid, column) != null).Select(column => (string)column.Header));
                ColumnSummaryColumn protocol = ColumnSummary.Describe(grid, grid.Columns[1]);
                Assert.Equal("UDP", protocol.ValueOf(grid.Items[0]));
                Assert.Equal("3 packets", protocol.RowCountText(3));
                Assert.Equal("Process ID", ColumnSummary.Title(grid.Columns[13]));

                ColumnSummaryColumn processId = ColumnSummary.Describe(grid, grid.Columns[13]);
                var seven = grid.Items.Cast<NetworkTracePacketDataModel>().Single(packet => packet.ProcessId == 7);
                var entry = new ColumnSummaryValue("7", 1, seven);
                Assert.True(processId.CanSelect(entry));
                processId.Select(entry);
                WpfTestHost.Pump();

                Assert.True(((CheckBoxFilters)view.FindName("PidFilters")).IsFilterEnabled);
                Assert.Equal(new[] { "7" }, controller.PidFilterList.Where(item => item.IsChecked).Select(item => item.Text));
                Assert.Equal(new[] { seven }, grid.Items.Cast<NetworkTracePacketDataModel>());
            });
        }

        private static int Rows(System.Windows.DependencyObject parent)
        {
            int rows = 0;
            for (int child = 0; child < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); child++)
            {
                System.Windows.DependencyObject element = System.Windows.Media.VisualTreeHelper.GetChild(parent, child);
                rows += (element is DataGridRow ? 1 : 0) + Rows(element);
            }

            return rows;
        }

        private static IEnumerable<System.Windows.DependencyObject> Descendants(System.Windows.DependencyObject parent)
        {
            for (int child = 0; child < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); child++)
            {
                System.Windows.DependencyObject element = System.Windows.Media.VisualTreeHelper.GetChild(parent, child);
                yield return element;
                foreach (System.Windows.DependencyObject descendant in Descendants(element))
                {
                    yield return descendant;
                }
            }
        }

        // The events a GridSplitter's thumb raises for a mouse drag of HORIZONTAL pixels.
        private static void Drag(GridSplitter splitter, double horizontal)
        {
            splitter.RaiseEvent(new DragStartedEventArgs(0, 0));
            splitter.RaiseEvent(new DragDeltaEventArgs(horizontal, 0));
            splitter.RaiseEvent(new DragCompletedEventArgs(horizontal, 0, false));
            WpfTestHost.Pump();
        }

        [Fact]
        public void DeviceStatusChange_RefreshesCaptureCommandAvailability()
        {
            application.Run(window =>
            {
                using var database = CaptureInvestigationTestData.NetworkDatabase();
                var model = new CaptureAppModel { ActiveDatabase = database };
                var target = CreateTarget(model, new FakeTraceEngineFactory());
                using var controller = target.Controller;
                var view = new NetworkTraceCaptureView(model) { DataContext = target };
                WpfTestHost.Show(window, view);
                var toolbar = ((Grid)view.Content).Children.OfType<ToolBar>().Single();
                var button = toolbar.Items.OfType<ToggleButton>().Single();
                Assert.True(button.IsEnabled);

                controller.DeviceStatus = DeviceStatusEnum.Disconnecting;
                WpfTestHost.Pump();
                Assert.False(button.IsEnabled);

                controller.DeviceStatus = DeviceStatusEnum.Idle;
                WpfTestHost.Pump();
                Assert.True(button.IsEnabled);
            });
        }

        [Fact]
        public void PartialDownload_UpdatesPacketsAndFiltersOnlyAfterRecoveryCommandSucceeds()
        {
            application.Run(window =>
            {
                using var database = CaptureInvestigationTestData.NetworkDatabase();
                var model = new CaptureAppModel { ActiveDatabase = database };
                var factory = new FakeTraceEngineFactory();
                var engine = new FakeTraceEngine();
                factory.Engines.Enqueue(engine);
                var target = CreateTarget(model, factory);
                using var controller = target.Controller;
                var table = database.TableByName(NetworkTraceCaptureMethod.TableName);
                var expected = new IOException("Download incomplete.");
                engine.Download = source =>
                {
                    source.Emit(NetworkTraceTestData.Event(1));
                    return Task.FromException(expected);
                };
                var errors = new List<Exception>();
                var view = new NetworkTraceCaptureView(model, errors.Add) { DataContext = target };
                WpfTestHost.Show(window, view);
                var grid = (DataGrid)view.FindName("PacketList");

                ExecuteCaptureCommand(view);
                WaitFor(() => !controller.IsTransitioning &&
                    (controller.DeviceStatus == DeviceStatusEnum.Tracing || errors.Count > 0));
                Assert.Empty(errors);
                ExecuteCaptureCommand(view);
                WaitFor(() => errors.Count > 0);

                Assert.Same(expected, Assert.Single(errors));
                Assert.Equal(CaptureTraceRecoveryPhase.Download, controller.RecoveryPhase);
                Assert.False(controller.MayBeTracing);
                Assert.Empty(table.Dataset.DataRecords);
                Assert.Empty(controller.NetworkTracePackets);
                Assert.Empty(grid.Items);
                Assert.Empty(controller.PidFilterList);
                Assert.Empty(controller.TidFilterList);
                Assert.Equal(0, engine.Subscribers);

                engine.Download = source =>
                {
                    source.Emit(NetworkTraceTestData.Event(2));
                    return Task.CompletedTask;
                };
                ExecuteCaptureCommand(view);
                WaitFor(() => !controller.IsTransitioning && controller.DeviceStatus == DeviceStatusEnum.Idle);

                Assert.Single(errors);
                Assert.Single(table.Dataset.DataRecords);
                var packet = Assert.Single(controller.NetworkTracePackets);
                Assert.Equal(2, packet.Timestamp.Second);
                Assert.Same(packet, Assert.Single(view.NetworkTracePackets));
                Assert.Same(grid.Items, controller.FilteredItems);
                Assert.Same(packet, Assert.Single(controller.FilteredItems.Cast<object>()));
                Assert.Equal("1", Assert.Single(controller.PidFilterList).Text);
                Assert.Equal("2", Assert.Single(controller.TidFilterList).Text);
                Assert.True(controller.HaveTraces);
                Assert.False(controller.IsRunning);
                Assert.False(controller.RecoveryRequired);
                Assert.Equal(1, engine.StopCount);
                Assert.Equal(2, engine.DownloadCount);
                Assert.Equal(0, engine.Subscribers);
            });
        }

        private static TraceCaptureContext CreatePacketTarget(CaptureAppModel model, IEnumerable<string> packets)
        {
            var factory = new FakeTraceEngineFactory();
            factory.Engines.Enqueue(new FakeTraceEngine
            {
                Download = source =>
                {
                    foreach (string packet in packets)
                        source.Emit(packet);
                    return Task.CompletedTask;
                }
            });
            return CreateTarget(model, factory);
        }

        private static TraceCaptureContext CreateTarget(
            CaptureAppModel model, FakeTraceEngineFactory factory, DeviceType deviceType = DeviceType.LocalPC)
        {
            var target = new TraceCaptureContext(factory, deviceType: deviceType);
            target.Controller.Initialize(model.ActiveDatabase.TableByName(NetworkTraceCaptureMethod.TableName));
            model.CaptureDeviceContexts.Add(target);
            return target;
        }

        private static void ExecuteCaptureCommand(NetworkTraceCaptureView view)
        {
            Assert.True(NetworkTraceCommands.StartStopCapture.CanExecute(null, view));
            NetworkTraceCommands.StartStopCapture.Execute(null, view);
        }

        private static T Complete<T>(Task<T> task) => WpfTestHost.Complete(task, Timeout);

        private static void WaitFor(Func<bool> condition)
        {
            var clock = Stopwatch.StartNew();
            while (!condition() && clock.Elapsed < Timeout)
                WpfTestHost.Pump();
            Assert.True(condition(), "The trace transition did not reach the expected state.");
        }
    }
}
