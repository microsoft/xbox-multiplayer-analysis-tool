// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

namespace XMAT.DesignSystem
{
    public partial class ToolbarStory : Story
    {
        public ToolbarStory()
        {
            InitializeComponent();

            string analyze = Text("WEBCAP_ANALYZE");
            ReadyAnalyzeButton.Content = analyze;
            ActionAnalyzeButton.Content = analyze;
            OverflowAnalyzeButton.Content = analyze;

            string clear = Text("WEBCAP_CLEAR");
            ReadyClearButton.Content = clear;
            ActionClearButton.Content = clear;
            OverflowClearButton.Content = clear;

            AutoScrollCheckBox.Content = Text("WEBCAP_AUTOSCROLL");

            string shaping = Text("SHAPING_TITLE");
            InlineShapingButton.Content = shaping;
            WrappedShapingButton.Content = shaping;
            OverflowShapingButton.Content = shaping;
            OverflowProxySetupButton.Content = Text("PROXY_SETUP_DETAILS");
            OverflowGatewayButton.Content = Text("GATEWAY_TITLE");

            string shapingOff = Text("SHAPING_OFF");
            InlineShapingStatus.Text = shapingOff;
            InlineShapingStatus.ToolTip = shapingOff;
            OverflowShapingStatus.Text = shapingOff;
            OverflowShapingStatus.ToolTip = shapingOff;

            string shapingActive = Localization.GetLocalizedString("SHAPING_ACTIVE", 1000, 700, 50, 0);
            WrappedShapingStatus.Text = shapingActive;
            WrappedShapingStatus.ToolTip = shapingActive;

            string breakpointsTip = Text("BREAKPOINTS_INDICATOR_TIP");
            InlineBreakpointStatus.Text = Text("BREAKPOINTS_INDICATOR_ARMED");
            InlineBreakpointStatus.ToolTip = breakpointsTip;
            WrappedBreakpointStatus.Text = Localization.GetLocalizedString("BREAKPOINTS_INDICATOR_PAUSED", 50);
            WrappedBreakpointStatus.ToolTip = breakpointsTip;
            OverflowBreakpointStatus.Text = Localization.GetLocalizedString("BREAKPOINTS_INDICATOR_PAUSED", 1);
            OverflowBreakpointStatus.ToolTip = breakpointsTip;
        }

        private static string Text(string key) => Localization.GetLocalizedString(key);
    }
}
