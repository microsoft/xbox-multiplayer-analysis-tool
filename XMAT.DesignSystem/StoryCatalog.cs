// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;

namespace XMAT.DesignSystem
{
    // Pages in the window's order: foundations, components, then patterns (docs/design-system.md).
    internal static class StoryCatalog
    {
        internal static IReadOnlyList<Func<Story>> Pages { get; } = new Func<Story>[]
        {
            () => new ColorStory(),
            () => new StatusStory(),
            () => new ButtonsStory(),
            () => new ToolbarStory(),
            () => new TextInputsStory(),
            () => new ChoicesStory(),
            () => new ChoiceCardsStory(),
            () => new TabsStory(),
            () => new DisclosuresStory(),
            () => new MenusStory(),
            () => new DialogsStory(),
            () => new ProgressBarsStory(),
            () => new ScrollBarsStory(),
            () => new DataVisualizationStory(),
            () => new PausedRequestsStory(),
            () => new IncludeReviewStory(),
        };
    }
}
