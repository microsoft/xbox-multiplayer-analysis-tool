// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using XMAT.DataAbstractionLayer;
using XMAT.Operations;
using XMAT.Operations.Captures;
using XMAT.Operations.Matching;
using XMAT.SharedInterfaces;
using XMAT.Tests.Cli;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;

namespace XMAT.Tests.Proxy
{
    // The Breakpoints tab's setup, committed only by Apply, and synthetic runs: a manually clocked queue the test fills.
    [Collection(CaptureUiApplicationCollection.Name)]
    public sealed partial class BreakpointsUiTests(CaptureUiApplicationFixture application)
    {
        private const string Url = "http://127.0.0.1:8000/lobby/join";
        private const string Endpoint = "127.0.0.1:8888";
        private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

        // Apply refuses a URL that cannot pause and commits nothing; the draft stays, selected in the URL box.
        [Theory]
        [InlineData("", "BREAKPOINTS_URL_REQUIRED")]
        [InlineData("   ", "BREAKPOINTS_URL_REQUIRED")]
        [InlineData("http://10.0.0.1:8000/lobby/join", "BREAKPOINTS_URL_INVALID")]
        [InlineData("http://localhost:8000/lobby/join", "BREAKPOINTS_URL_INVALID")]
        [InlineData("http://127.0.0.1:8000/lobby/join?seat=2", "BREAKPOINTS_URL_INVALID")]
        [InlineData("http://user:pass@127.0.0.1:8000/lobby/join", "BREAKPOINTS_URL_INVALID")]
        [InlineData("http://127.0.0.1:8000/lobby/join#seat", "BREAKPOINTS_URL_INVALID")]
        [InlineData("ftp://127.0.0.1/lobby/join", "BREAKPOINTS_URL_INVALID")]
        [InlineData("not a url", "BREAKPOINTS_URL_INVALID")]
        public void Apply_RefusesAUrlThatCannotPauseAndKeepsTheDraft(string url, string refusal)
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                Func<int> committed = Count(capture, WebServiceDeviceCaptureController.BreakpointConfigurationChanged);
                view.PauseBox.IsChecked = true;
                view.UrlBox.Text = url;
                Assert.True(view.ApplyButton.Focus());

                Click(view.ApplyButton);

