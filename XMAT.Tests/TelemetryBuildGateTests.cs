// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

#if !XMAT_PRODUCT_TELEMETRY
using XMAT.Telemetry;
using System.Windows.Controls;

namespace XMAT.Tests
{
    [Collection(CaptureUiApplicationCollection.Name)]
    public class TelemetryBuildGateTests
    {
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

        [Fact]
        public void DisabledWindowHasNoTelemetryMenu()
        {
            CaptureUiApplicationFixture.RunOnApplication(_ =>
            {
                var menu = new Menu();
                var options = new MenuItem();
                var preference = new MenuItem();
                var other = new MenuItem();
                options.Items.Add(preference);
                menu.Items.Add(options);
                menu.Items.Add(other);
                MainWindow.ConfigureTelemetryMenu(menu, options, preference);
                Assert.DoesNotContain(options, menu.Items.Cast<object>());
                Assert.Contains(other, menu.Items.Cast<object>());
            });
        }

        private static TelemetryEvent CreateEvent(ref int calls)
        {
            calls++;
            return new TelemetryEvent(TelemetryEventKind.AppLaunched);
        }
    }
}
#else
using System.Windows.Controls;
using XMAT.Telemetry;

namespace XMAT.Tests
{
    [Collection(CaptureUiApplicationCollection.Name)]
    public class TelemetryBuildGateTests
    {
        [Fact]
        public void EnabledBuildIncludesConsentAndTelemetryMenu()
        {
            Assert.NotNull(typeof(XmatTelemetryService).Assembly.GetType("XMAT.Telemetry.TelemetryConsentStore"));
            CaptureUiApplicationFixture.RunOnApplication(_ =>
            {
                var menu = new Menu();
                var options = new MenuItem();
                var preference = new MenuItem();
                options.Items.Add(preference);
                menu.Items.Add(options);
                MainWindow.ConfigureTelemetryMenu(menu, options, preference);
                Assert.Contains(options, menu.Items.Cast<object>());
                Assert.Equal(Localization.GetLocalizedString("TELEMETRY_PREFERENCE"), preference.Header);
            });
        }
    }
}
#endif
