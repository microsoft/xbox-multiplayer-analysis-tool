// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

namespace XMAT.DesignSystem
{
    public partial class DialogsStory : Story
    {
        public DialogsStory() => InitializeComponent();

        public static string HarLossyTimingMessage =>
            Localization.GetLocalizedString("HAR_EXPORT_LOSSY_TIMING_CONFIRM", 4);
    }
}