                Assert.True(view.UrlBox.IsKeyboardFocused, $"Keyboard focus is on {Keyboard.FocusedElement}.");
                Assert.Equal((0, url.Length), (view.UrlBox.SelectionStart, view.UrlBox.SelectionLength));
                Assert.Equal(Text(refusal), view.NoticeText.Text);
                Assert.Equal(BreakpointConfiguration.None, capture.Breakpoints.Configuration);
                Assert.Equal(0, committed());
                Assert.Equal((true, url), (view.Presenter.DraftPause, view.Presenter.DraftUrl));
                Assert.Equal(url, view.UrlBox.Text);
                Assert.Equal((Visibility.Visible, Text("BREAKPOINTS_DRAFT_UNAPPLIED")),
                    (view.DraftStateText.Visibility, view.DraftStateText.Text));
                Assert.True(view.ApplyButton.IsEnabled);
            });
        }

        // One change however many edits made the draft; keyboard focus stays in the setup when Apply disables itself.
        [Fact]
        public void Apply_CommitsTheCanonicalSetupOnceAndRevertShowsItAgain()
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                BreakpointsPresenter presenter = view.Presenter;
                Func<int> committed = Count(capture, WebServiceDeviceCaptureController.BreakpointConfigurationChanged);
                view.PauseBox.IsChecked = true;
                view.StageBox.SelectedIndex = 1;
                view.StageBox.SelectedIndex = 0;
                view.UrlBox.Text = "  HTTP://127.0.0.1:80/Lobby/Join  ";
                Assert.Equal(0, committed());
                Assert.Equal((true, false), (view.LocalTestBox.IsChecked == true, view.LocalTestBox.IsEnabled));
                Assert.Equal(Visibility.Visible, view.DraftStateText.Visibility);
                Assert.True(view.ApplyButton.Focus());

                Click(view.ApplyButton);

                const string Canonical = "http://127.0.0.1/Lobby/Join";
                Assert.Equal(1, committed());
                Assert.Equal(
                    new BreakpointConfiguration(true, true, BreakpointTarget.Create(Canonical, BreakpointStage.Request, "url")),
                    capture.Breakpoints.Configuration);
                Assert.Equal((Canonical, Canonical), (presenter.DraftUrl, view.UrlBox.Text));
                Assert.Equal(Text("BREAKPOINTS_APPLIED_PAUSING"), view.NoticeText.Text);
                Assert.Equal(Text("BREAKPOINTS_COMMITTED_REQUEST", Canonical), view.CommittedText.Text);
                Assert.Equal((false, Visibility.Collapsed), (view.ApplyButton.IsEnabled, view.DraftStateText.Visibility));
                Assert.True(view.PauseBox.IsKeyboardFocused, $"Keyboard focus is on {Keyboard.FocusedElement}.");
                Assert.True(presenter.ArmsNextStart);
                Assert.Equal((BreakpointApplyOutcome.None, (string)null), presenter.Apply());
                Assert.Equal(1, committed());

                view.UrlBox.Text = "http://127.0.0.1:8000/other";
                view.StageBox.SelectedIndex = 2;
                Assert.True(view.RevertButton.Focus());

                Click(view.RevertButton);

                Assert.Equal((Canonical, 0), (presenter.DraftUrl, presenter.DraftStageIndex));
                Assert.Equal((Canonical, 0), (view.UrlBox.Text, view.StageBox.SelectedIndex));
                Assert.Equal(Text("BREAKPOINTS_REVERTED"), view.NoticeText.Text);
                Assert.False(presenter.IsDirty);
                Assert.Equal(1, committed());
                Assert.True(view.PauseBox.IsKeyboardFocused, $"Keyboard focus is on {Keyboard.FocusedElement}.");
            });
        }

        [Fact]
        public void EditRelease_MethodAndOriginChangesRequireExplicitDialogConfirmation()
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                using var run = new TestRun(
                    capture,
                    BreakpointStage.Request,
                    requestBeforeAutoResponder: true);
                Task<BreakpointWaitStatus> waiting = run.Pause(17, "POST", 8);
                BreakpointPauseRow row = Assert.Single(view.Presenter.Rows);
                var patch = new BreakpointPatch(Request: new(
                    Method: "PUT",
                    Target: "http://127.0.0.1:8001/changed"));
                view.EditDraft = selected =>
                {
                    Assert.Same(row, selected);
                    return new(patch, MethodChanged: true, OriginChanged: true);
                };
                int confirmations = 0;
                view.ConfirmEdit = request =>
                {
                    confirmations++;
                    Assert.True(request.MethodChanged);
                    Assert.True(request.OriginChanged);
                    return false;
                };
                view.PauseGrid.SelectedItem = row;

                Click(view.EditReleaseButton);

                Assert.Equal(1, confirmations);
                Assert.False(waiting.IsCompleted);
                Assert.Single(run.Operator.Snapshot().Pending);
                Assert.Equal(Text("BREAKPOINTS_EDIT_CONFIRM_REQUIRED"), view.NoticeText.Text);
                Assert.Equal(("POST", "/lobby/join"), (
                    run.LastRequest.Method,
                    run.LastRequest.Path));

                view.ConfirmEdit = request =>
                {
                    confirmations++;
                    Assert.True(request.MethodChanged);
                    Assert.True(request.OriginChanged);
                    return true;
                };

                Click(view.EditReleaseButton);

                Assert.Equal(2, confirmations);
                Assert.Equal(
                    BreakpointWaitStatus.Resumed,
                    WpfTestHost.Complete(waiting, Patience));
                Assert.Equal(("PUT", "127.0.0.1", 8001, "/changed"), (
                    run.LastRequest.Method,
                    run.LastRequest.Host,
                    run.LastRequest.Port,
                    run.LastRequest.Path));
            });
        }

        [Fact]
        public void EditRelease_ScopedIpv6TargetIsRefusedBeforeConfirmation()
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                using var run = new TestRun(
                    capture,
                    BreakpointStage.Request,
                    requestBeforeAutoResponder: true);
                Task<BreakpointWaitStatus> waiting =
                    run.Pause(18, "POST", 4);
                view.PauseGrid.SelectedItem =
                    Assert.Single(view.Presenter.Rows);
                Click(view.EditReleaseButton);
                PumpUntil(
                    () => view.EditPanel.Visibility == Visibility.Visible,
                    "The breakpoint editor did not open.");
                int confirmations = 0;
                view.ConfirmEdit = _ =>
                {
                    confirmations++;
                    return true;
                };
                var original = (
                    run.LastRequest.Method,
                    run.LastRequest.Host,
                    run.LastRequest.Port,
                    run.LastRequest.Path);
                view.EditPatchBox.Text =
                    """
                    {"version":1,"request":{
                      "target":"http://[::1%25eth0]:8000/items"
                    }}
                    """;

                Click(view.EditReleaseButton);

                Assert.Equal(0, confirmations);
                Assert.Equal(
                    Text("REPLAY_DESTINATION_SCOPED_IPV6"),
                    view.NoticeText.Text);
                Assert.False(waiting.IsCompleted);
                Assert.Single(run.Operator.Snapshot().Pending);
                Assert.Equal(
                    original,
                    (
                        run.LastRequest.Method,
                        run.LastRequest.Host,
                        run.LastRequest.Port,
                        run.LastRequest.Path));
            });
        }

        [Fact]
        public void EditRelease_ScopedPausedDestinationDoesNotOpenEditor()
        {
            Run(window =>
            {
                const string Zoned =
                    "http://[fe80::1%2512]:8000/items";
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                using var run = new TestRun(
                    capture,
                    BreakpointStage.Request,
                    requestBeforeAutoResponder: true,
                    scope: BreakpointTargetScope.AnyHttpOrigin,
                    url: Zoned);
                Task<BreakpointWaitStatus> waiting =
                    run.Pause(19, "POST", 4);
                view.PauseGrid.SelectedItem =
                    Assert.Single(view.Presenter.Rows);
                int confirmations = 0;
                view.ConfirmEdit = _ =>
                {
                    confirmations++;
                    return true;
                };

                Click(view.EditReleaseButton);
                PumpUntil(
                    () => view.NoticeText.Text ==
                        Text("BREAKPOINTS_EDIT_SCOPED_DESTINATION"),
                    "The scoped destination was not refused.");

                Assert.Equal(0, confirmations);
                Assert.Equal(
                    Visibility.Collapsed,
                    view.EditPanel.Visibility);
                Assert.False(view.ReplaceBodyButton.IsEnabled);
                Assert.False(waiting.IsCompleted);
                Assert.Single(run.Operator.Snapshot().Pending);
                Assert.True(view.ResumeButton.IsEnabled);

                Click(view.ResumeButton);

                Assert.Equal(
                    BreakpointWaitStatus.Resumed,
                    WpfTestHost.Complete(waiting, Patience));
            });
        }

        [Fact]
        public void EditRelease_StaleScopedSnapshotKeepsDecisionNotice()
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                using var run = new TestRun(
                    capture,
                    BreakpointStage.Request);
                Task<BreakpointWaitStatus> waiting =
                    run.Pause(20, "POST", 4);
                view.PauseGrid.SelectedItem =
                    Assert.Single(view.Presenter.Rows);
                var started = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var finished = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                view.EditSnapshotLoader =
                    async (request, cancellationToken) =>
                {
                    OperationResult<BreakpointPauseSnapshot> loaded =
                        await new BreakpointPauseSnapshotOperation()
                            .ExecuteAsync(
                                request,
                                OperationContext.None,
                                cancellationToken);
                    started.TrySetResult();
                    await release.Task;
                    finished.TrySetResult();
                    return OperationResult<BreakpointPauseSnapshot>
                        .Success(loaded.Value with
                        {
                            RequestDestinationScopedIpv6 = true,
                        });
                };

                Click(view.EditReleaseButton);
                PumpUntil(
                    () => started.Task.IsCompleted,
                    "The breakpoint snapshot load did not start.");
                Click(view.ResumeButton);
                release.TrySetResult();
                PumpUntil(
                    () => finished.Task.IsCompleted,
                    "The stale breakpoint snapshot did not finish.");
                WpfTestHost.Pump();

                Assert.Equal(
                    Text("BREAKPOINTS_RESUMED_REQUEST", 20),
                    view.NoticeText.Text);
                Assert.Equal(
                    Visibility.Collapsed,
                    view.EditPanel.Visibility);
                Assert.Equal(
                    BreakpointWaitStatus.Resumed,
                    WpfTestHost.Complete(waiting, Patience));
            });
        }

        [Fact]
        public void EditRelease_ScopedResponseDestinationStillOpensEditor()
        {
            Run(window =>
            {
                const string Zoned =
                    "http://[fe80::1%2512]:8000/items";
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                using var run = new TestRun(
                    capture,
                    BreakpointStage.OriginResponse,
                    requestBeforeAutoResponder: true,
                    scope: BreakpointTargetScope.AnyHttpOrigin,
                    url: Zoned);
                Task<BreakpointWaitStatus> waiting =
                    run.Pause(20, "GET", 4);
                view.PauseGrid.SelectedItem =
                    Assert.Single(view.Presenter.Rows);

                Click(view.EditReleaseButton);
                PumpUntil(
                    () => view.EditPanel.Visibility == Visibility.Visible,
                    "The response editor did not open.");

                Assert.NotEqual(
                    Text("REPLAY_DESTINATION_SCOPED_IPV6"),
                    view.NoticeText.Text);
                Assert.False(waiting.IsCompleted);

                Click(view.ResumeButton);

                Assert.Equal(
                    BreakpointWaitStatus.Resumed,
                    WpfTestHost.Complete(waiting, Patience));
            });
        }

        [Fact]
        public void EditRelease_FirstOpensAnInlinePatchWithoutDecidingThePause()
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                using var run = new TestRun(
                    capture,
                    BreakpointStage.Request,
                    requestBeforeAutoResponder: true);
                Task<BreakpointWaitStatus> waiting = run.Pause(18, "POST", 4);
                BreakpointPauseRow row = Assert.Single(view.Presenter.Rows);
                view.PauseGrid.SelectedItem = row;

                Click(view.EditReleaseButton);

                PumpUntil(
                    () => view.EditPanel.Visibility == Visibility.Visible,
                    "The breakpoint editor did not open.");
                Assert.Equal(Visibility.Visible, view.EditPanel.Visibility);
                Assert.Equal(
                    Text("BREAKPOINTS_EDIT_PATCH_NAME"),
                    AutomationProperties.GetName(view.EditPatchBox));
                Assert.Contains("\"method\": \"POST\"", view.EditPatchBox.Text, StringComparison.Ordinal);
                Assert.Contains("\"target\":", view.EditPatchBox.Text, StringComparison.Ordinal);
                Assert.False(waiting.IsCompleted);
                Assert.Single(run.Operator.Snapshot().Pending);
            });
        }

        [Fact]
        public void EditRelease_InlinePatchCommitsThroughTheSharedOperation()
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                using var run = new TestRun(
                    capture,
                    BreakpointStage.Request,
                    requestBeforeAutoResponder: true);
                Task<BreakpointWaitStatus> waiting = run.Pause(20, "POST", 4);
                view.PauseGrid.SelectedItem = Assert.Single(view.Presenter.Rows);
                view.ConfirmEdit = request =>
                {
                    Assert.True(request.MethodChanged);
                    Assert.False(request.OriginChanged);
                    return true;
                };

                Click(view.EditReleaseButton);
                PumpUntil(
                    () => view.EditPanel.Visibility == Visibility.Visible,
                    "The breakpoint editor did not open.");
                view.EditPatchBox.Text = view.EditPatchBox.Text.Replace(
                    "\"method\": \"POST\"",
                    "\"method\": \"PUT\"",
                    StringComparison.Ordinal);
                Click(view.EditReleaseButton);

                Assert.Equal(
                    BreakpointWaitStatus.Resumed,
                    WpfTestHost.Complete(waiting, Patience));
                Assert.Equal("PUT", run.LastRequest.Method);
                Assert.Empty(run.Operator.Snapshot().Pending);
            });
        }

        [Fact]
        public void EditReasonFieldIsDisabledForHttp2ClientHops()
        {
            Assert.False(BreakpointEditUiPolicy.CanEditReason(new Version(2, 0)));
            Assert.False(BreakpointEditUiPolicy.CanEditReason(new Version(3, 0)));
            Assert.True(BreakpointEditUiPolicy.CanEditReason(new Version(1, 1)));
        }

        [Fact]
        public void Http2ResponseEditorOmitsTheReasonPhraseField()
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                using var run = new TestRun(capture, BreakpointStage.OriginResponse);
                Task<BreakpointWaitStatus> waiting = run.Pause(
                    19,
                    body: 4,
                    version: "HTTP/2");
                view.PauseGrid.SelectedItem = Assert.Single(view.Presenter.Rows);

                Click(view.EditReleaseButton);

                PumpUntil(
                    () => view.EditPanel.Visibility == Visibility.Visible,
                    "The breakpoint editor did not open.");
                Assert.Equal(Visibility.Visible, view.EditPanel.Visibility);
                Assert.Contains("\"statusCode\": 200", view.EditPatchBox.Text, StringComparison.Ordinal);
                Assert.DoesNotContain("\"reason\"", view.EditPatchBox.Text, StringComparison.Ordinal);
                Assert.False(waiting.IsCompleted);
            });
        }

        [Fact]
        public void EditRelease_ExactPauseDraftOmitsMethodAndTarget()
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                using var run = new TestRun(capture, BreakpointStage.Request);
                Task<BreakpointWaitStatus> waiting = run.Pause(21, "POST", 4);
                view.PauseGrid.SelectedItem = Assert.Single(view.Presenter.Rows);

                Click(view.EditReleaseButton);
                PumpUntil(
                    () => view.EditPanel.Visibility == Visibility.Visible,
                    "The breakpoint editor did not open.");

                Assert.DoesNotContain("\"method\"", view.EditPatchBox.Text, StringComparison.Ordinal);
                Assert.DoesNotContain("\"target\"", view.EditPatchBox.Text, StringComparison.Ordinal);
                Assert.False(waiting.IsCompleted);
            });
        }

        [Fact]
        public void EditRelease_ExactPauseHeaderEditSucceeds()
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                using var run = new TestRun(capture, BreakpointStage.Request);
                Task<BreakpointWaitStatus> waiting = run.Pause(22, "POST", 4);
                view.PauseGrid.SelectedItem = Assert.Single(view.Presenter.Rows);
                view.EditDraft = _ => new(
                    new BreakpointPatch(Request: new(
                        Headers: new([], [new(
                            "X-Edited",
                            System.Collections.Immutable.ImmutableArray.Create("yes"))]))),
                    MethodChanged: false,
                    OriginChanged: false);

                Click(view.EditReleaseButton);

                Assert.Equal(
                    BreakpointWaitStatus.Resumed,
                    WpfTestHost.Complete(waiting, Patience));
                Assert.Equal(
                    "yes",
                    Assert.Single(run.LastRequest.Headers.GetHeaderValuesAsList("X-Edited")));
            });
        }

        [Fact]
        public void EditRelease_LargeBodyStaysHiddenUntilBoundedFileReplacement()
        {
            Run(window =>
            {
                using var directory = new CliTestDirectory();
                string bodyPath = Path.Join(directory.Root, "replacement.bin");
                File.WriteAllBytes(bodyPath, new byte[] { 1, 2, 3 });
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                using var run = new TestRun(capture, BreakpointStage.Request);
                Task<BreakpointWaitStatus> waiting =
                    run.Pause(23, "POST", 800 * 1024);
                view.PauseGrid.SelectedItem = Assert.Single(view.Presenter.Rows);
                view.EditBodyFilePath = () => bodyPath;

                Click(view.EditReleaseButton);
                PumpUntil(
                    () => view.EditPanel.Visibility == Visibility.Visible,
                    "The breakpoint editor did not open.");

                Assert.DoesNotContain("\"body\"", view.EditPatchBox.Text, StringComparison.Ordinal);
                Assert.Equal(Visibility.Visible, view.EditBodyNotice.Visibility);
                Click(view.ReplaceBodyButton);
                PumpUntil(
                    () => view.EditBodyNotice.Text ==
                        Text("BREAKPOINTS_EDIT_REPLACEMENT_SELECTED"),
                    "The replacement body was not admitted.");
                view.EditPatchBox.Text =
                    """
                    {"version":1,"request":{"headers":{"set":[
                      {"name":"Content-Type","values":["application/json"]}
                    ]}}}
                    """;
                Click(view.EditReleaseButton);

                Assert.Equal(
                    BreakpointWaitStatus.Resumed,
                    WpfTestHost.Complete(waiting, Patience));
                Assert.Equal(new byte[] { 1, 2, 3 }, run.LastRequest.BodyBytes);
                Assert.Equal(
                    "application/json",
                    Assert.Single(run.LastRequest.ContentHeaders
                        .GetHeaderValuesAsList("Content-Type")));
            });
        }

        [Theory]
        [InlineData(nameof(BreakpointStage.Request))]
        [InlineData(nameof(BreakpointStage.OriginResponse))]
        public void ReplaceBody_EmptyStageDraftAcceptsBodyOnlyReplacement(
            string stageName)
        {
            Run(window =>
            {
                using var directory = new CliTestDirectory();
                string path = Path.Join(directory.Root, "body-only.bin");
                byte[] replacement = new byte[] { 7, 8, 9 };
                File.WriteAllBytes(path, replacement);
                BreakpointStage stage =
                    Enum.Parse<BreakpointStage>(stageName);
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                using var run = new TestRun(capture, stage);
                Task<BreakpointWaitStatus> waiting =
                    run.Pause(24, "POST", 800 * 1024);
                view.PauseGrid.SelectedItem =
                    Assert.Single(view.Presenter.Rows);
                view.EditBodyFilePath = () => path;
                Click(view.EditReleaseButton);
                PumpUntil(
                    () => view.EditPanel.Visibility == Visibility.Visible,
                    "The breakpoint editor did not open.");
                view.EditPatchBox.Text =
                    stage == BreakpointStage.Request
                        ? """{"version":1,"request":{}}"""
                        : """{"version":1,"response":{}}""";

                Click(view.ReplaceBodyButton);
                PumpUntil(
                    () => view.EditBodyNotice.Text ==
                        Text("BREAKPOINTS_EDIT_REPLACEMENT_SELECTED"),
                    "The replacement body was not admitted.");
                Click(view.EditReleaseButton);

                Assert.Equal(
                    BreakpointWaitStatus.Resumed,
                    WpfTestHost.Complete(waiting, Patience));
                Assert.Equal(
                    replacement,
                    stage == BreakpointStage.Request
                        ? run.LastRequest.BodyBytes
                        : run.LastResponse.BodyBytes);
            });
        }

        [Theory]
        [InlineData("{")]
        [InlineData(
            """{"version":1,"request":{"headers":{},"headers":{}}}""")]
        public void ReplaceBody_InvalidPatchIsRefusedBeforeFileSelection(
            string json)
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                using var run = new TestRun(
                    capture,
                    BreakpointStage.Request);
                _ = run.Pause(24, "POST", 4);
                view.PauseGrid.SelectedItem =
                    Assert.Single(view.Presenter.Rows);
                Click(view.EditReleaseButton);
                PumpUntil(
                    () => view.EditPanel.Visibility == Visibility.Visible,
                    "The breakpoint editor did not open.");
                int selections = 0;
                int reads = 0;
                view.EditBodyFilePath = () =>
                {
                    selections++;
                    return "unused";
                };
                view.EditBodyReader = (_, _, _) =>
                {
                    reads++;
                    return Task.FromResult(Array.Empty<byte>());
                };
                view.EditPatchBox.Text = json;
                string marker = LogMarker();

                Click(view.ReplaceBodyButton);
                WpfTestHost.Pump();

                Assert.Equal(0, selections);
                Assert.Equal(0, reads);
                Assert.Equal(
                    Text("BREAKPOINTS_EDIT_PATCH_INVALID"),
                    view.NoticeText.Text);
                Assert.DoesNotContain(
                    "Replacing a breakpoint body failed",
                    LoggedSince(marker),
                    StringComparison.Ordinal);
            });
        }

        [Fact]
        public void ReplaceBody_DecisionDuringFileChoiceEndsQuietly()
        {
            Run(window =>
            {
                using var directory = new CliTestDirectory();
                string path = Path.Join(directory.Root, "body.bin");
                File.WriteAllBytes(path, new byte[] { 1 });
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                using var run = new TestRun(capture, BreakpointStage.Request);
                Task<BreakpointWaitStatus> waiting =
                    run.Pause(24, "POST", 4);
                view.PauseGrid.SelectedItem = Assert.Single(view.Presenter.Rows);
                Click(view.EditReleaseButton);
                PumpUntil(
                    () => view.EditPanel.Visibility == Visibility.Visible,
                    "The breakpoint editor did not open.");
                view.EditBodyFilePath = () =>
                {
                    Click(view.ResumeButton);
                    return path;
                };

                Click(view.ReplaceBodyButton);
                WpfTestHost.Pump();

                Assert.Null(typeof(BreakpointsView)
                    .GetField(
                        "_replacementBody",
                        BindingFlags.Instance | BindingFlags.NonPublic)
                    .GetValue(view));
                Assert.Equal(
                    BreakpointWaitStatus.Resumed,
                    WpfTestHost.Complete(waiting, Patience));
            });
        }

        [Fact]
        public void ReplaceBody_DecisionDuringPendingReadKeepsDecisionNotice()
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                using var run = new TestRun(
                    capture,
                    BreakpointStage.Request);
                Task<BreakpointWaitStatus> waiting =
                    run.Pause(25, "POST", 4);
                view.PauseGrid.SelectedItem =
                    Assert.Single(view.Presenter.Rows);
                Click(view.EditReleaseButton);
                PumpUntil(
                    () => view.EditPanel.Visibility == Visibility.Visible,
                    "The breakpoint editor did not open.");
                var started = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var finished = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                view.EditBodyFilePath = () => "unused";
                view.EditBodyReader = async (_, _, cancellationToken) =>
                {
                    started.TrySetResult();
                    try
                    {
                        await Task.Delay(
                            Timeout.InfiniteTimeSpan,
                            cancellationToken);
                    }
                    finally
                    {
                        finished.TrySetResult();
                    }
                    return [];
                };

                Click(view.ReplaceBodyButton);
                PumpUntil(
                    () => started.Task.IsCompleted,
                    "The replacement body read did not start.");
                Click(view.ResumeButton);
                PumpUntil(
                    () => finished.Task.IsCompleted,
                    "The cancelled replacement body read did not finish.");
                WpfTestHost.Pump();

                Assert.Equal(
                    Text("BREAKPOINTS_RESUMED_REQUEST", 25),
                    view.NoticeText.Text);
                Assert.Equal(
                    BreakpointWaitStatus.Resumed,
                    WpfTestHost.Complete(waiting, Patience));
            });
        }

        [Theory]
        [InlineData("unreadable")]
        [InlineData("too-large")]
        [InlineData("failed")]
        public void ReplaceBody_ReadFailureAfterDecisionKeepsDecisionNotice(
            string failure)
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                using var run = new TestRun(
                    capture,
                    BreakpointStage.Request);
                Task<BreakpointWaitStatus> waiting =
                    run.Pause(26, "POST", 4);
                view.PauseGrid.SelectedItem =
                    Assert.Single(view.Presenter.Rows);
                Click(view.EditReleaseButton);
                PumpUntil(
                    () => view.EditPanel.Visibility == Visibility.Visible,
                    "The breakpoint editor did not open.");
                var started = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var finished = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                view.EditBodyFilePath = () => "unused";
                view.EditBodyReader = async (_, _, _) =>
                {
                    started.TrySetResult();
                    try
                    {
                        await release.Task;
                        throw failure switch
                        {
                            "unreadable" => new IOException(
                                "Synthetic replacement read failure."),
                            "too-large" => new InvalidDataException(
                                "Synthetic replacement size failure."),
                            _ => new InvalidOperationException(
                                "Synthetic replacement failure."),
                        };
                    }
                    finally
                    {
                        finished.TrySetResult();
                    }
                };

                Click(view.ReplaceBodyButton);
                PumpUntil(
                    () => started.Task.IsCompleted,
                    "The replacement body read did not start.");
                Click(view.ResumeButton);
                release.TrySetResult();
                PumpUntil(
                    () => finished.Task.IsCompleted,
                    "The failing replacement body read did not finish.");
                WpfTestHost.Pump();

                Assert.Equal(
                    Text("BREAKPOINTS_RESUMED_REQUEST", 26),
                    view.NoticeText.Text);
                Assert.Equal(
                    BreakpointWaitStatus.Resumed,
                    WpfTestHost.Complete(waiting, Patience));
            });
        }

        [Fact]
        public void EditRelease_FailureAfterDecisionKeepsDecisionNotice()
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                using var run = new TestRun(
                    capture,
                    BreakpointStage.Request);
                Task<BreakpointWaitStatus> waiting =
                    run.Pause(26, "POST", 4);
                view.PauseGrid.SelectedItem =
                    Assert.Single(view.Presenter.Rows);
                Click(view.EditReleaseButton);
                PumpUntil(
                    () => view.EditPanel.Visibility == Visibility.Visible,
                    "The breakpoint editor did not open.");
                var started = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var finished = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                view.Presenter.EditOperation = async (_, _) =>
                {
                    started.TrySetResult();
                    try
                    {
                        await release.Task;
                        throw new InvalidOperationException(
                            "Synthetic edit failure.");
                    }
                    finally
                    {
                        finished.TrySetResult();
                    }
                };
                view.EditPatchBox.Text =
                    """
                    {"version":1,"request":{"headers":{"set":[
                      {"name":"X-Edited","values":["yes"]}
                    ]}}}
                    """;

                Click(view.EditReleaseButton);
                PumpUntil(
                    () => started.Task.IsCompleted,
                    "The breakpoint edit did not start.");
                Click(view.ResumeButton);
                release.TrySetResult();
                PumpUntil(
                    () => finished.Task.IsCompleted,
                    "The failing breakpoint edit did not finish.");
                WpfTestHost.Pump();

                Assert.Equal(
                    Text("BREAKPOINTS_RESUMED_REQUEST", 26),
                    view.NoticeText.Text);
                Assert.Equal(
                    BreakpointWaitStatus.Resumed,
                    WpfTestHost.Complete(waiting, Patience));
            });
        }

        [Fact]
        public void EditRelease_DecisionDuringPendingEditKeepsDecisionNotice()
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                using var run = new TestRun(
                    capture,
                    BreakpointStage.Request);
                Task<BreakpointWaitStatus> waiting =
                    run.Pause(26, "POST", 4);
                view.PauseGrid.SelectedItem =
                    Assert.Single(view.Presenter.Rows);
                Click(view.EditReleaseButton);
                PumpUntil(
                    () => view.EditPanel.Visibility == Visibility.Visible,
                    "The breakpoint editor did not open.");
                var started = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var finished = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                view.Presenter.EditOperation =
                    async (_, cancellationToken) =>
                {
                    started.TrySetResult();
                    try
                    {
                        await Task.Delay(
                            Timeout.InfiniteTimeSpan,
                            cancellationToken);
                    }
                    finally
                    {
                        finished.TrySetResult();
                    }
                    throw new InvalidOperationException(
                        "The test edit unexpectedly continued.");
                };
                view.EditPatchBox.Text =
                    """
                    {"version":1,"request":{"headers":{"set":[
                      {"name":"X-Edited","values":["yes"]}
                    ]}}}
                    """;

                Click(view.EditReleaseButton);
                PumpUntil(
                    () => started.Task.IsCompleted,
                    "The breakpoint edit did not start.");
                Click(view.ResumeButton);
                PumpUntil(
                    () => finished.Task.IsCompleted,
                    "The cancelled breakpoint edit did not finish.");
                WpfTestHost.Pump();

                Assert.Equal(
                    Text("BREAKPOINTS_RESUMED_REQUEST", 26),
                    view.NoticeText.Text);
                Assert.Equal(
                    BreakpointWaitStatus.Resumed,
                    WpfTestHost.Complete(waiting, Patience));
            });
        }

        [Fact]
        public void EditRelease_DecisionBeforeEditStartsKeepsDecisionNotice()
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                using var run = new TestRun(
                    capture,
                    BreakpointStage.Request);
                Task<BreakpointWaitStatus> waiting =
                    run.Pause(26, "POST", 4);
                view.PauseGrid.SelectedItem =
                    Assert.Single(view.Presenter.Rows);
                Click(view.EditReleaseButton);
                PumpUntil(
                    () => view.EditPanel.Visibility == Visibility.Visible,
                    "The breakpoint editor did not open.");
                view.EditDraft = _ =>
                {
                    Click(view.ResumeButton);
                    return new(
                        new(Request: new(
                            Headers: new([], [new(
                                "X-Edited",
                                ImmutableArray.Create("yes"))]))),
                        MethodChanged: false,
                        OriginChanged: false);
                };

                Click(view.EditReleaseButton);
                WpfTestHost.Pump();

                Assert.Equal(
                    Text("BREAKPOINTS_RESUMED_REQUEST", 26),
                    view.NoticeText.Text);
                Assert.Equal(
                    BreakpointWaitStatus.Resumed,
                    WpfTestHost.Complete(waiting, Patience));
            });
        }

        [Fact]
        public void ReplaceBody_DuplicatePatchMemberIsRefusedWithoutDeciding()
        {
            Run(window =>
            {
                using var directory = new CliTestDirectory();
                string path = Path.Join(directory.Root, "body.bin");
                File.WriteAllBytes(path, new byte[] { 1 });
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                using var run = new TestRun(capture, BreakpointStage.Request);
                Task<BreakpointWaitStatus> waiting = run.Pause(25, "POST", 4);
                view.PauseGrid.SelectedItem = Assert.Single(view.Presenter.Rows);
                view.EditBodyFilePath = () => path;
                Click(view.EditReleaseButton);
                PumpUntil(
                    () => view.EditPanel.Visibility == Visibility.Visible,
                    "The breakpoint editor did not open.");
                Click(view.ReplaceBodyButton);
                PumpUntil(
                    () => view.EditBodyNotice.Text ==
                        Text("BREAKPOINTS_EDIT_REPLACEMENT_SELECTED"),
                    "The replacement body was not admitted.");
                view.EditPatchBox.Text =
                    """
                    {"version":1,"request":{
                      "headers":{"set":[{"name":"X-One","values":["1"]}]},
                      "headers":{"set":[{"name":"X-Two","values":["2"]}]}
                    }}
                    """;

                Click(view.EditReleaseButton);

                Assert.Equal(
                    Text("BREAKPOINTS_EDIT_PATCH_INVALID"),
                    view.NoticeText.Text);
                Assert.False(waiting.IsCompleted);
            });
        }

        [Fact]
        public void ReplaceBody_RemovedContentTypeStaysRemoved()
        {
            Run(window =>
            {
                using var directory = new CliTestDirectory();
                string path = Path.Join(directory.Root, "body.bin");
                File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                using var run = new TestRun(
                    capture,
                    BreakpointStage.Request);
                Task<BreakpointWaitStatus> waiting =
                    run.Pause(27, "POST", 4);
                run.LastRequest.ContentHeaders.Add(
                    "Content-Type",
                    "text/plain");
                view.PauseGrid.SelectedItem =
                    Assert.Single(view.Presenter.Rows);
                view.EditBodyFilePath = () => path;
                Click(view.EditReleaseButton);
                PumpUntil(
                    () => view.EditPanel.Visibility == Visibility.Visible,
                    "The breakpoint editor did not open.");
                Click(view.ReplaceBodyButton);
                PumpUntil(
                    () => view.EditBodyNotice.Text ==
                        Text("BREAKPOINTS_EDIT_REPLACEMENT_SELECTED"),
                    "The replacement body was not admitted.");
                view.EditPatchBox.Text =
                    """
                    {"version":1,"request":{
                      "headers":{"remove":["Content-Type"]}
                    }}
                    """;

                Click(view.EditReleaseButton);

                Assert.Equal(
                    BreakpointWaitStatus.Resumed,
                    WpfTestHost.Complete(waiting, Patience));
                Assert.Null(
                    run.LastRequest.ContentHeaders
                        .GetHeaderValuesAsList("Content-Type"));
                Assert.Equal(
                    new byte[] { 1, 2, 3 },
                    run.LastRequest.BodyBytes);
            });
        }

        [Fact]
        public void ReplaceBody_UsesEditedContentEncoding()
        {
            Run(window =>
            {
                using var directory = new CliTestDirectory();
                string path = Path.Join(directory.Root, "body.bin");
                File.WriteAllBytes(path, new byte[] { 4, 5, 6 });
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                using var run = new TestRun(
                    capture,
                    BreakpointStage.Request);
                Task<BreakpointWaitStatus> waiting =
                    run.Pause(28, "POST", 4);
                run.LastRequest.ContentHeaders.Add(
                    "Content-Type",
                    "application/octet-stream");
                run.LastRequest.ContentHeaders.Add(
                    "Content-Encoding",
                    "gzip");
                view.PauseGrid.SelectedItem =
                    Assert.Single(view.Presenter.Rows);
                view.EditBodyFilePath = () => path;
                Click(view.EditReleaseButton);
                PumpUntil(
                    () => view.EditPanel.Visibility == Visibility.Visible,
                    "The breakpoint editor did not open.");
                Click(view.ReplaceBodyButton);
                PumpUntil(
                    () => view.EditBodyNotice.Text ==
                        Text("BREAKPOINTS_EDIT_REPLACEMENT_SELECTED"),
                    "The replacement body was not admitted.");
                view.EditPatchBox.Text =
                    """
                    {"version":1,"request":{"headers":{"set":[
                      {"name":"Content-Encoding","values":["br"]}
                    ]}}}
                    """;

                Click(view.EditReleaseButton);

                Assert.Equal(
                    BreakpointWaitStatus.Resumed,
                    WpfTestHost.Complete(waiting, Patience));
                Assert.Equal(
                    "br",
                    Assert.Single(
                        run.LastRequest.ContentHeaders
                            .GetHeaderValuesAsList(
                                "Content-Encoding")));
                Assert.Equal(
                    new byte[] { 4, 5, 6 },
                    run.LastRequest.BodyBytes);
            });
        }

        [Fact]
        public void EditRelease_StaleBackgroundEncodingCannotReplaceNewerDraft()
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                using var run = new TestRun(
                    capture,
                    BreakpointStage.Request,
                    capacity: 2);
                _ = run.Pause(26, "POST", 4);
                _ = run.Pause(27, "POST", 4);
                BreakpointPauseRow[] rows = view.Presenter.Rows.ToArray();
                var entered = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                var release = new TaskCompletionSource<BreakpointEditSerializedDraft>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                int calls = 0;
                CancellationToken firstToken = default;
                view.EditSerializer = (_, _, cancellationToken) =>
                {
                    if (Interlocked.Increment(ref calls) == 1)
                    {
                        firstToken = cancellationToken;
                        entered.TrySetResult();
                        return release.Task;
                    }
                    return Task.FromResult(new BreakpointEditSerializedDraft(
                        """{"version":1,"request":{"method":"NEW"}}""",
                        BodyDisplayed: true));
                };
                view.PauseGrid.SelectedItem = rows[0];
                Click(view.EditReleaseButton);
                PumpUntil(
                    () => entered.Task.IsCompleted,
                    "The first background encoding did not start.");
                view.PauseGrid.SelectedItem = rows[1];
                Click(view.EditReleaseButton);
                PumpUntil(
                    () => view.EditPatchBox.Text.Contains(
                        "NEW",
                        StringComparison.Ordinal),
                    "The newer breakpoint draft was not shown.");
                Assert.True(firstToken.IsCancellationRequested);

                release.TrySetResult(new(
                    """{"version":1,"request":{"method":"OLD"}}""",
                    BodyDisplayed: true));
                WpfTestHost.Pump();

                Assert.DoesNotContain("OLD", view.EditPatchBox.Text, StringComparison.Ordinal);
            });
        }

        [Fact]
        public void ReplaceBody_FileOverRemainingBudgetIsRefusedBeforeRead()
        {
            Run(window =>
            {
                using var directory = new CliTestDirectory();
                string path = Path.Join(directory.Root, "oversized.bin");
                using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
                {
                    file.SetLength(40L * 1024 * 1024);
                }
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                using var run = new TestRun(capture, BreakpointStage.Request);
                _ = run.Pause(28, "POST", 4);
                view.PauseGrid.SelectedItem = Assert.Single(view.Presenter.Rows);
                view.EditBodyFilePath = () => path;
                Click(view.EditReleaseButton);
                PumpUntil(
                    () => view.EditPanel.Visibility == Visibility.Visible,
                    "The breakpoint editor did not open.");

                Click(view.ReplaceBodyButton);
                PumpUntil(
                    () => view.NoticeText.Text ==
                        Text("BREAKPOINTS_EDIT_BODY_TOO_LARGE"),
                    "The oversized replacement was not refused.");

                Assert.Null(typeof(BreakpointsView)
                    .GetField(
                        "_replacementBody",
                        BindingFlags.Instance | BindingFlags.NonPublic)
                    .GetValue(view));
            });
        }

        [Theory]
        [InlineData(nameof(BreakpointStage.Request), "HEAD", 200)]
        [InlineData(nameof(BreakpointStage.OriginResponse), "HEAD", 200)]
        [InlineData(nameof(BreakpointStage.OriginResponse), "GET", 204)]
        [InlineData(nameof(BreakpointStage.OriginResponse), "GET", 205)]
        [InlineData(nameof(BreakpointStage.OriginResponse), "GET", 304)]
        public void ReplaceBody_IsDisabledForBodylessMessages(
            string stageName,
            string method,
            int status)
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                using var run = new TestRun(
                    capture,
                    Enum.Parse<BreakpointStage>(stageName));
                _ = run.Pause(
                    29,
                    method,
                    body: 0,
                    responseStatus: status);
                view.PauseGrid.SelectedItem = Assert.Single(view.Presenter.Rows);

                Click(view.EditReleaseButton);
                PumpUntil(
                    () => view.EditPanel.Visibility == Visibility.Visible,
                    "The breakpoint editor did not open.");

                Assert.False(view.ReplaceBodyButton.IsEnabled);
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void V2PlanControlsApplyAndRevertInBothLooks(bool newLook)
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture, newLook).View;
                var matchMode = Assert.IsType<ComboBox>(view.FindName("MatchModeBox"));
                var comparison = Assert.IsType<ComboBox>(view.FindName("MatchComparisonBox"));
                var method = Assert.IsType<TextBox>(view.FindName("MethodBox"));
                var statuses = Assert.IsType<TextBox>(view.FindName("StatusFilterBox"));
                var anyOrigin = Assert.IsType<CheckBox>(view.FindName("AnyHttpOriginBox"));
                view.PauseBox.IsChecked = true;
                view.StageBox.SelectedIndex = 5;
                matchMode.SelectedIndex = 1;
                comparison.SelectedIndex = 0;
                method.Text = "POST";
                view.UrlBox.Text = "https://api.example.test/items?mode=full";
                statuses.Text = "201,429";
                anyOrigin.IsChecked = true;

                Click(view.ApplyButton);

                BreakpointPlan plan = capture.Breakpoints.Configuration.Plan;
                Assert.NotNull(plan);
                Assert.Equal(BreakpointTargetScope.AnyHttpOrigin, plan.Scope);
                Assert.Equal(HttpRequestMatchMode.Exact, plan.Matcher.Mode);
                Assert.Equal("POST", plan.Matcher.Method);
                Assert.Equal(
                    BreakpointCheckpointFlags.Request | BreakpointCheckpointFlags.MockResponse |
                        BreakpointCheckpointFlags.ForwardedResponse,
                    plan.Stages);
                Assert.Equal([201, 429], plan.StatusCodes.Order());

                method.Text = "DELETE";
                statuses.Text = "503";
                Assert.True(view.RevertButton.IsEnabled);
                Click(view.RevertButton);

                Assert.Equal("POST", method.Text);
                Assert.Equal("201,429", statuses.Text);
                Assert.True(anyOrigin.IsChecked);
                Assert.False(view.Presenter.IsDirty);
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void MatchRuleIsRetainedWhenPausingTurnsOffInBothLooks(bool newLook)
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture, newLook).View;
                var matchMode = Assert.IsType<ComboBox>(view.FindName("MatchModeBox"));
                var method = Assert.IsType<TextBox>(view.FindName("MethodBox"));
                var statuses = Assert.IsType<TextBox>(view.FindName("StatusFilterBox"));
                view.PauseBox.IsChecked = true;
                view.StageBox.SelectedIndex = 5;
                matchMode.SelectedIndex = (int)HttpRequestMatchMode.Exact;
                method.Text = "POST";
                view.UrlBox.Text = "http://127.0.0.1:8000/items?mode=full";
                statuses.Text = "200";
                Click(view.ApplyButton);
                BreakpointPlan plan = capture.Breakpoints.Configuration.Plan;
                Assert.NotNull(plan);

                view.PauseBox.IsChecked = false;
                Click(view.ApplyButton);

                BreakpointConfiguration configuration = capture.Breakpoints.Configuration;
                Assert.Equal((true, false, (BreakpointTarget)null), (
                    configuration.LocalTestCapture,
                    configuration.PauseEnabled,
                    configuration.Target));
                Assert.Same(plan, configuration.Plan);
                Assert.Equal(Text("BREAKPOINTS_COMMITTED_LOCAL"), view.CommittedText.Text);
                Assert.False(view.Presenter.ArmsNextStart);

                method.Text = "DELETE";
                view.UrlBox.Text = "http://127.0.0.1:8000/changed";
                Click(view.RevertButton);

                Assert.False(view.PauseBox.IsChecked);
                Assert.Equal(5, view.StageBox.SelectedIndex);
                Assert.Equal((int)HttpRequestMatchMode.Exact, matchMode.SelectedIndex);
                Assert.Equal("POST", method.Text);
                Assert.Equal("http://127.0.0.1:8000/items?mode=full", view.UrlBox.Text);
                Assert.Equal("200", statuses.Text);
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void EmptyMatchRuleTurnsOffWithoutKeepingAPlanInBothLooks(bool newLook)
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture, newLook).View;
                view.PauseBox.IsChecked = true;
                view.StageBox.SelectedIndex = 5;
                view.PauseBox.IsChecked = false;

                Click(view.ApplyButton);

                Assert.Equal(new BreakpointConfiguration(true, false, null), capture.Breakpoints.Configuration);
                Assert.Null(capture.Breakpoints.Configuration.Plan);
                Assert.Equal(Text("BREAKPOINTS_COMMITTED_LOCAL"), view.CommittedText.Text);
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void CustomPlanStagesClearThePresetSelectionInBothLooks(bool newLook)
        {
            Run(window =>
            {
                BreakpointsView view = Show(window, NewCapture(), newLook).View;
                var request = Assert.IsType<CheckBox>(view.FindName("RequestStageBox"));
                var mock = Assert.IsType<CheckBox>(view.FindName("MockStageBox"));
                var forwarded = Assert.IsType<CheckBox>(view.FindName("ForwardedStageBox"));
                view.PauseBox.IsChecked = true;
                view.StageBox.SelectedIndex = 5;

                request.IsChecked = false;
                mock.IsChecked = false;

                Assert.Equal(-1, view.StageBox.SelectedIndex);
                Assert.Equal((false, false, true), (
                    request.IsChecked == true,
                    mock.IsChecked == true,
                    forwarded.IsChecked == true));

                view.StageBox.SelectedIndex = 4;

                Assert.Equal((true, false, true), (
                    request.IsChecked == true,
                    mock.IsChecked == true,
                    forwarded.IsChecked == true));
            });
        }

        [Fact]
        public void ExactLoopbackUrlStageIndexIgnoresHiddenMatchRuleFlags()
        {
            Run(window =>
            {
                var capture = NewCapture();
                capture.ApplyBreakpointConfiguration(Pausing(BreakpointStage.OriginResponse));
                BreakpointsPresenter presenter = Show(window, capture).View.Presenter;
                Assert.False(presenter.DraftPlan);
                Assert.Equal(1, presenter.DraftStageIndex);

                presenter.DraftMockStage = !presenter.DraftMockStage;

                Assert.False(presenter.DraftPlan);
                Assert.Equal(1, presenter.DraftStageIndex);
            });
        }

        // The setup, notice and indicator say which applies: only a setup that pauses says that the next Start pauses.
        [Fact]
        public void TurningPausingOff_KeepsTheLoopbackListenerUntilItIsTurnedOff()
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                BreakpointsPresenter presenter = view.Presenter;
                view.PauseBox.IsChecked = true;
                Assert.Equal((true, false), (view.LocalTestBox.IsChecked == true, view.LocalTestBox.IsEnabled));
                presenter.DraftLocalTest = false;
                Assert.True(presenter.DraftLocalTest);
                view.UrlBox.Text = Url;
                Click(view.ApplyButton);
                Assert.True(capture.CanArmBreakpoints);
                Assert.Equal(Text("BREAKPOINTS_APPLIED_PAUSING"), view.NoticeText.Text);
                Assert.Equal(Text("BREAKPOINTS_STATUS_STOPPED_ARMS"), view.StatusText.Text);

                view.PauseBox.IsChecked = false;
                Assert.Equal((true, true), (view.LocalTestBox.IsChecked == true, view.LocalTestBox.IsEnabled));
                Click(view.ApplyButton);

                Assert.Equal(Text("BREAKPOINTS_APPLIED"), view.NoticeText.Text);
                Assert.Equal(new BreakpointConfiguration(true, false, Target(BreakpointStage.Request)), capture.Breakpoints.Configuration);
                Assert.False(capture.CanArmBreakpoints);
                Assert.False(presenter.ArmsNextStart);
                Assert.Equal(Text("BREAKPOINTS_COMMITTED_LOCAL"), view.CommittedText.Text);
                Assert.Equal(("127.0.0.1 only", Text("BREAKPOINTS_INDICATOR_LOCAL_TIP")),
                    (presenter.IndicatorText, presenter.IndicatorToolTip));
                Assert.Equal(Text("BREAKPOINTS_STATUS_STOPPED"), view.StatusText.Text);

                view.LocalTestBox.IsChecked = false;
                view.NoticeText.Text = string.Empty;
                Click(view.ApplyButton);

                Assert.Equal(Text("BREAKPOINTS_APPLIED"), view.NoticeText.Text);
                Assert.Equal(new BreakpointConfiguration(false, false, Target(BreakpointStage.Request)), capture.Breakpoints.Configuration);
                Assert.Equal(Text("BREAKPOINTS_COMMITTED_OFF"), view.CommittedText.Text);
                Assert.Equal((false, string.Empty, string.Empty),
                    (presenter.HasIndicator, presenter.IndicatorText, presenter.IndicatorToolTip));
            });
        }

        // While the capture starts or stops, the setup is locked and the status says so.
        [Fact]
        public void Apply_AsTheCaptureStarts_SaysItIsBusyAndKeepsTheDraft()
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                BreakpointsPresenter presenter = view.Presenter;
                Func<int> committed = Count(capture, WebServiceDeviceCaptureController.BreakpointConfigurationChanged);
                view.PauseBox.IsChecked = true;
                view.UrlBox.Text = Url;
                FieldInfo starting = typeof(WebServiceDeviceCaptureController)
                    .GetField("_startingProxy", BindingFlags.Instance | BindingFlags.NonPublic);
                starting.SetValue(capture, true);
                try
                {
                    Click(view.ApplyButton);
                }
                finally
                {
                    starting.SetValue(capture, false);
                }

                Assert.Equal(Text("BREAKPOINTS_APPLY_BUSY"), view.NoticeText.Text);
                Assert.Equal(0, committed());
                Assert.Equal(BreakpointConfiguration.None, capture.Breakpoints.Configuration);
                Assert.Equal((true, Url, true), (presenter.DraftPause, presenter.DraftUrl, presenter.IsDirty));

                Click(view.ApplyButton);
                Assert.Equal(Text("BREAKPOINTS_APPLIED_PAUSING"), view.NoticeText.Text);
                Assert.Equal(1, committed());

                using (capture.BeginTransition())
                {
                    Assert.Equal(Text("BREAKPOINTS_STATUS_TRANSITIONING"), view.StatusText.Text);
                    Assert.All(
                        new Control[] { view.PauseBox, view.StageBox, view.UrlBox },
                        control => Assert.False(control.IsEnabled, $"{control.Name} is enabled."));
                }
                Assert.Equal(Text("BREAKPOINTS_STATUS_STOPPED_ARMS"), view.StatusText.Text);
                Assert.True(view.UrlBox.IsEnabled);
            });
        }

        // An observer that fails after the capture took the setup can't make Apply say it failed; here an observer puts
        // the old setup back before failing.
        [Fact]
        public void Apply_SaysItFailedOnlyWhenTheCaptureKeptItsOldSetup()
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                Func<int> committed = Count(capture, WebServiceDeviceCaptureController.BreakpointConfigurationChanged);
                BreakpointConfiguration kept = capture.Breakpoints.Configuration;
                bool putsBack = false;
                int failures = 0;
                PropertyChangedEventHandler fail = (_, e) =>
                {
                    if (e.PropertyName != nameof(BreakpointSettingsModel.Configuration) ||
                        ReferenceEquals(capture.Breakpoints.Configuration, kept))
                    {
                        return;
                    }
                    failures++;
                    if (putsBack)
                    {
                        capture.Breakpoints.SetConfiguration(kept);
                    }
                    throw new NotSupportedException("The setup could not be shown.");
                };
                capture.Breakpoints.PropertyChanged += fail;
                try
                {
                    view.PauseBox.IsChecked = true;
                    view.UrlBox.Text = Url;
                    Click(view.ApplyButton);

                    Assert.Equal((1, 1), (failures, committed()));
                    Assert.Equal(Text("BREAKPOINTS_APPLIED_PAUSING"), view.NoticeText.Text);
                    Assert.Equal(Pausing(BreakpointStage.Request), capture.Breakpoints.Configuration);

                    kept = capture.Breakpoints.Configuration;
                    putsBack = true;
                    view.PauseBox.IsChecked = false;
                    Click(view.ApplyButton);

                    Assert.Equal((2, 1), (failures, committed()));
                    Assert.Equal(Text("BREAKPOINTS_APPLY_FAILED"), view.NoticeText.Text);
                    Assert.Same(kept, capture.Breakpoints.Configuration);
                }
                finally
                {
                    capture.Breakpoints.PropertyChanged -= fail;
                }
            });
        }

        // A capture that cannot pause says why, and nothing on the tab can change its setup.
        [Theory]
        [InlineData(DeviceType.LocalPC, false, "BREAKPOINTS_UNSUPPORTED_DEVICE")]
        [InlineData(DeviceType.XboxConsole, false, "BREAKPOINTS_UNSUPPORTED_DEVICE")]
        [InlineData(DeviceType.GenericProxyDevice, true, "BREAKPOINTS_UNSUPPORTED_READ_ONLY")]
        public void UnsupportedCapture_SaysWhyAndChangesNothing(DeviceType type, bool readOnly, string reason)
        {
            Run(window =>
            {
                var capture = NewCapture(type, readOnly);
                BreakpointsView view = Show(window, capture).View;
                BreakpointsPresenter presenter = view.Presenter;
                Func<int> committed = Count(capture, WebServiceDeviceCaptureController.BreakpointConfigurationChanged);

                Assert.Equal((Visibility.Visible, Text(reason)), (view.UnsupportedText.Visibility, view.UnsupportedText.Text));
                Assert.All(
                    new Control[]
                    {
                        view.LocalTestBox, view.PauseBox, view.StageBox, view.UrlBox, view.ApplyButton, view.RevertButton,
                        view.ResumeButton, view.AbortButton, view.EditReleaseButton, view.ShowRequestButton,
                    },
                    control => Assert.False(control.IsEnabled, $"{control.Name} is enabled."));
                Assert.Equal(Visibility.Collapsed, view.CommittedText.Visibility);
                Assert.Equal(string.Empty, view.StatusText.Text);
                presenter.DraftPause = true;
                presenter.DraftUrl = Url;
                Assert.False(presenter.CanApply);
                Assert.Equal((BreakpointApplyOutcome.None, (string)null), presenter.Apply());
                Assert.Throws<CapturePrerequisiteException>(() => capture.ApplyBreakpointConfiguration(Pausing(BreakpointStage.Request)));
                Assert.Equal(BreakpointConfiguration.None, capture.Breakpoints.Configuration);
                Assert.Equal(0, committed());
                Assert.Equal((false, false, Text("BREAKPOINTS_TITLE")), (presenter.HasIndicator, presenter.ArmsNextStart, presenter.HeaderText));
            });
        }

        [Fact]
        public void GatewayEligibilityControlsArmingStatusAndApplyRefusal()
        {
            Run(window =>
            {
                var capture = NewCapture();
                capture.ApplyBreakpointConfiguration(Pausing(BreakpointStage.Request));
                BreakpointsPresenter presenter = Show(window, capture).View.Presenter;
                capture.SetGatewayConfiguration(GatewayConfiguration("http://gateway.test:8080"));
                WpfTestHost.Pump();

                Assert.False(capture.CanArmBreakpoints);
                Assert.False(presenter.ArmsNextStart);
                Assert.Equal(Text("BREAKPOINTS_STATUS_GATEWAY_SCOPE_REQUIRED"), presenter.StatusText);

                presenter.DraftUrl = "http://127.0.0.1:8000/other";
                string marker = LogMarker();
                (BreakpointApplyOutcome outcome, string message) = presenter.Apply();
                Assert.Equal(BreakpointApplyOutcome.Failed, outcome);
                Assert.Equal(Text("BREAKPOINTS_APPLY_GATEWAY_SCOPE_REQUIRED"), message);
                Assert.DoesNotContain(
                    "Applying the breakpoint setup failed",
                    LoggedSince(marker),
                    StringComparison.Ordinal);

                BreakpointPlan plan = CompilePlan(
                    "https://api.example.test/items?mode=full",
                    BreakpointTargetScope.AnyHttpOrigin,
                    BreakpointCheckpointFlags.Request | BreakpointCheckpointFlags.ForwardedResponse);
                capture.ApplyBreakpointConfiguration(new(
                    LocalTestCapture: true,
                    PauseEnabled: true,
                    Target: null,
                    Plan: plan));
                presenter.Refresh();

                Assert.True(capture.CanArmBreakpoints);
                Assert.True(presenter.ArmsNextStart);
                Assert.Equal(Text("BREAKPOINTS_STATUS_STOPPED_ARMS"), presenter.StatusText);
            });
        }

        [Fact]
        public void MultiStagePlanPresenterIsPlanAwareStoppedAndArmed()
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointPlan plan = CompilePlan(
                    "http://127.0.0.1:8000/items?mode=full",
                    BreakpointTargetScope.LoopbackOnly,
                    BreakpointCheckpointFlags.Request | BreakpointCheckpointFlags.MockResponse |
                        BreakpointCheckpointFlags.ForwardedResponse,
                    new HashSet<int> { 201 });
                capture.ApplyBreakpointConfiguration(new(
                    LocalTestCapture: true,
                    PauseEnabled: true,
                    Target: null,
                    Plan: plan));
                BreakpointsPresenter presenter = Show(window, capture).View.Presenter;

                presenter.Refresh();
                Assert.True(presenter.ArmsNextStart);
                Assert.Contains(plan.Matcher.Pattern, presenter.CommittedText, StringComparison.Ordinal);
                Assert.Equal(Text("BREAKPOINTS_STATUS_STOPPED_ARMS"), presenter.StatusText);
                Assert.Null(presenter.RunStage);

                var queue = new BreakpointCoordinator(plan);
                var run = new BreakpointOperator(queue, Guid.NewGuid());
                try
                {
                    capture.Breakpoints.BeginRun(run, Endpoint);
                    presenter.Refresh();

                    Assert.True(presenter.IsArmed);
                    Assert.False(presenter.HasOriginNote);
                    Assert.Contains(plan.Matcher.Pattern, presenter.StatusText, StringComparison.Ordinal);
                    Assert.Contains(Endpoint, presenter.StatusText, StringComparison.Ordinal);
                    Assert.Null(presenter.RunStage);
                }
                finally
                {
                    capture.Breakpoints.EndRun(run.Generation);
                    WpfTestHost.Complete(run.DisposeAsync().AsTask(), Patience);
                    WpfTestHost.Complete(queue.DisposeAsync().AsTask(), Patience);
                }
            });
        }

        [Fact]
        public void MatchRuleOriginNoteTracksOnlyForwardedResponseRows()
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointPlan plan = CompilePlan(
                    "http://127.0.0.1:8000/items",
                    BreakpointTargetScope.LoopbackOnly,
                    BreakpointCheckpointFlags.Request | BreakpointCheckpointFlags.ForwardedResponse);
                capture.ApplyBreakpointConfiguration(new(true, true, null, plan));
                var queue = new BreakpointCoordinator(plan, capacity: 3);
                var run = new BreakpointOperator(queue, Guid.NewGuid());
                capture.Breakpoints.BeginRun(run, Endpoint);
                BreakpointsPresenter presenter = Show(window, capture).View.Presenter;
                var raised = new List<string>();
                presenter.PropertyChanged += (_, args) => raised.Add(args.PropertyName);
                var target = new Uri("http://127.0.0.1:8000/items");
                try
                {
                    Assert.False(presenter.HasOriginNote);
                    Assert.Equal(string.Empty, presenter.OriginNoteText);

                    BreakpointFlight requestFlight = queue.BeginFlight("GET", target);
                    Task<BreakpointWaitStatus> requestWaiting = queue.PauseAsync(
                        requestFlight,
                        BreakpointStage.Request,
                        new ClientRequest { RequestNumber = 1, Method = "GET" },
                        target,
                        CancellationToken.None);
                    capture.Breakpoints.ApplyView(run.Snapshot());
                    Assert.Equal(BreakpointStage.Request, Assert.Single(presenter.Rows).Stage);
                    Assert.False(presenter.HasOriginNote);
                    Assert.DoesNotContain(nameof(BreakpointsPresenter.HasOriginNote), raised);

                    BreakpointFlight responseFlight = queue.BeginFlight("GET", target);
                    var responseRequest = new ClientRequest { RequestNumber = 2, Method = "GET" };
                    Task<BreakpointWaitStatus> admittedRequest = queue.PauseAsync(
                        responseFlight,
                        BreakpointStage.Request,
                        responseRequest,
                        target,
                        CancellationToken.None);
                    BreakpointPause requestPause = run.Snapshot().Pending.Single(
                        pause => pause.RequestNumber == 2);
                    Assert.Equal(
                        BreakpointDecisionStatus.Accepted,
                        run.TryDecide(run.Generation, requestPause.Id, resume: true));
                    Assert.Equal(
                        BreakpointWaitStatus.Resumed,
                        WpfTestHost.Complete(admittedRequest, Patience));
                    Task<BreakpointWaitStatus> responseWaiting = queue.PauseAsync(
                        responseFlight,
                        BreakpointStage.OriginResponse,
                        responseRequest,
                        target,
                        CancellationToken.None,
                        new ServerResponse { Status = "200" },
                        EgressProvenance.Direct);
                    raised.Clear();
                    capture.Breakpoints.ApplyView(run.Snapshot());

                    Assert.True(presenter.HasOriginNote);
                    Assert.Equal(Text("BREAKPOINTS_ORIGIN_NOTE"), presenter.OriginNoteText);
                    Assert.Contains(nameof(BreakpointsPresenter.HasOriginNote), raised);
                    Assert.Contains(nameof(BreakpointsPresenter.OriginNoteText), raised);

                    BreakpointFlight laterRequestFlight = queue.BeginFlight("GET", target);
                    Task<BreakpointWaitStatus> laterRequestWaiting = queue.PauseAsync(
                        laterRequestFlight,
                        BreakpointStage.Request,
                        new ClientRequest { RequestNumber = 3, Method = "GET" },
                        target,
                        CancellationToken.None);
                    raised.Clear();
                    capture.Breakpoints.ApplyView(run.Snapshot());

                    Assert.Equal([1, 2, 3], presenter.Rows.Select(row => row.RequestNumber));
                    Assert.Equal(BreakpointStage.Request, presenter.Rows[presenter.Rows.Count - 1].Stage);
                    Assert.True(presenter.HasOriginNote);
                    Assert.DoesNotContain(nameof(BreakpointsPresenter.HasOriginNote), raised);
                    Assert.DoesNotContain(nameof(BreakpointsPresenter.OriginNoteText), raised);

                    BreakpointPause responsePause = run.Snapshot().Pending.Single(
                        pause => pause.Stage == BreakpointStage.OriginResponse);
                    raised.Clear();
                    Assert.Equal(
                        BreakpointDecisionStatus.Accepted,
                        run.TryDecide(run.Generation, responsePause.Id, resume: true));
                    Assert.Equal(
                        BreakpointWaitStatus.Resumed,
                        WpfTestHost.Complete(responseWaiting, Patience));
                    capture.Breakpoints.ApplyView(run.Snapshot());

                    Assert.Equal([1, 3], presenter.Rows.Select(row => row.RequestNumber));
                    Assert.All(
                        presenter.Rows,
                        row => Assert.Equal(BreakpointStage.Request, row.Stage));
                    Assert.False(presenter.HasOriginNote);
                    Assert.Equal(string.Empty, presenter.OriginNoteText);
                    Assert.Contains(nameof(BreakpointsPresenter.HasOriginNote), raised);
                    Assert.Contains(nameof(BreakpointsPresenter.OriginNoteText), raised);

                    BreakpointPause[] finalRequests = run.Snapshot().Pending.ToArray();
                    Assert.Equal([1, 3], finalRequests.Select(pause => pause.RequestNumber));
                    Assert.All(finalRequests, pause => Assert.Equal(
                        BreakpointDecisionStatus.Accepted,
                        run.TryDecide(run.Generation, pause.Id, resume: true)));
                    Assert.All(
                        WpfTestHost.Complete(
                            Task.WhenAll(requestWaiting, laterRequestWaiting),
                            Patience),
                        outcome => Assert.Equal(BreakpointWaitStatus.Resumed, outcome));
                }
                finally
                {
                    capture.Breakpoints.EndRun(run.Generation);
                    WpfTestHost.Complete(run.DisposeAsync().AsTask(), Patience);
                    WpfTestHost.Complete(queue.DisposeAsync().AsTask(), Patience);
                }
            });
        }

        // Another surface's Apply replaces it, and a start that the toolbar didn't make discards it, each with a notice.
        [Fact]
        public void UnappliedDraft_IsReplacedOrDiscardedWithANoticeAndNeverApplied()
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                BreakpointsPresenter presenter = view.Presenter;
                int raised = 0;
                void Raised() => raised++;
                presenter.Noticed += Raised;
                try
                {
                    view.UrlBox.Text = "http://127.0.0.1:9000/draft";
                    Assert.True(presenter.IsDirty);

                    // Another surface, such as the terminal, applies a setup.
                    capture.ApplyBreakpointConfiguration(Pausing(BreakpointStage.OriginResponse));

                    Assert.Equal((1, Text("BREAKPOINTS_NOTICE_DRAFT_REPLACED")), (raised, view.NoticeText.Text));
                    Assert.False(presenter.IsDirty);
                    Assert.Equal((true, 1, Url), (view.PauseBox.IsChecked == true, view.StageBox.SelectedIndex, view.UrlBox.Text));

                    // A start that the toolbar did not make, such as the terminal's, uses the applied setup.
                    view.UrlBox.Text = "http://127.0.0.1:9000/draft";
                    view.PauseBox.IsChecked = false;
                    capture.IsRunning = true;

                    Assert.Equal((2, Text("BREAKPOINTS_NOTICE_DRAFT_DISCARDED")), (raised, view.NoticeText.Text));
                    Assert.Equal(Pausing(BreakpointStage.OriginResponse), capture.Breakpoints.Configuration);
                    Assert.Equal((true, Url, false), (presenter.DraftPause, presenter.DraftUrl, presenter.IsDirty));
                    Assert.All(
                        new Control[] { view.PauseBox, view.StageBox, view.UrlBox, view.ApplyButton, view.RevertButton },
                        control => Assert.False(control.IsEnabled, $"{control.Name} is enabled."));
                    Assert.Equal(Text("BREAKPOINTS_STATUS_UNARMED"), view.StatusText.Text);

                    // A draft without changes goes quietly.
                    capture.IsRunning = false;
                    capture.IsRunning = true;
                    capture.IsRunning = false;
                    Assert.Equal(2, raised);

                    // The view took each notice as it said it.
                    Assert.Null(presenter.TakeNotice());
                }
                finally
                {
                    presenter.Noticed -= Raised;
                    capture.IsRunning = false;
                }
            });
        }

        // The setup is locked while it lasts, and the tab says the capture is changing state; afterwards the draft can
        // still be applied or reverted. Only a start discards it.
        [Fact]
        public void UnappliedDraft_OutlastsATransitionThatStartsNothing()
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                BreakpointsPresenter presenter = view.Presenter;
                int raised = 0;
                void Raised() => raised++;
                presenter.Noticed += Raised;
                try
                {
                    view.PauseBox.IsChecked = true;
                    view.UrlBox.Text = Url;

                    using (capture.BeginTransition())
                    {
                        Assert.Equal("The capture is changing state.", view.StatusText.Text);
                        Assert.All(
                            new Control[] { view.PauseBox, view.StageBox, view.UrlBox, view.ApplyButton, view.RevertButton },
                            control => Assert.False(control.IsEnabled, $"{control.Name} is enabled."));
                        Assert.Equal((true, Url, true), (presenter.DraftPause, presenter.DraftUrl, presenter.IsDirty));
                    }
                    capture.QueuePortChange(9001, () => { });
                    capture.DiscardPortChange(() => { });

                    Assert.Equal((0, (string)null), (raised, presenter.TakeNotice()));
                    Assert.Equal((true, Url, true), (presenter.DraftPause, presenter.DraftUrl, presenter.IsDirty));
                    Assert.Equal((true, Url), (view.PauseBox.IsChecked == true, view.UrlBox.Text));
                    Assert.True(view.ApplyButton.IsEnabled && view.RevertButton.IsEnabled);
                    Assert.Equal((Visibility.Visible, Text("BREAKPOINTS_DRAFT_UNAPPLIED")),
                        (view.DraftStateText.Visibility, view.DraftStateText.Text));

                    capture.IsRunning = true;

                    Assert.Equal((1, Text("BREAKPOINTS_NOTICE_DRAFT_DISCARDED")), (raised, view.NoticeText.Text));
                    Assert.False(presenter.IsDirty);
                }
                finally
                {
                    presenter.Noticed -= Raised;
                    capture.IsRunning = false;
                }
            });
        }

        // The next request that would pause is refused rather than listed.
        [Fact]
        public void PausedRequests_AreCountedAndAFullQueueSaysSo()
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                BreakpointsPresenter presenter = view.Presenter;
                using var run = new TestRun(capture, BreakpointStage.Request, capacity: 3);

                Assert.Equal((Visibility.Visible, "No requests are paused."), (view.QueueText.Visibility, view.QueueText.Text));
                Assert.Equal(("Breakpoints (armed)", "Breakpoints armed"), (presenter.HeaderText, presenter.IndicatorText));
                Assert.Equal(Text("BREAKPOINTS_STATUS_ARMED_REQUEST", Url, Endpoint), view.StatusText.Text);

                run.Pause(1, "POST", 1536);

                Assert.Equal("1 request is paused.", view.QueueText.Text);
                Assert.Equal(("Breakpoints (1 paused)", "Breakpoints: 1 paused"), (presenter.HeaderText, presenter.IndicatorText));
                BreakpointPauseRow row = Assert.Single(presenter.Rows);
                string size = ResponseCaptureNoticeConverter.FormatSize(1536);
                Assert.Equal((1, "POST", "Request", size, "30 s"),
                    (row.RequestNumber, row.Method, row.StageText, row.BodySizeText, row.TimeLeftText));
                Assert.Equal($"Request #1: POST, Request stage, {size} body", row.Description);

                run.Pause(2);
                Assert.Equal("2 requests are paused.", view.QueueText.Text);
                run.Pause(3);
                Assert.Equal(Text("BREAKPOINTS_PAUSED_FULL", 3), view.QueueText.Text);
                Assert.StartsWith("3 requests are paused, the most XMAT holds at once.", view.QueueText.Text);
                Assert.Equal(("Breakpoints (3 paused)", "Breakpoints: 3 paused"), (presenter.HeaderText, presenter.IndicatorText));

                Task<BreakpointWaitStatus> refused = run.Pause(4);

                Assert.True(refused.IsCompleted);
                Assert.Equal(BreakpointWaitStatus.QueueFull, WpfTestHost.Complete(refused, Patience));
                Assert.Equal(new[] { 1, 2, 3 }, presenter.Rows.Select(paused => paused.RequestNumber));
                Assert.Equal(3, view.PauseGrid.Items.Count);
            });
        }

        // Without raising the presenter, so no live region repeats it; rows' accessible names leave it out.
        [Fact]
        public void TimeLeft_CountsDownQuietly()
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                BreakpointsPresenter presenter = view.Presenter;
                using var run = new TestRun(capture, BreakpointStage.Request);
                Assert.False(Ticks(view).IsEnabled);
                run.Pause(1, "GET", 0);
                WpfTestHost.Pump();
                BreakpointPauseRow row = Assert.Single(presenter.Rows);
                Assert.Equal((true, TimeSpan.FromSeconds(1)), (Ticks(view).IsEnabled, Ticks(view).Interval));
                DataGridCell timeLeft = Cell(view.PauseGrid, row, view.PauseGrid.Columns.IndexOf(view.TimeLeftColumn));
                var container = (DataGridRow)view.PauseGrid.ItemContainerGenerator.ContainerFromItem(row);
                Assert.Equal(("30 s", row.Description), (((TextBlock)timeLeft.Content).Text, AutomationProperties.GetName(container)));
                Assert.Equal($"Request #1: GET, Request stage, {ResponseCaptureNoticeConverter.FormatSize(0)} body", row.Description);

                var raised = new List<string>();
                PropertyChangedEventHandler record = (_, e) => raised.Add(e.PropertyName);
                var announced = new List<UIElement>();
                presenter.PropertyChanged += record;
                LiveRegion.Announced += announced.Add;
                try
                {
                    run.Clock.Advance(TimeSpan.FromSeconds(1.5));

                    PumpUntil(() => row.TimeLeftText == "29 s", "The view's timer did not move the time left on.");
                    WpfTestHost.Pump();

                    Assert.Equal("29 s", ((TextBlock)timeLeft.Content).Text);
                    Assert.Empty(raised);
                    Assert.Empty(announced);
                    Assert.Equal(row.Description, AutomationProperties.GetName(container));
                }
                finally
                {
                    presenter.PropertyChanged -= record;
                    LiveRegion.Announced -= announced.Add;
                }
            });
        }

        // A forwarded-response row says abort cannot undo earlier effects; the decided row leaves at once.
        [Theory]
        [InlineData(0, true)]
        [InlineData(0, false)]
        [InlineData(1, true)]
        [InlineData(1, false)]
        [InlineData(2, true)]
        [InlineData(2, false)]
        public void Decision_SaysWhatItDidAtItsStageAndTheRowLeavesAtOnce(int stageIndex, bool resume)
        {
            BreakpointStage stage = BreakpointsPresenter.StageAt(stageIndex);
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                BreakpointsPresenter presenter = view.Presenter;
                using var run = new TestRun(capture, stage);
                Task<BreakpointWaitStatus> waiting = run.Pause(5, "PUT", 12);
                BreakpointPauseRow row = Assert.Single(presenter.Rows);
                view.PauseGrid.SelectedItem = row;

                Assert.True(
                    view.ResumeButton.IsEnabled &&
                    view.AbortButton.IsEnabled &&
                    view.EditReleaseButton.IsEnabled &&
                    !view.ShowRequestButton.IsEnabled);
                Assert.Equal(
                    Text(stage == BreakpointStage.Request ? "BREAKPOINTS_RESUME_REQUEST_TIP" : "BREAKPOINTS_RESUME_RESPONSE_TIP"),
                    view.ResumeButton.ToolTip);
                Assert.Equal(
                    Text(stage switch
                    {
                        BreakpointStage.OriginResponse => "BREAKPOINTS_ABORT_ORIGIN_TIP",
                        BreakpointStage.MockResponse => "BREAKPOINTS_ABORT_MOCK_TIP",
                        _ => "BREAKPOINTS_ABORT_REQUEST_TIP",
                    }),
                    view.AbortButton.ToolTip);
                Assert.Equal(
                    Text(stage == BreakpointStage.Request ? "BREAKPOINTS_SHOW_REQUEST_TIP" : "BREAKPOINTS_SHOW_RESPONSE_STAGE_TIP"),
                    view.ShowRequestButton.ToolTip);
                if (stage == BreakpointStage.OriginResponse)
                {
                    Assert.Equal(
                        (Visibility.Visible,
                            "Requests paused at the forwarded-response stage have already been forwarded. " +
                            "Aborting their responses does not undo earlier effects."),
                        (view.OriginNote.Visibility, view.OriginNote.Text));
                    Assert.EndsWith(
                        "The request was already sent to the origin or upstream gateway; " +
                        "abort does not undo earlier effects.",
                        (string)view.AbortButton.ToolTip);
                }
                else
                {
                    Assert.Equal(Visibility.Collapsed, view.OriginNote.Visibility);
                }
                Button decision = resume ? view.ResumeButton : view.AbortButton;
                Assert.True(decision.Focus());

                Click(decision);

                string said = Text(stage switch
                {
                    BreakpointStage.Request => resume ? "BREAKPOINTS_RESUMED_REQUEST" : "BREAKPOINTS_ABORTED_REQUEST",
                    BreakpointStage.OriginResponse => resume ? "BREAKPOINTS_RESUMED_RESPONSE" : "BREAKPOINTS_ABORTED_ORIGIN",
                    _ => resume ? "BREAKPOINTS_RESUMED_RESPONSE" : "BREAKPOINTS_ABORTED_MOCK",
                }, 5);
                Assert.Equal(said, view.NoticeText.Text);
                Assert.StartsWith(resume ? "Request #5 resumed." : "Request #5 aborted.", said);
                if (!resume && stage == BreakpointStage.OriginResponse)
                {
                    Assert.EndsWith(
                        "The request was already sent to the origin or upstream gateway; " +
                        "abort does not undo earlier effects.",
                        said);
                }
                Assert.Empty(presenter.Rows);
                Assert.Empty(view.PauseGrid.Items);
                Assert.True(view.PauseGrid.IsKeyboardFocusWithin, $"Keyboard focus is on {Keyboard.FocusedElement}.");
                Assert.Equal(resume ? BreakpointWaitStatus.Resumed : BreakpointWaitStatus.Aborted, WpfTestHost.Complete(waiting, Patience));

                Assert.Equal(Text("BREAKPOINTS_DECISION_NOT_PENDING", 5), presenter.Decide(row, !resume));
                run.Update();
                Assert.Empty(presenter.Rows);
                Assert.Equal("No requests are paused.", view.QueueText.Text);
            });
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public void BulkDecisionButtonsUseTheShownSnapshotInBothLooks(bool newLook, bool resume)
        {
            Run(window =>
            {
                var capture = NewCapture();
                using var run = new TestRun(capture, BreakpointStage.Request);
                Task<BreakpointWaitStatus>[] waiting =
                [
                    run.Pause(1),
                    run.Pause(2),
                    run.Pause(3),
                ];
                BreakpointsView view = Show(window, capture, newLook).View;
                var resumeAll = Assert.IsType<Button>(view.FindName("ResumeAllButton"));
                var abortAll = Assert.IsType<Button>(view.FindName("AbortAllButton"));

                Assert.Equal(Text("BREAKPOINTS_RESUME_ALL", 3), resumeAll.Content);
                Assert.Equal(Text("BREAKPOINTS_ABORT_ALL", 3), abortAll.Content);
                Assert.True(resumeAll.IsEnabled);
                Assert.True(abortAll.IsEnabled);

                Click(resume ? resumeAll : abortAll);

                BreakpointWaitStatus expected = resume ? BreakpointWaitStatus.Resumed : BreakpointWaitStatus.Aborted;
                Assert.All(waiting, pause => Assert.Equal(expected, WpfTestHost.Complete(pause, Patience)));
                Assert.Empty(view.Presenter.Rows);
                Assert.False(resumeAll.IsEnabled);
                Assert.False(abortAll.IsEnabled);
                Assert.NotEqual(string.Empty, view.NoticeText.Text);
            });
        }

        [Fact]
        public void BulkDecisionRunEndedNoticeDoesNotRemoveTheShownPause()
        {
            Run(window =>
            {
                var capture = NewCapture();
                using var run = new TestRun(capture, BreakpointStage.Request);
                Task<BreakpointWaitStatus> waiting = run.Pause(1);
                BreakpointsPresenter presenter = Show(window, capture).View.Presenter;
                BreakpointPauseRow row = Assert.Single(presenter.Rows);
                WpfTestHost.Complete(run.Operator.DisposeAsync().AsTask(), Patience);

                string notice = presenter.DecideAll(resume: true);

                Assert.Equal(Text("BREAKPOINTS_BATCH_RUN_ENDED"), notice);
                Assert.Same(row, Assert.Single(presenter.Rows));
                Assert.False(waiting.IsCompleted);
            });
        }

        // Pauses end, decisions are refused and the tab says why, at the origin-response stage that the origin has them.
        [Theory]
        [InlineData(0, "BREAKPOINTS_STATUS_REVOKED")]
        [InlineData(1, "BREAKPOINTS_STATUS_REVOKED_ORIGIN")]
        [InlineData(2, "BREAKPOINTS_STATUS_REVOKED")]
        public void RunRevokedOnAnotherThread_EndsItsPausesAndShowsAsRevoked(int stageIndex, string status)
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                BreakpointsPresenter presenter = view.Presenter;
                using var run = new TestRun(capture, BreakpointsPresenter.StageAt(stageIndex));
                Task<BreakpointWaitStatus> waiting = run.Pause(3);
                BreakpointPauseRow row = Assert.Single(presenter.Rows);
                view.PauseGrid.SelectedItem = row;
                Task drained = null;
                var revoker = new Thread(() =>
                {
                    drained = run.Queue.RevokeAndDrainAsync();
                    capture.Breakpoints.MarkRevoked(run.Operator.Generation);
                });

                revoker.Start();
                Assert.True(revoker.Join(Patience));
                WpfTestHost.Complete(drained, Patience);
                WpfTestHost.Pump();

                Assert.Equal(BreakpointWaitStatus.Revoked, WpfTestHost.Complete(waiting, Patience));
                Assert.True(presenter.IsRevoked);
                Assert.Empty(presenter.Rows);
                Assert.Equal(("Breakpoints (revoked)", "Breakpoints revoked", Text("BREAKPOINTS_INDICATOR_TIP")),
                    (presenter.HeaderText, presenter.IndicatorText, presenter.IndicatorToolTip));
                Assert.Equal(Text(status, Url), view.StatusText.Text);
                Assert.Equal(Visibility.Collapsed, view.QueueText.Visibility);
                Assert.False(view.ResumeButton.IsEnabled || view.AbortButton.IsEnabled);
                Assert.Equal(Text("BREAKPOINTS_DECISION_REVOKED", 3), presenter.Decide(row, resume: true));
            });
        }

        // Here resumed elsewhere or expired before the revocation: a decision then says only that none was applied.
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void DecisionOnARevokedRun_ForAPauseThatEndedFirst_SaysOnlyThatNoneWasApplied(bool resumedElsewhere)
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsPresenter presenter = Show(window, capture).View.Presenter;
                using var run = new TestRun(capture, BreakpointStage.Request);
                Task<BreakpointWaitStatus> waiting = run.Pause(5);
                BreakpointPauseRow row = Assert.Single(presenter.Rows);
                if (resumedElsewhere)
                {
                    Assert.Equal(BreakpointDecisionStatus.Accepted, run.Operator.TryDecide(row.Generation, row.PauseId, resume: true));
                    run.Update();
                }
                else
                {
                    run.Clock.Advance(TimeSpan.FromSeconds(31));
                    run.Expire(waiting);
                }
                Assert.Equal(
                    resumedElsewhere ? BreakpointWaitStatus.Resumed : BreakpointWaitStatus.TimedOut,
                    WpfTestHost.Complete(waiting, Patience));
                Assert.Empty(presenter.Rows);

                WpfTestHost.Complete(run.Queue.RevokeAndDrainAsync(), Patience);
                capture.Breakpoints.MarkRevoked(run.Operator.Generation);
                WpfTestHost.Pump();

                Assert.True(presenter.IsRevoked);
                Assert.Equal(
                    "Breakpoints are revoked; no decision was applied to request #5.",
                    presenter.Decide(row, resume: false));
            });
        }

        // Here, three pauses one after another.
        [Fact]
        public void ChangesOnAnotherThread_EachShowOnceTheUiThreadRuns()
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                BreakpointsPresenter presenter = view.Presenter;
                using var run = new TestRun(capture, BreakpointStage.Request);
                for (int number = 1; number <= 3; number++)
                {
                    int paused = number;
                    var pauser = new Thread(() => _ = run.Pause(paused));
                    pauser.Start();
                    Assert.True(pauser.Join(Patience));
                    Assert.Equal(paused - 1, presenter.Rows.Count);

                    WpfTestHost.Pump();
                    Assert.Equal(Enumerable.Range(1, paused), Numbers(view));
                }
            });
        }

        // A decision is bound to its run, pause and request; the next run's pause of the same number awaits its own.
        [Fact]
        public void DecisionOnAnEndedRun_IsRefusedWhileTheNextRunPausesTheSameRequestNumber()
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                BreakpointsPresenter presenter = view.Presenter;
                var first = new TestRun(capture, BreakpointStage.Request);
                Task<BreakpointWaitStatus> ended = first.Pause(4);
                BreakpointPauseRow old = Assert.Single(presenter.Rows);
                first.Dispose();
                Assert.Equal(BreakpointWaitStatus.Cancelled, WpfTestHost.Complete(ended, Patience));
                Assert.Empty(presenter.Rows);

                using var second = new TestRun(capture, BreakpointStage.Request);
                Task<BreakpointWaitStatus> waiting = second.Pause(4);
                BreakpointPauseRow current = Assert.Single(presenter.Rows);
                Assert.NotSame(old, current);

                Assert.Equal(Text("BREAKPOINTS_DECISION_RUN_ENDED", 4), presenter.Decide(old, resume: true));

                Assert.Same(current, Assert.Single(presenter.Rows));
                Assert.False(waiting.IsCompleted);
                view.PauseGrid.SelectedItem = current;
                Click(view.AbortButton);
                Assert.Equal(Text("BREAKPOINTS_ABORTED_REQUEST", 4), view.NoticeText.Text);
                Assert.Equal(BreakpointWaitStatus.Aborted, WpfTestHost.Complete(waiting, Patience));
            });
        }

        // The next row is selected and takes the keyboard focus that the change took from the tab; focus elsewhere stays.
        [Fact]
        public void ExpiredRows_LeaveWithoutStrandingOrStealingKeyboardFocus()
        {
            Run(window =>
            {
                var capture = NewCapture();
                (BreakpointsView view, TextBox outside) = Show(window, capture);
                BreakpointsPresenter presenter = view.Presenter;
                using var run = new TestRun(capture, BreakpointStage.Request);
                Task<BreakpointWaitStatus> first = run.Pause(1);
                run.Clock.Advance(TimeSpan.FromSeconds(20));
                Task<BreakpointWaitStatus> second = run.Pause(2);
                run.Clock.Advance(TimeSpan.FromSeconds(15));

                // By the queue's clock the first pause has expired, but its wait has not ended, so its row still shows.
                Assert.Equal(new[] { 1, 2 }, presenter.Rows.Select(row => row.RequestNumber));
                view.PauseGrid.SelectedIndex = 0;
                Assert.True(view.ResumeButton.Focus());

                Click(view.ResumeButton);

                Assert.Equal(Text("BREAKPOINTS_DECISION_NOT_PENDING", 1), view.NoticeText.Text);
                Assert.Equal(2, Assert.Single(presenter.Rows).RequestNumber);
                Assert.Same(presenter.Rows[0], view.PauseGrid.SelectedItem);
                Assert.True(view.ResumeButton.IsEnabled && view.ResumeButton.IsKeyboardFocused,
                    $"Keyboard focus is on {Keyboard.FocusedElement}.");

                Assert.True(outside.Focus());
                Task<BreakpointWaitStatus> third = run.Pause(3);
                Assert.Equal(new[] { 2, 3 }, presenter.Rows.Select(row => row.RequestNumber));
                run.Clock.Advance(TimeSpan.FromSeconds(31));
                run.Expire(first, second, third);
                Assert.Empty(presenter.Rows);
                Assert.True(outside.IsKeyboardFocused, $"Keyboard focus is on {Keyboard.FocusedElement}.");
                Assert.Equal(BreakpointWaitStatus.TimedOut, WpfTestHost.Complete(third, Patience));

                Task<BreakpointWaitStatus> fourth = run.Pause(4);
                view.PauseGrid.SelectedIndex = 0;
                Assert.True(view.AbortButton.Focus());
                run.Clock.Advance(TimeSpan.FromSeconds(31));
                run.Expire(fourth);

                Assert.Empty(presenter.Rows);
                Assert.False(view.AbortButton.IsEnabled);
                Assert.True(view.PauseGrid.IsKeyboardFocusWithin, $"Keyboard focus is on {Keyboard.FocusedElement}.");
            });
        }

        [Fact]
        public void DeleteAndEnter_NeitherDecideNorRemoveAPausedRequest()
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                BreakpointsPresenter presenter = view.Presenter;
                using var run = new TestRun(capture, BreakpointStage.Request);
                Task<BreakpointWaitStatus>[] waits = { run.Pause(1), run.Pause(2) };
                view.PauseGrid.SelectedIndex = 0;
                DataGridCell cell = Cell(view.PauseGrid, presenter.Rows[0], 0);
                Assert.True(cell.Focus());

                Press(cell, Key.Delete);
                Press(cell, Key.Enter);
                Press(view.PauseGrid, Key.Delete);
                Press(view.PauseGrid, Key.Back);
                WpfTestHost.Pump();

                Assert.Equal(new[] { 1, 2 }, presenter.Rows.Select(row => row.RequestNumber));
                Assert.Equal(2, view.PauseGrid.Items.Count);
                Assert.DoesNotContain(waits, wait => wait.IsCompleted);
                Assert.Equal(string.Empty, view.NoticeText.Text);
            });
        }

        // The view lets go of the presenter and its timer; coming back shows the current rows once, even after a restart.
        [Fact]
        public void LeavingTheTab_KeepsTheRunAndComingBackShowsItsCurrentRows()
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                BreakpointsPresenter presenter = view.Presenter;
                var host = (Panel)view.Parent;
                using (var first = new TestRun(capture, BreakpointStage.Request))
                {
                    Task<BreakpointWaitStatus> waiting = first.Pause(1);
                    Assert.Equal(new[] { 1, 1, 1, 1 }, Handlers(presenter));
                    Assert.True(Ticks(view).IsEnabled);

                    host.Children.Remove(view);
                    WpfTestHost.Pump();

                    Assert.Equal(new[] { 0, 0, 0, 0 }, Handlers(presenter));
                    Assert.False(Ticks(view).IsEnabled);
                    Assert.True(capture.Breakpoints.IsArmed);
                    Assert.False(first.Queue.IsRevoked || first.Operator.IsLost || waiting.IsCompleted);

                    first.Pause(2);
                    for (int load = 0; load < 4; load++)
                    {
                        host.Children.Add(view);
                        WpfTestHost.Pump();
                        Assert.Equal(new[] { 1, 1, 1, 1 }, Handlers(presenter));
                        Assert.Equal(new[] { 1, 2 }, view.PauseGrid.Items.Cast<BreakpointPauseRow>().Select(row => row.RequestNumber));
                        Assert.True(Ticks(view).IsEnabled);
                        host.Children.Remove(view);
                        WpfTestHost.Pump();
                        Assert.Equal(new[] { 0, 0, 0, 0 }, Handlers(presenter));
                    }

                    first.Dispose();
                    using var second = new TestRun(capture, BreakpointStage.Request);
                    second.Pause(7);
                    host.Children.Add(view);
                    WpfTestHost.Pump();

                    Assert.Equal(new[] { 7 }, view.PauseGrid.Items.Cast<BreakpointPauseRow>().Select(row => row.RequestNumber));
                    Assert.Equal("Breakpoints (1 paused)", presenter.HeaderText);
                    Assert.Equal(Text("BREAKPOINTS_STATUS_ARMED_REQUEST", Url, Endpoint), view.StatusText.Text);
                }
            });
        }

        // The paused requests grow inside the tab's scroller, so the wheel over them scrolls the tab.
        [Fact]
        public void WheelOverThePausedRequests_ScrollsTheTab()
        {
            Run(window =>
            {
                var capture = NewCapture();
                BreakpointsView view = Show(window, capture).View;
                window.Height = 360;
                using var run = new TestRun(capture, BreakpointStage.Request);
                for (int number = 1; number <= 10; number++)
                {
                    run.Pause(number);
                }
                WpfTestHost.Pump();
                Assert.True(view.Scroller.ScrollableHeight > 0, "The tab has nothing to scroll.");
                Assert.Equal(0, view.Scroller.VerticalOffset);

                view.PauseGrid.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent,
                });
                WpfTestHost.Pump();

                Assert.True(view.Scroller.VerticalOffset > 0, "The wheel did not scroll the tab.");
            });
        }

        // Then restores the look and empties the window.
        private void Run(Action<Window> test) => application.Run(window =>
        {
            try
            {
                test(window);
            }
            finally
            {
                LookState.Current.IsNewLook = true;
                window.Content = null;
                WpfTestHost.Pump();
            }
        });

        private static WebServiceDeviceCaptureController NewCapture(
            DeviceType type = DeviceType.GenericProxyDevice, bool readOnly = false) =>
            new("Breakpoints test", type, readOnly, new ProxyPortPool());

        private static BreakpointPlan CompilePlan(
            string pattern,
            BreakpointTargetScope scope,
            BreakpointCheckpointFlags stages,
            IReadOnlySet<int> statuses = null,
            string method = "GET")
        {
            var spec = new BreakpointPlanSpec(
                1,
                scope,
                new(
                    new(pattern, method, HttpRequestMatchMode.Exact, HttpRequestMatchComparison.Native),
                    stages,
                    statuses));
            OperationResult<BreakpointPlan> result = WpfTestHost.Complete(
                new CompileBreakpointPlanOperation().ExecuteAsync(spec, OperationContext.None, CancellationToken.None),
                Patience);
            Assert.True(result.Succeeded);
            return result.Value;
        }

        private static string LogMarker()
        {
            string marker = nameof(BreakpointsUiTests) + " marker " + Guid.NewGuid().ToString("N");
            PublicUtilities.AppLog(LogLevel.INFO, marker);
            return marker;
        }

        private static string LoggedSince(string marker)
        {
            string end = LogMarker();
            string path = Path.Join(PublicUtilities.StorageDirectoryPath, "Logs", "application.log");
            var waited = Stopwatch.StartNew();
            while (true)
            {
                string text;
                using (var file = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(file))
                {
                    text = reader.ReadToEnd();
                }
                int start = text.IndexOf(marker, StringComparison.Ordinal);
                int stop = start < 0 ? -1 : text.IndexOf(end, start, StringComparison.Ordinal);
                if (stop >= 0)
                {
                    return text[(start + marker.Length)..stop];
                }
                Assert.True(waited.Elapsed < TimeSpan.FromSeconds(20), path + " did not record the markers in time.");
                WpfTestHost.Pump();
                Thread.Sleep(10);
            }
        }

        private static BreakpointTarget Target(BreakpointStage stage) => BreakpointTarget.Create(Url, stage, "url");

        private static BreakpointConfiguration Pausing(BreakpointStage stage) => new(true, true, Target(stage));

        private static ResourceDictionary Look(bool newLook)
        {
            LookState.Current.IsNewLook = newLook;
            ResourceDictionary look = ThemeManager.CreateLook(newLook);
            ThemeManager.LoadTheme(look, "Light", newLook, highContrast: false);
            return look;
        }

        // Below a text box that stands for the rest of the window.
        private static (BreakpointsView View, TextBox Outside) Show(
            Window window, WebServiceDeviceCaptureController capture, bool newLook = true)
        {
            window.Resources = Look(newLook);
            window.Width = 900;
            window.Height = 720;
            var outside = new TextBox { Text = "Outside the Breakpoints tab" };
            var view = new BreakpointsView { Presenter = BreakpointsPresenter.For(capture) };
            var host = new DockPanel();
            DockPanel.SetDock(outside, Dock.Top);
            host.Children.Add(outside);
            host.Children.Add(view);
            WpfTestHost.Show(window, host);
            window.Activate();
            WpfTestHost.Pump();
            return (view, outside);
        }

        private static string Text(string key, params object[] args) => BreakpointsPresenter.Text(key, args);

        // How many times SOURCE has raised NAME since this call.
        private static Func<int> Count(INotifyPropertyChanged source, string name)
        {
            int count = 0;
            source.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == name)
                {
                    count++;
                }
            };
            return () => count;
        }

        private static void Click(Button button)
        {
            Assert.True(button.IsEnabled, $"{button.Name} is disabled.");
            button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
        }

        private static void Press(UIElement target, Key key) =>
            target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target), 0, key)
            {
                RoutedEvent = Keyboard.KeyDownEvent,
            });

        private static void Release(UIElement target, Key key) =>
            target.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(target), 0, key)
            {
                RoutedEvent = Keyboard.KeyUpEvent,
            });

        private static DataGridCell Cell(DataGrid grid, object item, int column)
        {
            grid.ScrollIntoView(item);
            grid.UpdateLayout();
            return (DataGridCell)grid.Columns[column].GetCellContent(item).Parent;
        }

        private static void PumpUntil(Func<bool> condition, string failure, TimeSpan? patience = null)
        {
            TimeSpan limit = patience ?? Patience;
            var clock = Stopwatch.StartNew();
            while (!condition() && clock.Elapsed < limit)
            {
                WpfTestHost.Pump();
                Thread.Sleep(10);
            }
            Assert.True(condition(), failure);
        }

        private static DispatcherTimer Ticks(BreakpointsView view) =>
            (DispatcherTimer)typeof(BreakpointsView).GetField("_ticks", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(view);

        // How many of the view's handlers each event has.
        private static int[] Handlers(BreakpointsPresenter presenter) =>
            new[] { "PropertyChanged", "Reconciling", "Reconciled", "Noticed" }
                .Select(name => ((Delegate)typeof(BreakpointsPresenter)
                    .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(presenter))
                    ?.GetInvocationList().Count(handler => handler.Method.DeclaringType == typeof(BreakpointsView)) ?? 0)
                .ToArray();

        // Answers each port change dialog with Apply now or Cancel and counts them; with PORT, Apply now applies that port.
        // The dialog is modal, so a test that opens one waits in it until this answers.
        private sealed class PortChangeDialogs : IDisposable
        {
            private readonly DispatcherTimer _timer = new(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(50) };
            private readonly List<ProxyPortChangeWindow> _opened = new();

            internal PortChangeDialogs(bool applyNow, ushort? port = null)
            {
                _timer.Tick += (_, _) =>
                {
                    foreach (ProxyPortChangeWindow dialog in Application.Current.Windows.OfType<ProxyPortChangeWindow>()
                        .Where(dialog => dialog.IsVisible && !_opened.Contains(dialog)).ToArray())
                    {
                        _opened.Add(dialog);
                        if (applyNow)
                        {
                            if (port.HasValue)
                            {
                                dialog.NewPort.Text = port.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                            }
                            dialog.ApplyButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        }
                        else
                        {
                            dialog.DialogResult = false;
                        }
                    }
                };
                _timer.Start();
            }

            internal int Opened => _opened.Count;

            public void Dispose() => _timer.Stop();
        }

        // An armed run as a toolbar Start makes one, on a queue whose clock the test moves; the test shows each change.
        private sealed class TestRun : IDisposable
        {
            private bool _ended;
            private readonly string _url;

            internal TestRun(
                WebServiceDeviceCaptureController capture, BreakpointStage stage,
                int capacity = BreakpointCoordinator.MaximumQueueCapacity,
                bool requestBeforeAutoResponder = false,
                BreakpointTargetScope scope =
                    BreakpointTargetScope.LoopbackOnly,
                string url = BreakpointsUiTests.Url)
            {
                Capture = capture;
                _url = url;
                BreakpointCheckpointFlags stages = stage switch
                {
                    BreakpointStage.Request =>
                        BreakpointCheckpointFlags.Request,
                    BreakpointStage.MockResponse =>
                        BreakpointCheckpointFlags.MockResponse,
                    _ => BreakpointCheckpointFlags.ForwardedResponse,
                };
                BreakpointPlan plan = requestBeforeAutoResponder
                    ? CompilePlan(
                        url,
                        scope,
                        stages,
                        method: "*")
                    : null;
                capture.ApplyBreakpointConfiguration(
                    plan == null
                        ? new(
                            true,
                            true,
                            BreakpointTarget.Create(
                                url,
                                stage,
                                nameof(url)))
                        : new(true, true, null, plan));
                Queue = plan == null
                    ? new BreakpointCoordinator(
                        capture.Breakpoints.Configuration.Target,
                        capacity,
                        clock: Clock)
                    : new BreakpointCoordinator(plan, capacity, clock: Clock);
                Operator = new BreakpointOperator(Queue, Guid.NewGuid());
                Operator.PublishCaptureIdentity(
                    new BreakpointCaptureIdentity(Guid.NewGuid(), 1));
                capture.Breakpoints.BeginRun(Operator, Endpoint);
                capture.IsRunning = true;
            }

            internal WebServiceDeviceCaptureController Capture { get; }
            internal BreakpointCoordinatorTests.ManualClock Clock { get; } = new();
            internal BreakpointCoordinator Queue { get; }
            internal BreakpointOperator Operator { get; }
            internal ClientRequest LastRequest { get; private set; }
            internal ServerResponse LastResponse { get; private set; }

            // Pauses the request, or at a response stage its response, with a body of BODY bytes, then shows the queue.
            internal Task<BreakpointWaitStatus> Pause(
                int number,
                string method = "GET",
                int body = 3,
                CaptureRowKey row = default,
                string version = "HTTP/1.1",
                int responseStatus = 200)
            {
                bool request = Queue.Stage == BreakpointStage.Request;
                var target = new Uri(_url);
                var paused = new ClientRequest
                {
                    RequestNumber = number,
                    Method = method,
                    Version = version,
                    Path = target.PathAndQuery,
                    BodyBytes = new byte[request ? body : 0],
                    RowKey = row,
                };
                LastRequest = paused;
                ServerResponse response = request
                    ? null
                    : new ServerResponse
                    {
                        Version = "HTTP/1.1",
                        Status = responseStatus.ToString(
                            System.Globalization.CultureInfo.InvariantCulture),
                        StatusDescription = "OK",
                        BodyBytes = new byte[body],
                    };
                LastResponse = response;
                Task<BreakpointWaitStatus> waiting = Queue.PauseAsync(
                    paused,
                    target,
                    CancellationToken.None,
                    response);
                Update();
                return waiting;
            }

            internal void Update() => Capture.Breakpoints.ApplyView(Operator.Snapshot());

            // Ends the pauses whose time the clock says is up, waits for WAITS, then shows the queue.
            internal void Expire(params Task[] waits)
            {
                Clock.FireDueTimers();
                foreach (Task wait in waits)
                {
                    WpfTestHost.Complete(wait, Patience);
                }
                Update();
            }

            public void Dispose()
            {
                if (_ended)
                {
                    return;
                }
                _ended = true;
                WpfTestHost.Complete(Queue.StopAcceptingAndDrainAsync(), Patience);
                WpfTestHost.Complete(Operator.DisposeAsync().AsTask(), Patience);
                Capture.Breakpoints.EndRun(Operator.Generation);
                Capture.IsRunning = false;
            }
        }
    }
}
