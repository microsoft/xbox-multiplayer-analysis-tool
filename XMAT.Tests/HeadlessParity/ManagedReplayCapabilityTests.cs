// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using XMAT.Operations.Capabilities;

namespace XMAT.Tests.HeadlessParity
{
    public sealed class ManagedReplayCapabilityTests
    {
        [Fact]
        public void ComposeAndReplayOwnTheGuiActions_AndRouteListingStaysStandalone()
        {
            Capability compose = CapabilityRegistry.All.Single(capability => capability.Id == "request.compose");
            Capability replay = CapabilityRegistry.All.Single(capability => capability.Id == "request.replay");
            Capability routes = CapabilityRegistry.All.Single(
                capability => capability.Id == "request.managed-replay-routes");
            string send = CapabilityKeys.Click(
                "Engines/WebServiceProxy/Windows/RequestComposerWindow.xaml",
                "Send_Click");

            Assert.Contains(send, compose.GuiEntryPoints);
            Assert.Contains(send, replay.GuiEntryPoints);
            Assert.Contains(
                CapabilityKeys.Command("XMAT.WebServiceCapture.WebServiceProxyCommands.Reissue"),
                replay.GuiEntryPoints);
            Assert.Empty(routes.GuiEntryPoints);
            Assert.Null(routes.Operation);
        }
    }
}
