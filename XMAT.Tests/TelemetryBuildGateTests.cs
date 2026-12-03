// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Reflection;
using System.Windows.Markup;
using System.Windows.Controls;
using System.Xml.Linq;
using XMAT.Cli;
using XMAT.Operations.Capabilities;
using XMAT.Telemetry;

namespace XMAT.Tests
{
    [Collection(CaptureUiApplicationCollection.Name)]
    public class TelemetryBuildGateTests
    {
#if !XMAT_PRODUCT_TELEMETRY
        [Fact]
        public void DisabledCallsDoNotEvaluateArgumentsOrCreateOperations()
        {
            int calls = 0;
            XmatTelemetryService.Current.Track(CreateEvent(ref calls));
            XmatTelemetryService.Initialize(["--telemetry-sample", "unused"], () => calls++);

            Assert.Equal(0, calls);
            Assert.False(XmatTelemetryService.Current.IsEnabled);
            Assert.Null(XmatTelemetryService.Current.Begin(TelemetryOperationKind.Capture));
        }

        [Fact]
        public void DisabledAssemblyOmitsConsentSamplingAndSdkImplementations()
        {
            var assembly = typeof(XmatTelemetryService).Assembly;
            Assert.Null(assembly.GetType("XMAT.Telemetry.TelemetryConsentStore"));
            Assert.Null(assembly.GetType("XMAT.Telemetry.LocalTelemetrySampleReporter"));
            Assert.Null(assembly.GetType("XMAT.Telemetry.XboxSdkClient"));
            Assert.DoesNotContain(assembly.GetReferencedAssemblies(),
                name => name.Name == "Microsoft.Xbox.Telemetry" || name.Name == "WinRT.Runtime");
        }

        private static TelemetryEvent CreateEvent(ref int calls)
        {
            calls++;
            return new TelemetryEvent(TelemetryEventKind.AppLaunched);
        }
#endif
        [Fact]
        public void ProductMenuAndCatalogMatchTheBuildWithoutChangingOtherEntries()
        {
            CaptureUiApplicationFixture.RunOnApplication(_ =>
            {
                var menu = LoadProductMenu();
                var originalItems = menu.Items.Cast<MenuItem>().ToArray();
                int executions = 0;
                MainWindow.AddTelemetryMenu(menu, (_, _) => executions++);
#if XMAT_PRODUCT_TELEMETRY
                var options = Assert.IsType<MenuItem>(menu.Items[2]);
                Assert.Equal("OptionsMenu", options.Name);
                Assert.Equal(Localization.GetLocalizedString("OPTIONS_MENU"), options.Header);
                var preference = Assert.IsType<MenuItem>(Assert.Single(options.Items.Cast<object>()));
                Assert.Equal(Localization.GetLocalizedString("TELEMETRY_PREFERENCE"), preference.Header);
                Assert.Same(MainWindow.TelemetryPreferenceCommand, preference.Command);
                Assert.True(MainWindow.TelemetryPreferenceCommand.CanExecute(null, menu));
                MainWindow.TelemetryPreferenceCommand.Execute(null, menu);
                Assert.Equal(1, executions);
                Assert.Equal(originalItems, menu.Items.Cast<MenuItem>().Where(item => item != options));
                var capability = Assert.Single(CapabilityRegistry.All, item => item.Id == "privacy.telemetry-consent");
                Assert.Equal([CapabilityKeys.Command("XMAT.MainWindow.TelemetryPreferenceCommand")], capability.GuiEntryPoints);
#else
                Assert.Equal(originalItems, menu.Items.Cast<MenuItem>());
                Assert.Empty(menu.CommandBindings.Cast<object>());
                Assert.Equal(0, executions);
                Assert.Null(typeof(MainWindow).GetField("TelemetryPreferenceCommand", BindingFlags.NonPublic | BindingFlags.Static));
                Assert.Null(typeof(MainWindow).GetMethod("TelemetryPreference_Executed", BindingFlags.NonPublic | BindingFlags.Instance));
                Assert.DoesNotContain(CapabilityRegistry.All, item => item.Id == "privacy.telemetry-consent");
                Assert.DoesNotContain(CapabilityTable.RenderMarkdown(CapabilityRegistry.All), "privacy.telemetry-consent");
#endif
                Assert.DoesNotContain(CliCatalog.Commands().SelectMany(CliCatalog.CapabilitiesOf),
                    item => item.Id == "privacy.telemetry-consent");
            });
        }

        private static Menu LoadProductMenu()
        {
            using var stream = typeof(TelemetryBuildGateTests).Assembly.GetManifestResourceStream("XMAT.Tests.MainWindow.xaml");
            var document = XDocument.Load(stream);
            XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
            var menu = document.Descendants().Single(element => (string)element.Attribute(xaml + "Name") == "MainMenuBar");
            foreach (var attribute in document.Root.Attributes().Where(attribute => attribute.IsNamespaceDeclaration))
            {
                menu.SetAttributeValue(attribute.Name, attribute.Value
                    + (attribute.Value.StartsWith("clr-namespace:", StringComparison.Ordinal) ? ";assembly=XboxMultiplayerAnalysisTool" : ""));
            }
            // Non-telemetry XAML handlers belong to MainWindow; this test loads its menu alone.
            menu.Descendants().Attributes("Click").Remove();
            return Assert.IsType<Menu>(XamlReader.Parse(menu.ToString()));
        }
    }
}
