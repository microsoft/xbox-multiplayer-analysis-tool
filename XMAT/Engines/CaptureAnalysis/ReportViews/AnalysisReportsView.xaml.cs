// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Windows.Automation;
using System.Windows.Controls;

namespace XMAT.XboxLiveCaptureAnalysis
{
    /// <summary>
    /// Interaction logic for AnalysisReportsView.xaml
    /// </summary>
    public partial class AnalysisReportsView : UserControl
    {
        public AnalysisReportsView()
        {
            InitializeComponent();
            SourceStaleBanner.Text = Localization.GetLocalizedString("ANALYSIS_SOURCE_STALE");
            AutomationProperties.SetName(NoteScroll, Localization.GetLocalizedString("ANALYSIS_SESSION_NOTE"));
            SourceStaleBanner.IsVisibleChanged += (_, _) => NoteScroll.ScrollToTop();
            DataContextChanged += (_, _) => NoteScroll.ScrollToTop();
        }
    }
}
