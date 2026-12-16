// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Windows;
using System.Windows.Controls.Primitives;
using XMAT.DesignSystem;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;

namespace XMAT.Tests.DesignSystem
{
    // The Paused requests page shows a capture's real Breakpoints tab, so its examples answer as a capture's tab does.
    [Collection(CaptureUiApplicationCollection.Name)]
    public class PausedRequestsStoryTests
    {
        private readonly CaptureUiApplicationFixture _application;

        public PausedRequestsStoryTests(CaptureUiApplicationFixture application) => _application = application;

        // As a capture does for a paused request without a row.
        [Fact]
        public void ShowRequest_SaysThePageHasNoRowForTheRequest()
        {
            _application.Run(window =>
            {
                window.Resources = StoryPreview.CreateLook();
                StoryPreview.Apply(window.Resources, "Light", null, comfortView: true, windowsHighContrast: false, textScale: 1);
                var story = new PausedRequestsStory();
                WpfTestHost.Show(window, story);
                BreakpointsView pending = story.PendingView;
                Assert.Equal(41, Assert.IsType<BreakpointPauseRow>(pending.PauseGrid.SelectedItem).RequestNumber);
                Assert.True(pending.ShowRequestButton.IsEnabled, "Show request is disabled.");

                pending.ShowRequestButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

                Assert.Equal(BreakpointsPresenter.Text("BREAKPOINTS_SHOW_NO_ROW", 41), pending.NoticeText.Text);
            });
        }
    }
}
