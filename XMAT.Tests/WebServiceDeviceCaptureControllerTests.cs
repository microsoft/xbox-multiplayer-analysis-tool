// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text.Json;
using XMAT.DataAbstractionLayer;
using XMAT.Operations;
using XMAT.Operations.Captures;
using XMAT.Operations.Export;
using XMAT.Operations.Matching;
using XMAT.Operations.Processes;
using XMAT.Scripting;
using XMAT.SharedInterfaces;
using XMAT.Tests.Proxy;
using XMAT.WebServiceCapture;
using XMAT.WebServiceCapture.Models;
using XMAT.WebServiceCapture.Proxy;
using static XboxClient.XboxClientConnection;

namespace XMAT.Tests
{
    [Collection(IsolatedProxyTests.Name)]
    public class WebServiceDeviceCaptureControllerTests
    {
        [Fact]
        public async Task DeferredProxyInitializationAndAnIdleStopDoNotCreateATransport()
        {
            using var database = CaptureInvestigationTestData.WebDatabase();
            var listener = new CaptureDeviceTestData.DeviceListener();
            var creations = 0;
            var pool = new ProxyPortPool();
            var controller = new WebServiceDeviceCaptureController(
                "deferred proxy", DeviceType.GenericProxyDevice, false, pool, proxyFactory: () =>
                {
                    creations++;
                    return listener;
                });
            controller.Initialize(deferPortAllocation: false, deferProxyCreation: true);
            typeof(WebServiceDeviceCaptureController).GetField("_dataTable", BindingFlags.Instance | BindingFlags.NonPublic)
                .SetValue(controller, database.TableByName(WebServiceCaptureMethod.TableName));
            try
            {
                Assert.Equal(0, creations);
                await controller.StopProxyAsync();
                Assert.Equal(0, creations);
                await controller.StartProxyAsync(false);
                Assert.Equal(1, creations);
                Assert.Equal(1, listener.StartCount);
                Assert.NotNull(listener.WebRequestPolicyAsync);
                await controller.StopProxyAsync();
                await controller.StartProxyAsync(false);
                Assert.Equal(1, creations);
                Assert.Equal(2, listener.StartCount);
            }
            finally { await controller.CloseAsync(); }
        }

        [Fact]
        public async Task ImportedShapingIsVisibleButNeverActivated()
        {
            var recorded = new NetworkShapingController();
            recorded.Apply(NetworkShapingProfile.Preset("min"));
            var controller = CreateController(new PreferencesModel());
            controller.ImportedShaping = NetworkShapingMetadata.From(recorded, 1800);
            Assert.Equal(NetworkShapingMode.Off, controller.Shaping.Current.Mode);
            Assert.Equal(120, controller.BodyTimeoutSeconds);
            Assert.Equal(Localization.GetLocalizedString("SHAPING_RECORDED"), controller.ShapingStatusText);
            Assert.True((await controller.ConfigureShapingAsync(NetworkShapingProfile.Off, 120)).Succeeded);
            Assert.NotNull(controller.RecordedShaping);
            Assert.Equal(NetworkShapingMode.Off, controller.Shaping.Current.Mode);
        }

        [Fact]
        public async Task ClearingCaptureDropsOldHistoryButPreservesTheCurrentCondition()
        {
            var controller = CreateController(new PreferencesModel());
            await controller.ConfigureShapingAsync(NetworkShapingProfile.Preset("min"), 120);
            controller.ImportedShaping = controller.RecordedShaping;
            await controller.ConfigureShapingAsync(NetworkShapingProfile.Off, 120);
            controller.ClearAllCaptures();
            Assert.Null(controller.ImportedShaping);
            Assert.Null(controller.RecordedShaping);
            await controller.ConfigureShapingAsync(NetworkShapingProfile.Preset("avg"), 120);
            controller.ClearAllCaptures();
            Assert.Equal(NetworkShapingProfile.Preset("avg"), controller.Shaping.Current);
            Assert.Single(Assert.Single(controller.RecordedShaping.Traces).Changes);
        }

        [Fact]
        public async Task ReplacingCapturedRowsDropsTheOutgoingShapingHistory()
        {
            var controller = CreateController(new PreferencesModel());
            await controller.ConfigureShapingAsync(NetworkShapingProfile.Preset("min"), 120);
            await controller.ConfigureShapingAsync(NetworkShapingProfile.Off, 120);
            Assert.NotNull(controller.RecordedShaping);
            controller.ReplaceShapingHistory(null);
            Assert.Null(controller.RecordedShaping);
            Assert.Equal(NetworkShapingMode.Off, controller.Shaping.Current.Mode);
        }

        [Fact]
        public async Task ChangingTheDeadlineKeepsCompletedTrafficUnderItsOriginalDeadline()
        {
            var controller = CreateController(new PreferencesModel());
            Assert.True((await controller.ConfigureShapingAsync(NetworkShapingProfile.Off, 60)).Succeeded);
            Assert.True((await controller.ConfigureShapingAsync(NetworkShapingProfile.Off, 120)).Succeeded);
            Assert.Equal(60, Assert.Single(controller.RecordedShaping.Traces).BodyTimeoutSeconds);

            await controller.ConfigureShapingAsync(NetworkShapingProfile.Preset("min"), 120);
            Assert.True((await controller.ConfigureShapingAsync(NetworkShapingProfile.Preset("min"), 300)).Succeeded);
            Assert.Equal(new[] { 60, 120, 300 }, controller.RecordedShaping.Traces.Select(trace => trace.BodyTimeoutSeconds));
            Assert.Equal(NetworkShapingMode.Shape, controller.RecordedShaping.Traces[1].Changes[^1].Profile.Mode);

            controller.ClearAllCaptures();
            Assert.Equal(300, Assert.Single(controller.RecordedShaping.Traces).BodyTimeoutSeconds);
        }

        [Fact]
        public async Task DeadlineChangesStopBeforeTheSavedTraceLimit()
        {
            var recorded = new NetworkShapingController();
            recorded.Apply(NetworkShapingProfile.Preset("min"));
            NetworkShapingTrace trace = Assert.Single(NetworkShapingMetadata.From(recorded, 120).Traces);
            var controller = CreateController(new PreferencesModel());
            controller.ImportedShaping = new NetworkShapingMetadata(
                1, Enumerable.Repeat(trace, NetworkShapingMetadata.MaximumTraces - 1).ToArray());
            Assert.True((await controller.ConfigureShapingAsync(NetworkShapingProfile.Off, 60)).Succeeded);

            var full = await controller.ConfigureShapingAsync(NetworkShapingProfile.Off, 120);

            Assert.False(full.Succeeded);
            Assert.Equal(SetNetworkShapingOperation.HistoryFullCode, Assert.Single(full.Diagnostics).Code);
            Assert.Equal(60, controller.BodyTimeoutSeconds);
            Assert.Equal(
                NetworkShapingMetadata.MaximumTraces,
                NetworkShapingMetadata.Parse(NetworkShapingMetadata.Serialize(controller.RecordedShaping)).Traces.Count);
        }

        [Fact]
        public async Task ImportsIntoAWritableTabLeaveRoomToDisconnectAndTurnOff()
        {
            static NetworkShapingMetadata History(int traces, int changesPerTrace = 1)
            {
                var trace = new NetworkShapingTrace(120, Enumerable.Range(1, changesPerTrace)
                    .Select(sequence => new NetworkShapingChange(
                        sequence, DateTimeOffset.UnixEpoch, NetworkShapingProfile.Preset("min")))
                    .ToArray());
                return new NetworkShapingMetadata(1, Enumerable.Repeat(trace, traces).ToArray());
            }
            // The live trace restarts at the current condition, then Disconnect and Off must still fit.
            int changeRoom = NetworkShapingMetadata.MaximumChanges - 3;
            foreach ((NetworkShapingMetadata fits, NetworkShapingMetadata full) in new[]
            {
                (History(NetworkShapingMetadata.MaximumTraces - 1), History(NetworkShapingMetadata.MaximumTraces)),
                (History(1, changeRoom), History(1, changeRoom + 1)),
            })
            {
                CreateController(new PreferencesModel(), readOnly: true).EnsureRoomForImportedShaping(full);
                var controller = CreateController(new PreferencesModel());
                Assert.True((await controller.ConfigureShapingAsync(NetworkShapingProfile.Preset("min"), 120)).Succeeded);
                Assert.Throws<InvalidDataException>(() => controller.EnsureRoomForImportedShaping(full));

                controller.EnsureRoomForImportedShaping(fits);
                controller.ReplaceShapingHistory(fits);

                Assert.True((await controller.ConfigureShapingAsync(NetworkShapingProfile.Preset("disconnect"), 120)).Succeeded);
                Assert.True((await controller.ConfigureShapingAsync(NetworkShapingProfile.Off, 120)).Succeeded);
                Assert.NotNull(NetworkShapingMetadata.Parse(NetworkShapingMetadata.Serialize(controller.RecordedShaping)));
            }
        }

        [Fact]
        public async Task LiveShapingIsStoredInTheDeviceRowAsExactJson()
        {
            using var database = new SqLtDatabase();
            database.Initialize();
            IDataTable devices = database.CreateTable(
                "CaptureDevices",
                new Field<long>("DeviceType"),
                new Field<string>("DeviceName"),
                new Field<long>("CaptureType"),
                new Field<string>(NetworkShapingMetadata.DeviceField));
            long row = devices.AddRow((long)DeviceType.XboxConsole, "test-console", (long)CaptureType.WebProxy, string.Empty);
            var controller = CreateController(new PreferencesModel());
            XMAT.Models.CaptureAppModel.RecordShapingIn(devices, row, controller);

            Assert.True((await controller.ConfigureShapingAsync(NetworkShapingProfile.Preset("min"), 60)).Succeeded);

            string stored = devices.Subset(NetworkShapingMetadata.DeviceField)
                .DataRecordsFrom(row, 1).Single().Str(NetworkShapingMetadata.DeviceField);
            Assert.Equal(NetworkShapingMetadata.Serialize(controller.RecordedShaping), stored);
            Assert.NotNull(NetworkShapingMetadata.Parse(stored));
        }

        [Fact]
        public async Task CanCloseAsync_WithPromptDisabled_SkipsProxyCheckAndPrompt()
        {
            var preferences = new PreferencesModel { PromptToDisableOnClose = false };
            var controller = CreateController(preferences);
            var operations = new CloseOperations();

            Assert.True(await operations.CanCloseAsync(controller));
            Assert.Equal(0, operations.ProxyCheckCount);
            Assert.Equal(0, operations.PromptCount);
            Assert.Equal(0, operations.DisableCount);
        }

        [Fact]
        public async Task CanCloseAsync_WithReadOnlyCapture_SkipsProxyCheckAndPrompt()
        {
            var controller = CreateController(new PreferencesModel(), readOnly: true);
            var operations = new CloseOperations();

            Assert.True(await operations.CanCloseAsync(controller));
            Assert.Equal(0, operations.ProxyCheckCount);
            Assert.Equal(0, operations.PromptCount);
            Assert.Equal(0, operations.DisableCount);
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task CanCloseAsync_UsesCurrentPreferenceForExistingController(bool initialValue, bool updatedValue)
        {
            var preferences = new PreferencesModel { PromptToDisableOnClose = initialValue };
            var controller = CreateController(preferences);
            var operations = new CloseOperations();

            preferences.PromptToDisableOnClose = updatedValue;

            Assert.True(await operations.CanCloseAsync(controller));
            Assert.Equal(updatedValue ? 1 : 0, operations.ProxyCheckCount);
            Assert.Equal(updatedValue ? 1 : 0, operations.PromptCount);
            Assert.Equal(0, operations.DisableCount);
        }

        [Theory]
        [InlineData(true, false)]
        [InlineData(false, true)]
        public async Task CanCloseAsync_IgnoresLegacyDevicePreference(bool globalValue, bool legacyValue)
        {
            var preferences = new PreferencesModel { PromptToDisableOnClose = globalValue };
            var controller = CreateController(preferences);
            var serializedParameters = JsonSerializer.SerializeToElement(new
            {
                Port = (ushort)8080,
                PromptToDisableOnClose = legacyValue
            });
            ((ICaptureMethodParameters)controller.Parameters).DeserializeFrom(serializedParameters);
            var operations = new CloseOperations();

            Assert.True(await operations.CanCloseAsync(controller));
            Assert.Equal((ushort)8080, controller.Port);
            Assert.Equal(globalValue ? 1 : 0, operations.PromptCount);
            Assert.Equal(0, operations.DisableCount);
        }

        [Fact]
        public void GatewaySettings_MissingIsDirectAndInvalidPresentValuesNeverBecomeDirect()
        {
            WebServiceDeviceCaptureController legacy = CreateController(new PreferencesModel());
            Assert.IsType<DirectGatewayConfiguration>(legacy.GatewayConfiguration);

            WebServiceDeviceCaptureController invalid = CreateController(new PreferencesModel());
            ((ICaptureMethodParameters)invalid.Parameters).DeserializeFrom(JsonSerializer.SerializeToElement(new
            {
                Port = (ushort)8080,
                GatewayMode = "Upstream",
                GatewayEndpoint = "http://127.1:8080",
                GatewayAuthentication = "None",
                GatewayConnectTimeoutSeconds = 15,
            }));

            Assert.Null(invalid.GatewayConfiguration);
            Assert.Equal(GatewayConfigurationFailure.InvalidEndpoint, invalid.GatewayConfigurationError);
            Assert.False(invalid.UsesUpstreamGateway);
        }

        [Fact]
        public void GatewaySettings_ValidUpstreamRoundTripsAndDisablesManagedRoutesAndBreakpoints()
        {
            WebServiceDeviceCaptureController controller = CreateController(
                new PreferencesModel(),
                deviceType: DeviceType.GenericProxyDevice);
            Assert.True(UpstreamGatewayConfiguration.TryCreate(
                "https://gateway.test:8443",
                GatewayAuthenticationKind.Basic,
                Guid.Parse("73c4c9f3-6dd1-4ad4-a275-4c1ab81aef17"),
                20,
                out UpstreamGatewayConfiguration configuration,
                out _));

            controller.SetGatewayConfiguration(configuration);
            JsonElement serialized = JsonSerializer.SerializeToElement(controller.Parameters);

            Assert.Equal("Upstream", serialized.GetProperty("GatewayMode").GetString());
            Assert.Equal("https://gateway.test:8443", serialized.GetProperty("GatewayEndpoint").GetString());
            Assert.Equal(20, serialized.GetProperty("GatewayConnectTimeoutSeconds").GetInt32());
            Assert.True(controller.UsesUpstreamGateway);
            Assert.True(controller.SupportsBreakpoints);
            Assert.False(controller.CanArmBreakpoints);
            Assert.Null(controller.AcquireManagedReplayRoute());
            Assert.False(controller.TryGetManagedReplayRoute(out _));
        }

        [Fact]
        public async Task GatewayAllowsOnlyAnExplicitlyAppliedAnyHttpOriginPlan()
        {
            Assert.True(UpstreamGatewayConfiguration.TryCreate(
                "https://gateway.test:8443",
                GatewayAuthenticationKind.None,
                null,
                20,
                out UpstreamGatewayConfiguration gateway,
                out _));
            BreakpointPlan anyOrigin = await Plan(
                BreakpointTargetScope.AnyHttpOrigin,
                "https://api.example.test/items?mode=full");
            BreakpointPlan loopbackOnly = await Plan(
                BreakpointTargetScope.LoopbackOnly,
                "http://127.0.0.1/items?mode=full");

            WebServiceDeviceCaptureController allowed = CreateController(
                new PreferencesModel(),
                deviceType: DeviceType.GenericProxyDevice);
            allowed.SetGatewayConfiguration(gateway);
            allowed.ApplyBreakpointConfiguration(new(
                LocalTestCapture: true,
                PauseEnabled: true,
                Target: null,
                Plan: anyOrigin));
            Assert.True(allowed.CanArmBreakpoints);

            WebServiceDeviceCaptureController refused = CreateController(
                new PreferencesModel(),
                deviceType: DeviceType.GenericProxyDevice);
            refused.SetGatewayConfiguration(gateway);
            CapturePrerequisiteException loopbackFailure = Assert.Throws<CapturePrerequisiteException>(() =>
                refused.ApplyBreakpointConfiguration(new(
                    LocalTestCapture: true,
                    PauseEnabled: true,
                    Target: null,
                    Plan: loopbackOnly)));
            Assert.Equal(CaptureOperationFailure.BreakpointsUnavailable, loopbackFailure.Failure);
            CapturePrerequisiteException legacyFailure = Assert.Throws<CapturePrerequisiteException>(() =>
                refused.ApplyBreakpointConfiguration(new(
                    true,
                    true,
                    BreakpointTarget.Create("http://127.0.0.1/legacy", BreakpointStage.Request, "url"))));
            Assert.Equal(CaptureOperationFailure.BreakpointsUnavailable, legacyFailure.Failure);

            static async Task<BreakpointPlan> Plan(BreakpointTargetScope scope, string pattern)
            {
                var spec = new BreakpointPlanSpec(
                    1,
                    scope,
                    new(
                        new(pattern, "GET", HttpRequestMatchMode.Exact, HttpRequestMatchComparison.Native),
                        BreakpointCheckpointFlags.Request | BreakpointCheckpointFlags.ForwardedResponse));
                OperationResult<BreakpointPlan> result = await new CompileBreakpointPlanOperation().ExecuteAsync(
                    spec,
                    OperationContext.None,
                    CancellationToken.None);
                Assert.True(result.Succeeded);
                return result.Value;
            }
        }

        [Fact]
        public void GatewaySettings_MalformedJsonStaysInvalidInsteadOfBreakingSettingsLoad()
        {
            WebServiceDeviceCaptureController controller = CreateController(new PreferencesModel());

            ((ICaptureMethodParameters)controller.Parameters).DeserializeFrom(JsonSerializer.SerializeToElement(new
            {
                Port = (ushort)8080,
                GatewayMode = 7,
                GatewayEndpoint = new { host = "gateway.test" },
                GatewayConnectTimeoutSeconds = "15",
            }));

            Assert.Null(controller.GatewayConfiguration);
            Assert.Equal(GatewayConfigurationFailure.InvalidMode, controller.GatewayConfigurationError);
        }

        [Theory]
        [InlineData(EProxyEnabledCheckResult.ProxyDisabled)]
        [InlineData(EProxyEnabledCheckResult.ConsoleUnreachable)]
        [InlineData(EProxyEnabledCheckResult.DeviceIsXbox_NoGDKX)]
        [InlineData(EProxyEnabledCheckResult.ProxyingGenericDevice)]
        public async Task CanCloseAsync_WithoutEnabledProxy_DoesNotPrompt(EProxyEnabledCheckResult proxyState)
        {
            var controller = CreateController(new PreferencesModel());
            var operations = new CloseOperations { ProxyState = proxyState };

            Assert.True(await operations.CanCloseAsync(controller));
            Assert.Equal(1, operations.ProxyCheckCount);
            Assert.Equal(0, operations.PromptCount);
            Assert.Equal(0, operations.DisableCount);
        }

        [Fact]
        public async Task CanCloseAsync_WhenConfirmed_DisablesProxy()
        {
            var controller = CreateController(new PreferencesModel());
            var operations = new CloseOperations { Confirmation = true };

            Assert.True(await operations.CanCloseAsync(controller));
            Assert.Equal(1, operations.ProxyCheckCount);
            Assert.Equal(1, operations.PromptCount);
            Assert.Equal(1, operations.DisableCount);
        }

        [Theory]
        [InlineData(DeviceType.LocalPC, "foreign.example", 8080)]
        [InlineData(DeviceType.LocalPC, "proxy.example", 8081)]
        [InlineData(DeviceType.XboxConsole, "foreign.example", 8080)]
        [InlineData(DeviceType.XboxConsole, "proxy.example", 8081)]
        public async Task CanCloseAsync_ForeignEndpoint_DoesNotPromptOrDisable(
            DeviceType deviceType, string host, int port)
        {
            var controller = CreateController(new PreferencesModel(), deviceType: deviceType,
                configuration: new(ProxyConfigurationState.Enabled, new(host, (ushort)port)));
            var operations = new CloseOperations { Confirmation = true };

            Assert.True(await operations.CanCloseAsync(controller));

            Assert.Equal(1, operations.ProxyCheckCount);
            Assert.Equal(0, operations.PromptCount);
            Assert.Equal(0, operations.DisableCount);
        }

        [Theory]
        [InlineData((int)ProxyConfigurationState.Disabled)]
        [InlineData((int)ProxyConfigurationState.Unknown)]
        [InlineData((int)ProxyConfigurationState.Unreachable)]
        public async Task CanCloseAsync_EndpointNoLongerKnownEnabled_DoesNotPromptOrDisable(int state)
        {
            var controller = CreateController(new PreferencesModel(),
                configuration: new((ProxyConfigurationState)state));
            var operations = new CloseOperations { Confirmation = true };

            Assert.True(await operations.CanCloseAsync(controller));

            Assert.Equal(0, operations.PromptCount);
            Assert.Equal(0, operations.DisableCount);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(null)]
        public async Task CanCloseAsync_WhenDeclinedOrDismissed_LeavesProxyEnabled(bool? confirmation)
        {
            var controller = CreateController(new PreferencesModel());
            var operations = new CloseOperations { Confirmation = confirmation };

            Assert.True(await operations.CanCloseAsync(controller));
            Assert.Equal(1, operations.PromptCount);
            Assert.Equal(0, operations.DisableCount);
        }

        [Fact]
        public async Task CanCloseAsync_PreferenceEditedInPromptAppliesToNextClose()
        {
            var preferences = new PreferencesModel();
            var controller = CreateController(preferences);
            var operations = new CloseOperations();

            Assert.True(await controller.CanCloseAsync(
                operations.CheckProxyEnabledAsync,
                () =>
                {
                    preferences.PromptToDisableOnClose = false;
                    return false;
                },
                operations.DisableProxyAsync));

            Assert.True(await operations.CanCloseAsync(controller));
            Assert.Equal(1, operations.ProxyCheckCount);
            Assert.Equal(0, operations.PromptCount);
            Assert.Equal(0, operations.DisableCount);
        }

        [Fact]
        public async Task CanCloseAsync_WaitsForProxyToBeDisabled()
        {
            var controller = CreateController(new PreferencesModel());
            var operations = new CloseOperations { Confirmation = true };
            var disabled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            var closeTask = controller.CanCloseAsync(
                operations.CheckProxyEnabledAsync,
                operations.ConfirmDisableProxy,
                () => disabled.Task);

            Assert.False(closeTask.IsCompleted);
            Assert.Equal(1, operations.PromptCount);

            disabled.SetResult();

            Assert.True(await closeTask);
        }

        [Fact]
        public async Task CanCloseAsync_PropagatesProxyCheckErrors()
        {
            var controller = CreateController(new PreferencesModel());
            var operations = new CloseOperations();
            var expected = new InvalidOperationException("Proxy check failed.");

            var actual = await Assert.ThrowsAsync<InvalidOperationException>(() => controller.CanCloseAsync(
                () => Task.FromException<EProxyEnabledCheckResult>(expected),
                operations.ConfirmDisableProxy,
                operations.DisableProxyAsync));

            Assert.Same(expected, actual);
            Assert.Equal(0, operations.PromptCount);
            Assert.Equal(0, operations.DisableCount);
        }

        [Theory]
        [InlineData((int)ProxyConfigurationState.Disabled)]
        [InlineData((int)ProxyConfigurationState.Enabled)]
        [InlineData((int)ProxyConfigurationState.Unknown)]
        public async Task DisableProxying_LocalPcDelegatesEndpointClassificationToRecovery(
            int configurationState)
        {
            var state = (ProxyConfigurationState)configurationState;
            var configuration = state == ProxyConfigurationState.Enabled
                ? new ProxyConfiguration(
                    ProxyConfigurationState.Enabled,
                    new ProxyEndpoint("foreign.example", 3128))
                : new ProxyConfiguration(state);
            var device = new TestDeviceConfiguration(configuration);
            var controller = CreateController(
                new PreferencesModel(),
                deviceType: DeviceType.LocalPC,
                deviceConfiguration: device);

            Assert.True(await controller.DisableProxying(
                _ => throw new InvalidOperationException("Local PC must not prompt.")));

            Assert.Equal(0, device.ReadCount);
            Assert.Equal(0, device.ParameterlessDisableCount);
            Assert.Equal(1, device.EndpointDisableCount);
            Assert.Equal(new ProxyEndpoint("127.0.0.1", 8080), device.DisabledEndpoint);
            Assert.Equal(
                Localization.GetLocalizedString("PROXY_DISABLE_CONFIRMED"),
                controller.PortStatus);
        }

        [Fact]
        public async Task DisableProxying_LocalPcFailureSetsStatusAndRethrows()
        {
            var expected = new InvalidOperationException("Recovery disable failed.");
            var device = new TestDeviceConfiguration(
                new ProxyConfiguration(ProxyConfigurationState.Unknown))
            {
                EndpointDisableFailure = expected
            };
            var controller = CreateController(
                new PreferencesModel(),
                deviceType: DeviceType.LocalPC,
                deviceConfiguration: device);

            var actual = await Assert.ThrowsAsync<InvalidOperationException>(
                () => controller.DisableProxying(_ => true));

            Assert.Same(expected, actual);
            Assert.Equal(0, device.ReadCount);
            Assert.Equal(0, device.ParameterlessDisableCount);
            Assert.Equal(1, device.EndpointDisableCount);
            Assert.Equal(
                Localization.GetLocalizedString("PROXY_DISABLE_FAILED"),
                controller.PortStatus);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task EnableDeviceProxyingOrRollBackAsync_DeviceSetupFailure_StopsListener(bool throws)
        {
            ushort port = (ushort)ProxyTestHarness.GetAvailableProxyPort();

            var controller = new WebServiceDeviceCaptureController("rollback-test", DeviceType.XboxConsole, false)
            {
                Port = port
            };
            var proxy = new WebServiceProxy();
            typeof(WebServiceDeviceCaptureController)
                .GetField("_webProxy", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .SetValue(controller, proxy);

            await controller.StartProxyAsync(false);
            Assert.True(await CanConnectAsync(port));

            Func<Task<bool>> enable = throws
                ? () => throw new InvalidOperationException("device setup failed")
                : () => Task.FromResult(false);
            if (throws)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(
                    () => controller.EnableDeviceProxyingOrRollBackAsync(enable));
            }
            else
            {
                await controller.EnableDeviceProxyingOrRollBackAsync(enable);
            }

            Assert.False(await CanConnectAsync(port));
            Assert.False(controller.IsRunning);
            Assert.Equal(Localization.GetLocalizedString("PROXY_ENABLE_FAILED"), controller.PortStatus);
        }

        [Fact]
        public async Task EnableDeviceProxyingOrRollBackAsync_XboxFailureStopsWithoutProbe()
        {
            ushort port = (ushort)ProxyTestHarness.GetAvailableProxyPort();
            var device = new TestDeviceConfiguration(
                new ProxyConfiguration(ProxyConfigurationState.Unknown));
            var controller = new WebServiceDeviceCaptureController(
                "xbox-fallback", DeviceType.XboxConsole, false, new ProxyPortPool(), device)
            {
                Port = port
            };
            SetProxy(controller, new WebServiceProxy());
            var expected = new IOException("Xbox enable failed.");
            try
            {
                await controller.StartProxyAsync(false);
                Assert.True(await CanConnectAsync(port));

                var actual = await Assert.ThrowsAsync<IOException>(
                    () => controller.EnableDeviceProxyingOrRollBackAsync(
                        () => Task.FromException<bool>(expected)));

                Assert.Same(expected, actual);
                Assert.Equal(0, device.ReadCount);
                Assert.False(controller.IsRunning);
                Assert.False(await CanConnectAsync(port));
                Assert.Equal(
                    Localization.GetLocalizedString("PROXY_ENABLE_FAILED"),
                    controller.PortStatus);
            }
            finally
            {
                if (controller.IsRunning)
                {
                    await controller.CloseAsync();
                }
            }
        }

        [Fact]
        public async Task EnableDeviceProxyingOrRollBackAsync_DeviceNeutralUncertaintyKeepsListener()
        {
            var device = new TestDeviceConfiguration(
                new ProxyConfiguration(ProxyConfigurationState.Unknown));
            var (controller, port) = await StartLocalPcControllerAsync(device);
            var inner = new IOException("Windows proxy write may have succeeded.");
            var expected = new ProxyActivationUncertainException(
                "Windows proxy setup is uncertain.",
                inner);
            try
            {
                var actual = await Assert.ThrowsAsync<ProxyActivationUncertainException>(
                    () => controller.EnableDeviceProxyingOrRollBackAsync(
                        () => throw expected));

                Assert.Same(expected, actual);
                Assert.Same(inner, actual.InnerException);
                Assert.True(controller.IsRunning);
                Assert.True(await CanConnectAsync(port));
                Assert.Equal(expected.Message, controller.PortStatus);
                Assert.Equal(0, device.ReadCount);
            }
            finally
            {
                await controller.CloseAsync();
            }
        }

        [Theory]
        [InlineData((int)ProxyConfigurationState.Disabled, null, true, null, null, false)]
        [InlineData((int)ProxyConfigurationState.Unknown, null, true, null, null, true)]
        [InlineData((int)ProxyConfigurationState.Unreachable, null, true, null, null, true)]
        [InlineData((int)ProxyConfigurationState.Enabled, null, true, null, null, true)]
        [InlineData((int)ProxyConfigurationState.Enabled, "127.0.0.1", true, null, null, true)]
        [InlineData((int)ProxyConfigurationState.Enabled, "192.0.2.10", true, null, "192.0.2.10", true)]
        [InlineData((int)ProxyConfigurationState.Enabled, "::ffff:192.0.2.10", true, null, "192.0.2.10", true)]
        [InlineData((int)ProxyConfigurationState.Enabled, "198.51.100.20", true, "198.51.100.20", null, true)]
        [InlineData((int)ProxyConfigurationState.Enabled, "unresolved.example", true, null, null, true)]
        [InlineData((int)ProxyConfigurationState.Enabled, "198.51.100.20", true, null, null, false)]
        [InlineData((int)ProxyConfigurationState.Enabled, "127.0.0.1", false, null, null, false)]
        public async Task EnableDeviceProxyingOrRollBackAsync_LocalPcClassifiesListenerUse(
            int stateValue,
            string host,
            bool samePort,
            string proxyHost,
            string localAddress,
            bool retainListener)
        {
            ProxyConfiguration configuration = (ProxyConfigurationState)stateValue ==
                ProxyConfigurationState.Enabled
                ? new ProxyConfiguration(
                    ProxyConfigurationState.Enabled,
                    host == null ? null : new ProxyEndpoint(host, 1))
                : new ProxyConfiguration((ProxyConfigurationState)stateValue);
            var device = new TestDeviceConfiguration(configuration);
            IEnumerable<IPAddress> Addresses() => localAddress == null
                ? Array.Empty<IPAddress>()
                : new[] { IPAddress.Parse(localAddress) };
            var (controller, port) = await StartLocalPcControllerAsync(
                device,
                Addresses,
                proxyHost);
            if (configuration.Endpoint != null)
            {
                configuration = configuration with
                {
                    Endpoint = configuration.Endpoint with
                    {
                        Port = samePort ? port : (ushort)(port == UInt16.MaxValue ? port - 1 : port + 1)
                    }
                };
                device.Configuration = configuration;
            }
            var expected = new InvalidOperationException("Local PC enable failed.");
            try
            {
                var actual = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => controller.EnableDeviceProxyingOrRollBackAsync(
                        () => Task.FromException<bool>(expected)));

                Assert.Same(expected, actual);
                Assert.Equal(1, device.ReadCount);
                Assert.Equal(retainListener, controller.IsRunning);
                Assert.Equal(retainListener, await CanConnectAsync(port));
                Assert.Equal(
                    Localization.GetLocalizedString(
                        retainListener
                            ? "PROXY_ENABLE_LISTENER_KEPT"
                            : "PROXY_ENABLE_FAILED"),
                    controller.PortStatus);
            }
            finally
            {
                if (controller.IsRunning)
                {
                    await controller.CloseAsync();
                }
            }
        }

        [Theory]
        [InlineData("timeout")]
        [InlineData("io")]
        [InlineData("ownership")]
        [InlineData("win32")]
        [InlineData("recovery")]
        [InlineData("false")]
        public async Task EnableDeviceProxyingOrRollBackAsync_LocalPcRetainsForRepresentativeFailures(
            string failureKind)
        {
            var device = new TestDeviceConfiguration(
                new ProxyConfiguration(ProxyConfigurationState.Unknown));
            var (controller, port) = await StartLocalPcControllerAsync(device);
            Exception expected = failureKind switch
            {
                "timeout" => new TimeoutException("Enable timed out."),
                "io" => new IOException("Settings could not be read."),
                "ownership" => new InvalidOperationException("Another process owns the lease."),
                "win32" => new Win32Exception(5, "Access denied."),
                "recovery" => new ProxyRecoveryException("Recovery guidance.", new IOException("Recovery failed.")),
                _ => null
            };
            try
            {
                if (expected == null)
                {
                    await controller.EnableDeviceProxyingOrRollBackAsync(
                        () => Task.FromResult(false));
                }
                else
                {
                    Exception actual = await Record.ExceptionAsync(
                        () => controller.EnableDeviceProxyingOrRollBackAsync(
                            () => Task.FromException<bool>(expected)));
                    Assert.Same(expected, actual);
                }

                Assert.Equal(1, device.ReadCount);
                Assert.True(controller.IsRunning);
                Assert.True(await CanConnectAsync(port));
                Assert.Equal(
                    Localization.GetLocalizedString("PROXY_ENABLE_LISTENER_KEPT"),
                    controller.PortStatus);
            }
            finally
            {
                await controller.CloseAsync();
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task EnableDeviceProxyingOrRollBackAsync_LocalPcProbeFailureRetainsListener(
            bool addressFailure)
        {
            var device = new TestDeviceConfiguration(
                new ProxyConfiguration(
                    ProxyConfigurationState.Enabled,
                    new ProxyEndpoint("198.51.100.20", 1)));
            if (!addressFailure)
            {
                device.ReadAsyncOverride = () =>
                    Task.FromException<ProxyConfiguration>(
                        new IOException("Probe read failed."));
            }
            IEnumerable<IPAddress> Addresses() => addressFailure
                ? throw new IOException("Address enumeration failed.")
                : Array.Empty<IPAddress>();
            var (controller, port) = await StartLocalPcControllerAsync(
                device,
                Addresses);
            device.Configuration = device.Configuration with
            {
                Endpoint = device.Configuration.Endpoint with { Port = port }
            };
            var expected = new IOException("Enable failed.");
            try
            {
                var actual = await Assert.ThrowsAsync<IOException>(
                    () => controller.EnableDeviceProxyingOrRollBackAsync(
                        () => Task.FromException<bool>(expected)));

                Assert.Same(expected, actual);
                Assert.Equal(1, device.ReadCount);
                Assert.True(controller.IsRunning);
                Assert.True(await CanConnectAsync(port));
                Assert.Equal(
                    Localization.GetLocalizedString("PROXY_ENABLE_LISTENER_KEPT"),
                    controller.PortStatus);
            }
            finally
            {
                await controller.CloseAsync();
            }
        }

        [Fact]
        public async Task EnableDeviceProxyingOrRollBackAsync_LocalPcProbeTimeoutIgnoresLateResult()
        {
            var probe = new TaskCompletionSource<ProxyConfiguration>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var device = new TestDeviceConfiguration(
                new ProxyConfiguration(ProxyConfigurationState.Unknown))
            {
                ReadAsyncOverride = () => probe.Task
            };
            var (controller, port) = await StartLocalPcControllerAsync(
                device,
                enableFailureProbeTimeout: TimeSpan.FromMilliseconds(100));
            var expected = new IOException("Enable failed.");
            var stopwatch = Stopwatch.StartNew();
            try
            {
                var actual = await Assert.ThrowsAsync<IOException>(
                    () => controller.EnableDeviceProxyingOrRollBackAsync(
                        () => Task.FromException<bool>(expected)));
                stopwatch.Stop();

                Assert.Same(expected, actual);
                Assert.Equal(1, device.ReadCount);
                Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2));
                Assert.True(controller.IsRunning);
                Assert.True(await CanConnectAsync(port));
                Assert.Equal(
                    Localization.GetLocalizedString("PROXY_ENABLE_LISTENER_KEPT"),
                    controller.PortStatus);

                probe.SetResult(new ProxyConfiguration(
                    ProxyConfigurationState.Disabled));
                await Task.Delay(200);

                Assert.True(controller.IsRunning);
                Assert.True(await CanConnectAsync(port));
                Assert.Equal(
                    Localization.GetLocalizedString("PROXY_ENABLE_LISTENER_KEPT"),
                    controller.PortStatus);
            }
            finally
            {
                await controller.CloseAsync();
            }
        }

        [Fact]
        public async Task EnableDeviceProxyingOrRollBackAsync_LocalPcAddressEnumerationTimeoutRetainsListener()
        {
            var addressStarted = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseAddressEnumeration = new TaskCompletionSource(
                TaskCreationOptions.RunContinuationsAsynchronously);
            IEnumerable<IPAddress> Addresses()
            {
                addressStarted.TrySetResult();
                releaseAddressEnumeration.Task.GetAwaiter().GetResult();
                return Array.Empty<IPAddress>();
            }
            var device = new TestDeviceConfiguration(
                new ProxyConfiguration(
                    ProxyConfigurationState.Enabled,
                    new ProxyEndpoint("198.51.100.20", 1)));
            var (controller, port) = await StartLocalPcControllerAsync(
                device,
                Addresses,
                enableFailureProbeTimeout: TimeSpan.FromMilliseconds(500));
            device.Configuration = device.Configuration with
            {
                Endpoint = device.Configuration.Endpoint with { Port = port }
            };
            var expected = new IOException("Enable failed.");
            try
            {
                var stopwatch = Stopwatch.StartNew();
                Task<Exception> failure = Record.ExceptionAsync(
                    () => controller.EnableDeviceProxyingOrRollBackAsync(
                        () => Task.FromException<bool>(expected)));
                await addressStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
                Exception actual = await failure.WaitAsync(TimeSpan.FromSeconds(2));
                stopwatch.Stop();

                Assert.Same(expected, actual);
                Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2));
                Assert.Equal(1, device.ReadCount);
                Assert.True(controller.IsRunning);
                Assert.True(await CanConnectAsync(port));
                Assert.Equal(
                    Localization.GetLocalizedString("PROXY_ENABLE_LISTENER_KEPT"),
                    controller.PortStatus);

                releaseAddressEnumeration.TrySetResult();
                await Task.Delay(200);

                Assert.True(controller.IsRunning);
                Assert.True(await CanConnectAsync(port));
                Assert.Equal(
                    Localization.GetLocalizedString("PROXY_ENABLE_LISTENER_KEPT"),
                    controller.PortStatus);
            }
            finally
            {
                releaseAddressEnumeration.TrySetResult();
                await controller.CloseAsync();
            }
        }

        [Fact]
        public void GetProxyOperationErrorMessage_PreservesRecoveryGuidance()
        {
            var inner = new IOException("Low-level failure.");

            Assert.Equal(
                "Activation guidance.",
                CaptureUtilities.GetProxyOperationErrorMessage(
                    new ProxyActivationUncertainException(
                        "Activation guidance.",
                        inner)));
            Assert.Equal(
                "Recovery guidance.",
                CaptureUtilities.GetProxyOperationErrorMessage(
                    new ProxyRecoveryException(
                        "Recovery guidance.",
                        inner)));
            Assert.Equal(
                inner.Message,
                CaptureUtilities.GetProxyOperationErrorMessage(
                    new InvalidOperationException(
                        "Generic outer message.",
                        inner)));
        }

        [Theory]
        [InlineData("certificate")]
        [InlineData("configuration")]
        [InlineData("reboot")]
        public async Task XboxSetupWriteFailure_RetainsListenerOnlyWhenDeviceMayUseIt(string phase)
        {
            var port = (ushort)ProxyTestHarness.GetAvailableProxyPort();
            var controller = new WebServiceDeviceCaptureController(
                "xbox-write-failure", DeviceType.XboxConsole, false, new ProxyPortPool())
            {
                Port = port
            };
            SetProxy(controller, new WebServiceProxy());
            var expected = new IOException("native operation failed");
            byte[] copiedConfiguration = null;
            string temporaryFile = null;
            var rebootAttempted = false;
            try
            {
                await controller.StartProxyAsync(false);
                Task Enable() => controller.EnableDeviceProxyingOrRollBackAsync(() =>
                    CaptureUtilities.EnableXboxProxyAsync("127.0.0.1", port, () => true,
                        (source, destination) =>
                        {
                            if (destination.EndsWith("ProxyAddress.txt", StringComparison.Ordinal))
                            {
                                temporaryFile = source;
                                copiedConfiguration = File.ReadAllBytes(source);
                                if (phase == "configuration")
                                {
                                    throw new TargetInvocationException(expected);
                                }
                            }
                            else if (phase == "certificate")
                            {
                                throw new TargetInvocationException(expected);
                            }
                        },
                        () =>
                        {
                            rebootAttempted = true;
                            throw new TargetInvocationException(expected);
                        }));

                if (phase == "certificate")
                {
                    Assert.Same(expected, await Assert.ThrowsAsync<IOException>(Enable));
                    Assert.Null(copiedConfiguration);
                    Assert.False(controller.IsRunning);
                    Assert.False(await CanConnectAsync(port));
                    Assert.Equal(Localization.GetLocalizedString("PROXY_ENABLE_FAILED"), controller.PortStatus);
                }
                else
                {
                    var failure = await Assert.ThrowsAsync<ProxyActivationUncertainException>(Enable);
                    Assert.Same(expected, failure.InnerException);
                    Assert.Equal(CaptureUtilities.EncodeXboxProxyAddress("127.0.0.1", port), copiedConfiguration);
                    Assert.True(controller.IsRunning);
                    Assert.True(await CanConnectAsync(port));
                    Assert.Equal(failure.Message, controller.PortStatus);
                    Assert.False(File.Exists(temporaryFile));
                }
                Assert.Equal(phase == "reboot", rebootAttempted);
            }
            finally
            {
                await controller.CloseAsync();
            }
        }

        [Theory]
        [InlineData(false, false, 1)]
        [InlineData(true, true, 0)]
        public async Task EnableXboxProxyOrReportFailureAsync_ReportsFailureAsFalse(
            bool enabled,
            bool expected,
            int expectedFailureReports)
        {
            int reports = 0;

            var result = await WebServiceDeviceCaptureController.EnableXboxProxyOrReportFailureAsync(
                () => Task.FromResult(enabled),
                () => reports++);

            Assert.Equal(expected, result);
            Assert.Equal(expectedFailureReports, reports);
        }

        [Fact]
        public async Task XboxSetupFailure_RollsBackTheListener()
        {
            ushort port = (ushort)ProxyTestHarness.GetAvailableProxyPort();

            var controller = new WebServiceDeviceCaptureController("xbox-rollback-test", DeviceType.XboxConsole, false)
            {
                Port = port
            };
            typeof(WebServiceDeviceCaptureController)
                .GetField("_webProxy", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .SetValue(controller, new WebServiceProxy());
            await controller.StartProxyAsync(false);
            Assert.True(await CanConnectAsync(port));

            await controller.EnableDeviceProxyingOrRollBackAsync(
                () => WebServiceDeviceCaptureController.EnableXboxProxyOrReportFailureAsync(
                    () => Task.FromResult(false),
                    () => { }));

            Assert.False(await CanConnectAsync(port));
        }

        [Fact]
        public async Task FailedStart_RaisesIsRunningSoTheToggleResets()
        {
            var controller = new WebServiceDeviceCaptureController("toggle-reset", DeviceType.XboxConsole, false);
            SetProxy(controller, new FailingProxy(new InvalidOperationException("bind failed"), stopThrows: false));
            var raised = new List<string>();
            controller.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

            await Assert.ThrowsAsync<InvalidOperationException>(() => controller.StartProxyAsync(false));

            Assert.False(controller.IsRunning);
            Assert.Contains(nameof(WebServiceDeviceCaptureController.IsRunning), raised);
        }

        [Fact]
        public async Task FailedStart_WithFailingCleanup_RethrowsOriginalAndStaysRestartable()
        {
            var controller = new WebServiceDeviceCaptureController("cleanup-fails", DeviceType.XboxConsole, false);
            var startFailure = new InvalidOperationException("original startup failure");
            SetProxy(controller, new FailingProxy(startFailure, stopThrows: true));

            var first = await Assert.ThrowsAsync<InvalidOperationException>(() => controller.StartProxyAsync(false));
            var second = await Assert.ThrowsAsync<InvalidOperationException>(() => controller.StartProxyAsync(false));

            Assert.Same(startFailure, first);
            Assert.Same(startFailure, second);
        }

        [Theory]
        [InlineData(StopAttempt.AsyncFailure, false, true, typeof(InvalidOperationException))]
        [InlineData(StopAttempt.AsyncFailure, true, true, typeof(TimeoutException))]
        [InlineData(StopAttempt.SyncFailure, false, true, typeof(InvalidOperationException))]
        [InlineData(StopAttempt.Success, true, false, typeof(TimeoutException))]
        public async Task StopFailureLifecycle_IsRetryableAndIsolatesOtherRuns(
            StopAttempt attempt,
            bool callbackTimeout,
            bool expectRunAdmissionAfterFailure,
            Type expectedException)
        {
            var controller = CreateController(new PreferencesModel());
            var proxy = new FailingProxy(
                new InvalidOperationException("unused start failure"),
                stopThrows: false,
                stopFailures: attempt == StopAttempt.AsyncFailure ? 1 : 0,
                synchronousStopFailures: attempt == StopAttempt.SyncFailure ? 1 : 0);
            await using ClientProcessResolver resolver = CreateStopResolver();
            SetProxy(controller, proxy);
            controller.ProcessResolverOverride = resolver;
            if (callbackTimeout)
            {
                controller.CaptureCallbackDrainTimeoutOverride = TimeSpan.FromMilliseconds(10);
            }
            Guid run = Guid.NewGuid();
            Guid otherRun = Guid.NewGuid();
            resolver.SealRun(otherRun);
            CaptureRowRegistry registry = RegistryOf(controller);
            registry.StartRun(run);
            SetPrivateField(controller, "_activeRun", run);
            controller.IsRunning = true;
            IDisposable callback = null;
            if (callbackTimeout)
            {
                AsyncOperationTracker callbacks = CallbacksOf(controller);
                callbacks.StartAccepting();
                Assert.True(callbacks.TryBegin(out callback));
            }

            Exception failure;
            using (callback)
            {
                failure = await Record.ExceptionAsync(() => controller.StopProxyAsync());
            }

            Assert.NotNull(failure);
            Assert.Equal(expectedException, failure.GetType());
            Assert.Equal(expectRunAdmissionAfterFailure, await AdmitsAttributionAsync(resolver, run, 50310));
            Assert.False(await AdmitsAttributionAsync(resolver, otherRun, 50311));
            Assert.True(controller.IsRunning);
            Assert.Equal(run, ActiveRunOf(controller));

            await controller.StopProxyAsync();

            Assert.False(controller.IsRunning);
            Assert.Equal(Guid.Empty, ActiveRunOf(controller));
            Assert.True(await AdmitsAttributionAsync(resolver, run, 50312));
            Assert.False(await AdmitsAttributionAsync(resolver, otherRun, 50313));
            Assert.Equal(2, proxy.StopCount);
        }

        public enum StopAttempt
        {
            AsyncFailure,
            SyncFailure,
            Success,
        }

        private static ClientProcessResolver CreateStopResolver() =>
            new(
                new ProbeOwnerProvider(),
                new MissingIdentityProvider(),
                new AlwaysLocalAddressProvider(),
                new SystemClientProcessResolverClock(),
                ClientProcessResolverOptions
                    .Default with
                    {
                        DrainBudget = TimeSpan.FromSeconds(5),
                    });

        // Whether RUN admits attribution from a valid local connection; an admitted probe is drained before returning.
        private static async Task<bool> AdmitsAttributionAsync(ClientProcessResolver resolver, Guid run, int clientPort)
        {
            bool admitted = resolver.TryEnqueue(new ClientProcessContext(
                run,
                clientPort,
                new IPEndPoint(IPAddress.Loopback, clientPort),
                new IPEndPoint(IPAddress.Loopback, 8080),
                DateTimeOffset.UtcNow,
                Stopwatch.GetTimestamp()));
            await resolver.DrainAsync(run);
            return admitted;
        }

        private static CaptureRowRegistry RegistryOf(WebServiceDeviceCaptureController controller) =>
            (CaptureRowRegistry) typeof(WebServiceDeviceCaptureController).GetField("_captureRows",
            BindingFlags.Instance | BindingFlags.NonPublic).GetValue(controller);

        private static AsyncOperationTracker CallbacksOf(WebServiceDeviceCaptureController controller) =>
            (AsyncOperationTracker) typeof(WebServiceDeviceCaptureController).GetField("_captureCallbacks",
            BindingFlags.Instance | BindingFlags.NonPublic).GetValue(controller);

        private static Guid ActiveRunOf(WebServiceDeviceCaptureController controller) =>
            (Guid)typeof(WebServiceDeviceCaptureController).GetField("_activeRun", BindingFlags.Instance |
            BindingFlags.NonPublic).GetValue(controller);

        private static void SetProxy(WebServiceDeviceCaptureController controller, IWebServiceProxy proxy)
        {
            typeof(WebServiceDeviceCaptureController)
                .GetField("_webProxy", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                .SetValue(controller, proxy);
        }

        // Owns the four AdmitsAttributionAsync probe ports, so probes never take the retry path.
        private sealed class ProbeOwnerProvider : ITcpOwnerTableProvider
        {
            public IReadOnlyList<TcpOwnerRow> Snapshot(System.Net.Sockets.AddressFamily addressFamily)
            {
                _ = addressFamily;
                return Enumerable.Range(50310, 4)
                    .Select(clientPort => new TcpOwnerRow(
                        new IPEndPoint(IPAddress.Loopback, clientPort),
                        new IPEndPoint(IPAddress.Loopback, 8080),
                        clientPort))
                    .ToArray();
            }
        }

        private sealed class MissingIdentityProvider : IProcessIdentityProvider
        {
            public ProcessIdentityQueryStatus Query(int processId, out ProcessIdentityData identity)
            {
                _ = processId;
                identity = null;
                return ProcessIdentityQueryStatus.Missing;
            }

            public IReadOnlyDictionary<int, ProcessIdentityData> Snapshot() => new Dictionary<int,
                    ProcessIdentityData>();
        }

        private sealed class AlwaysLocalAddressProvider : ILocalAddressProvider
        {
            public bool IsLocal(IPAddress address)
            {
                _ = address;
                return true;
            }
        }

        internal sealed class FailingProxy : IWebServiceProxy
        {
            private readonly Exception _startFailure;
            private int _remainingStopFailures;
            private int _remainingSynchronousStopFailures;

            public FailingProxy(
                Exception startFailure,
                bool stopThrows,
                int stopFailures = -1,
                int synchronousStopFailures = 0)
            {
                _startFailure = startFailure;
                _remainingStopFailures = stopFailures >= 0 ? stopFailures : stopThrows ? int.MaxValue : 0;
                _remainingSynchronousStopFailures = synchronousStopFailures;
            }

            internal int StopCount { get; private set; }

#pragma warning disable CS0067
            public event EventHandler<InitialConnectionEventArgs> ReceivedInitialConnection;
            public event EventHandler<SslConnectionRequestEventArgs> ReceivedSslConnectionRequest;
            public event EventHandler<SslConnectionCompletionEventArgs> CompletedSslConnectionRequest;
            public event EventHandler<ConnectionFailureEventArgs> FailedSslConnectionRequest;
            public event EventHandler<HttpRequestEventArgs> ReceivedWebRequest;
            public event EventHandler<HttpResponseEventArgs> ReceivedWebResponse;
            public event EventHandler<WebSocketOpenedEventArgs> WebSocketOpened;
            public event EventHandler<WebSocketMessageEventArgs> WebSocketMessage;
            public event EventHandler<WebSocketClosedEventArgs> WebSocketClosed;
            public event EventHandler<ConnectionClosedEventArgs> ConnectionClosed;
            public event EventHandler ProxyStopped;
#pragma warning restore CS0067

            public bool IsProxyEnabled => false;
            public BypassListModel BypassList { get; set; }
            public Func<SslConnectionRequestEventArgs, CancellationToken, Task<bool>> SslConnectionRequestPolicyAsync { get; set; }
            public Func<HttpRequestEventArgs, CancellationToken, Task<bool>> WebRequestPolicyAsync { get; set; }
            public Func<HttpResponseEventArgs, CancellationToken, Task<bool>> WebResponsePolicyAsync { get; set; }

            public Task StartProxyAsync(WebServiceProxyOptions options, CancellationToken cancellationToken = default)
                => Task.FromException(_startFailure);

            public Task StopProxyAsync(IProgress<WebProxyStopProgress> progress = null)
            {
                _ = progress;
                StopCount++;
                if (_remainingSynchronousStopFailures > 0)
                {
                    _remainingSynchronousStopFailures--;
                    throw new InvalidOperationException("synchronous cleanup failed");
                }
                if (_remainingStopFailures > 0)
                {
                    if (_remainingStopFailures != int.MaxValue)
                    {
                        _remainingStopFailures--;
                    }
                    return Task.FromException(new InvalidOperationException("cleanup failed"));
                }
                return Task.CompletedTask;
            }

            public Task RecheckSslConnectionsAsync(
                Func<SslConnectionRequestEventArgs, CancellationToken, Task<bool>> policy,
                Action<Action> applyRejection,
                CancellationToken cancellationToken = default) => Task.CompletedTask;

            public void Reset()
            {
            }
        }

        private static async Task<bool> CanConnectAsync(ushort port)
        {
            using var tcp = new System.Net.Sockets.TcpClient();
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await tcp.ConnectAsync(System.Net.IPAddress.Loopback, port, cts.Token);
                return true;
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or OperationCanceledException)
            {
                return false;
            }
        }

        private static async Task<(WebServiceDeviceCaptureController Controller, ushort Port)>
            StartLocalPcControllerAsync(
                TestDeviceConfiguration device,
                Func<IEnumerable<IPAddress>> getClassifierIp4Addresses = null,
                string proxyHost = null,
                TimeSpan? enableFailureProbeTimeout = null)
        {
            ushort port = (ushort)ProxyTestHarness.GetAvailableProxyPort();
            var controller = new WebServiceDeviceCaptureController(
                "local-pc-fallback",
                DeviceType.LocalPC,
                false,
                new ProxyPortPool(),
                device,
                getClassifierIp4Addresses: getClassifierIp4Addresses ??
                    (() => Array.Empty<IPAddress>()),
                enableFailureProbeTimeout: enableFailureProbeTimeout)
            {
                Port = port
            };
            if (proxyHost != null)
            {
                ((ICaptureMethodParameters)controller.Parameters).DeserializeFrom(
                    JsonSerializer.SerializeToElement(new { ProxyHost = proxyHost }));
            }
            SetProxy(controller, new WebServiceProxy());
            await controller.StartProxyAsync(false);
            Assert.True(await CanConnectAsync(port));
            return (controller, port);
        }

        private static WebServiceDeviceCaptureController CreateController(
            PreferencesModel preferences, bool readOnly = false,
            DeviceType deviceType = DeviceType.XboxConsole, ProxyConfiguration configuration = null,
            TestDeviceConfiguration deviceConfiguration = null)
        {
            var device = deviceConfiguration ?? new TestDeviceConfiguration(configuration ??
                new(ProxyConfigurationState.Enabled, new("proxy.example", 8080)));
            var controller = new WebServiceDeviceCaptureController(
                "test-console", deviceType, readOnly, new ProxyPortPool(),
                device)
            {
                CaptureMethod = new TestCaptureMethod(preferences)
            };
            ((ICaptureMethodParameters)controller.Parameters).DeserializeFrom(
                JsonSerializer.SerializeToElement(new { Port = (ushort)8080, ProxyHost = "proxy.example" }));
            return controller;
        }

        private sealed class TestDeviceConfiguration(ProxyConfiguration configuration) : IProxyDeviceConfiguration
        {
            internal ProxyConfiguration Configuration { get; set; } = configuration;
            internal Func<Task<ProxyConfiguration>> ReadAsyncOverride { get; set; }
            internal int ReadCount { get; private set; }
            internal int ParameterlessDisableCount { get; private set; }
            internal int EndpointDisableCount { get; private set; }
            internal ProxyEndpoint DisabledEndpoint { get; private set; }
            internal Exception EndpointDisableFailure { get; init; }

            public Task<ProxyConfiguration> ReadAsync()
            {
                ReadCount++;
                return ReadAsyncOverride?.Invoke() ??
                    Task.FromResult(Configuration);
            }

            public Task DisableAsync()
            {
                ParameterlessDisableCount++;
                return Task.CompletedTask;
            }

            public Task DisableAsync(ProxyEndpoint previous)
            {
                EndpointDisableCount++;
                DisabledEndpoint = previous;
                return EndpointDisableFailure == null
                    ? Task.CompletedTask
                    : Task.FromException(EndpointDisableFailure);
            }

            public Task EnableAsync(ProxyEndpoint endpoint) => throw new NotSupportedException();
        }

        private sealed class TestCaptureMethod : ICaptureMethod
        {
            public ICaptureMethodParameters PreferencesModel { get; }

            public TestCaptureMethod(PreferencesModel preferences)
            {
                PreferencesModel = preferences;
            }

            public void Initialize(ICaptureAppModel appModel) => throw new NotSupportedException();
            public void Shutdown() => throw new NotSupportedException();
            public bool OwnsDataTable(string tableName) => throw new NotSupportedException();
        }

        private sealed class CloseOperations
        {
            public EProxyEnabledCheckResult ProxyState { get; set; } = EProxyEnabledCheckResult.ProxyEnabled;
            public bool? Confirmation { get; set; } = false;
            public int ProxyCheckCount { get; private set; }
            public int PromptCount { get; private set; }
            public int DisableCount { get; private set; }

            public Task<bool> CanCloseAsync(WebServiceDeviceCaptureController controller)
            {
                return controller.CanCloseAsync(CheckProxyEnabledAsync, ConfirmDisableProxy, DisableProxyAsync);
            }

            public Task<EProxyEnabledCheckResult> CheckProxyEnabledAsync()
            {
                ProxyCheckCount++;
                return Task.FromResult(ProxyState);
            }

            public bool? ConfirmDisableProxy()
            {
                PromptCount++;
                return Confirmation;
            }

            public Task DisableProxyAsync()
            {
                DisableCount++;
                return Task.CompletedTask;
            }
        }

        [Fact]
        public void GetCaptureRecords_UsesLoadedCaptureDataset()
        {
            const string deviceName = "Saved Capture";
            var record = CreateAnalyzableRecord(deviceName);
            var dataset = new TestDataset(record);
            var controller = new WebServiceDeviceCaptureController(
                deviceName,
                DeviceType.Unknown,
                true);

            controller.LoadCaptureDataset(dataset);

            var loadedRecord = Assert.Single(controller.GetCaptureRecords());
            dataset.RejectFilteredReads = true;
            using ICaptureExportSnapshot snapshot =
                controller.CreateExportSnapshot("d1");

            Assert.Same(record, loadedRecord);
            Assert.Equal(2, dataset.FilteredReadCount);
            Assert.Single(snapshot.Sessions);
        }

        [Fact]
        public void ExportTextSource_ComesFromTheDatasetThatRecordsUse()
        {
            const string deviceName = "Saved Capture";
            var source =
                CaptureTextSource.CreateFile(
                    CaptureTextSemantics.AmbiguousUnmarked,
                    new SqLtFileIdentity(
                        1,
                        2),
                    _ => new byte[32],
                    () => true);
            var controller =
                new WebServiceDeviceCaptureController(
                    deviceName,
                    DeviceType.Unknown,
                    true);
            controller.LoadCaptureDataset(
                new TestDataset(
                    CreateAnalyzableRecord(deviceName),
                    source));

            Assert.Same(
                source,
                controller.ExportTextSource);

            controller.LoadCaptureDataset(
                new TestDataset(
                    CreateAnalyzableRecord(deviceName)));
            Assert.Same(
                CaptureTextSource.Unknown,
                controller.ExportTextSource);
        }

        [Fact]
        public void BeginTransition_TracksAndReleasesTransitionState()
        {
            var controller = new WebServiceDeviceCaptureController(
                "Test device",
                DeviceType.Unknown,
                true);

            Assert.True(controller.CanBeginTransition);

            using (controller.BeginTransition())
            {
                Assert.True(controller.IsTransitioning);
                Assert.False(controller.CanBeginTransition);
                Assert.Throws<InvalidOperationException>(() => controller.BeginTransition());
            }

            Assert.False(controller.IsTransitioning);
            Assert.True(controller.CanBeginTransition);

            controller.IsRunning = true;

            Assert.False(controller.CanBeginTransition);
            Assert.Throws<InvalidOperationException>(() => controller.BeginTransition());
            Assert.True(controller.CanBeginStopTransition);

            using (controller.BeginStopTransition())
            {
                Assert.True(controller.IsTransitioning);
                Assert.False(controller.CanBeginStopTransition);
                Assert.Throws<InvalidOperationException>(
                    () => controller.BeginStopTransition());
            }

            Assert.False(controller.IsTransitioning);
            Assert.True(controller.CanBeginStopTransition);
        }

        [Fact]
        public async Task StoppedController_RejectsConnectionsRequestsAndResponses()
        {
            var controller = CreateController(new PreferencesModel());
            Assert.False(await InvokeCapturePolicyAsync(
                controller,
                "WebProxy_ReceivedSslConnectionRequestAsync",
                new SslConnectionRequestEventArgs()));
            Assert.False(await InvokeCapturePolicyAsync(
                controller,
                "WebProxy_ReceivedWebRequestAsync",
                new HttpRequestEventArgs()));
            Assert.False(await InvokeCapturePolicyAsync(
                controller,
                "WebProxy_ReceivedWebResponseAsync",
                new HttpResponseEventArgs()));
        }

        [Fact]
        public void SetProcessFilter_EquivalentCanonicalValuesDoesNotNotifyAgain()
        {
            var controller = CreateController(new PreferencesModel());
            var first = new ProcessFilterSpec(ImmutableArray.Create("game.exe"), ImmutableArray.Create("svchost.exe"));
            var equivalent = new ProcessFilterSpec(
                ImmutableArray.Create("game.exe"),
                ImmutableArray.Create("svchost.exe"));
            var notifications = 0;
            controller.PropertyChanged +=
                (_, args) =>
                {
                    if (args.PropertyName == nameof(WebServiceDeviceCaptureController.ProcessFilter))
                    {
                        notifications++;
                    }
                };

            controller.SetProcessFilter(first);
            controller.SetProcessFilter(equivalent);

            Assert.Equal(1, notifications);
            Assert.Same(first, controller.ProcessFilter);
        }

        [Fact]
        public void ClearAllCaptures_PreservesFilterAndMonotonicRunNumbers()
        {
            var controller = CreateController(new PreferencesModel());
            var proxy = new WebServiceProxy();
            SetProxy(controller, proxy);
            proxy.Reset();
            int firstConnection = proxy.GetNextConnectionID();
            int firstRequest = proxy.GetNextRequestID();
            var filter = new ProcessFilterSpec(ImmutableArray.Create("game.exe"), ImmutableArray.Create("svchost.exe"));
            controller.SetProcessFilter(filter);

            controller.ClearAllCaptures();

            Assert.Same(filter, controller.ProcessFilter);
            Assert.Equal(firstConnection + 1, proxy.GetNextConnectionID());
            Assert.Equal(firstRequest + 1, proxy.GetNextRequestID());

            proxy.Reset();
            Assert.Equal(1000, proxy.GetNextConnectionID());
            Assert.Equal(1, proxy.GetNextRequestID());
        }

        [Fact]
        public async Task NaturalAttributionRunMismatch_PreservesPolicyUnresolvedRowAndActiveRun()
        {
            using var database = new SqLtDatabase();
            database.Initialize();
            IDataTable table = CreateConnectionsTable(database);
            var controller = CreateController(new PreferencesModel());
            SetPrivateField(controller, "_dataTable", table);
            AsyncOperationTracker callbacks = CallbacksOf(controller);
            CaptureRowRegistry registry = RegistryOf(controller);
            Guid activeRun = Guid.NewGuid();
            Guid staleRun = Guid.NewGuid();
            registry.StartRun(activeRun);
            SetPrivateField(controller, "_activeRun", activeRun);
            var process = new ClientProcessContext(
                staleRun,
                1003,
                new IPEndPoint(IPAddress.Loopback, 50303),
                new IPEndPoint(IPAddress.Loopback, 8080),
                DateTimeOffset.UtcNow,
                Stopwatch.GetTimestamp());
            var request =
                new ClientRequest
                {
                    RequestNumber = 4,
                    Version = "HTTP/1.1",
                    Scheme = "http",
                    Host = "example.test",
                    Port = 80,
                    Method = "GET",
                    Path = "/natural-run-mismatch",
                };
            callbacks.StartAccepting();
            try
            {
                bool accepted =
                    await InvokeCapturePolicyAsync(
                        controller,
                        "WebProxy_ReceivedWebRequestAsync",
                        new HttpRequestEventArgs
                        {
                            ConnectionID = 1003,
                            Timestamp = DateTime.Now,
                            Request = request,
                            ProcessContext = process,
                        });
                IDataRecord row = Assert.Single(table.Dataset.DataRecords);
                bool keyed = registry.Lookup(process, request.RequestNumber, out CaptureRowKey key) ==
                    CaptureRowLookup.Current;
                ClientProcessInfo recorded = ClientProcessRecordCodec.Read(row);

                Assert.True(
                    accepted &&
                        keyed &&
                        key.SourceId != Guid.Empty &&
                        recorded.Status == ClientProcessStatus.Unresolved &&
                        ActiveRunOf(controller) == activeRun,
                    $"accepted={accepted}; keyed={keyed}; key={key}; process={recorded}; current={ActiveRunOf(controller)}.");
            }
            finally
            {
                await callbacks.StopAcceptingAndWaitAsync();
            }
        }

        private static Task<bool> InvokeCapturePolicyAsync<TEventArgs>(
            WebServiceDeviceCaptureController controller,
            string methodName,
            TEventArgs args) where TEventArgs : EventArgs
        {
            var method = typeof(WebServiceDeviceCaptureController).GetMethod(
                methodName,
                BindingFlags.Instance | BindingFlags.NonPublic);
            var policy = method.CreateDelegate<
                Func<TEventArgs, CancellationToken, Task<bool>>>(controller);
            return policy(args, CancellationToken.None);
        }

        [Fact]
        public void ClearAllCaptures_DoesNotUseActiveTableForLoadedDataset()
        {
            const string deviceName = "Saved Capture";
            var dataset = new TestDataset(CreateAnalyzableRecord(deviceName));
            var controller = new WebServiceDeviceCaptureController(
                deviceName,
                DeviceType.Unknown,
                true);
            controller.LoadCaptureDataset(dataset);

            controller.ClearAllCaptures();

            Assert.Empty(controller.ProxyConnections);
            Assert.Empty(controller.GetCaptureRecords());
        }

        [Fact]
        public void ExactRowLookup_DoesNotReturnTheNextRowAfterDeletion()
        {
            using var database = new SqLtDatabase();
            database.Initialize();
            IDataTable table = CreateConnectionsTable(database);
            long deleted = AddConnectionRow(table, requestNumber: 1, connectionId: 1000);
            _ = AddConnectionRow(table, requestNumber: 2, connectionId: 1001);
            table.RemoveRowsWhere(new FieldValue<long>(WebServiceCaptureMethod.FieldKey_RequestNumber, 1));
            var controller = CreateController(new PreferencesModel());
            SetPrivateField(controller, "_dataTable", table);

            IDataRecord record = (IDataRecord)typeof(WebServiceDeviceCaptureController).GetMethod("DataRecordFromRow",
                BindingFlags.Instance | BindingFlags.NonPublic).Invoke(controller, new object[] { deleted });

            Assert.Null(record);
        }

        [Fact]
        public void ConnectCompletion_MissingRowIsANormalNoOp()
        {
            using var database = new SqLtDatabase();
            database.Initialize();
            IDataTable table = CreateConnectionsTable(database);
            var controller = CreateController(new PreferencesModel());
            SetPrivateField(controller, "_dataTable", table);
            var callbacks = (AsyncOperationTracker)
                typeof(WebServiceDeviceCaptureController).GetField("_captureCallbacks", BindingFlags.Instance |
                BindingFlags.NonPublic).GetValue(controller);
            callbacks.StartAccepting();
            var completion =
                new SslConnectionCompletionEventArgs
                {
                    ConnectionID = 1000,
                    Request =
                        new ClientRequest
                        {
                            RequestNumber = 1,
                        },
                };

            Exception exception =
                Record.Exception(
                    () => typeof(
                            WebServiceDeviceCaptureController)
                        .GetMethod(
                            "WebProxy_CompletedSslConnectionRequest",
                            BindingFlags.Instance |
                            BindingFlags.NonPublic)
                        .Invoke(
                            controller,
                            new object[]
                            {
                                null,
                                completion,
                            }));

            Assert.Null(exception);
        }

        // A streamed response's row shows its status and headers as soon as the proxy forwarded them, then the body that
        // the capture kept once it reached the capture limit, and says that the response is still streaming until it ends.
        // No script runs, and the response time is recorded only when the body ends: until then a live export skips the
        // row as incomplete rather than failing when it changes again.
        [Fact]
        public async Task StreamedResponseProgress_UpdatesTheRowAtHeadersAndAtTheCaptureLimit()
        {
            Localization.LoadLanguage("en-us");
            string streaming = Localization.GetLocalizedString("WEBCAP_RESPONSE_STREAMING");
            await using var capture = new ProxiedCapture();
            await capture.EnableScriptAsync("Params.Response.Status = \"500\";");
            ClientRequest request = await capture.RequestAsync("/events");
            ServerResponse response = StreamedResponse(request, string.Empty);

            await capture.Proxy.RaiseWebResponseProgressAsync(1001, request, response, CancellationToken.None);

            IDataRecord atHeaders = capture.Row;
            var headers = new ProxyConnectionModel(atHeaders);
            Assert.Equal("200", headers.Status);
            Assert.Equal(response.FirstLineAndHeaders, headers.ResponseLineAndHeaders);
            Assert.Equal(string.Empty, atHeaders.Str(WebServiceCaptureMethod.FieldKey_ResponseBody));
            Assert.Equal(0L, headers.ResponseBodyTruncatedAt);
            Assert.False(headers.HasRecordedResponseTimestamp);
            Assert.True(headers.IsResponseStreaming);
            Assert.Equal(streaming, ResponseCaptureNoticeConverter.Format(headers.IsResponseStreaming, headers.ResponseBodyTruncatedAt));

            response.BodyBytes = "data: a first ev"u8.ToArray();
            response.CaptureTruncatedAt = 16;
            await capture.Proxy.RaiseWebResponseProgressAsync(1001, request, response, CancellationToken.None);

            var atLimit = new ProxyConnectionModel(capture.Row);
            Assert.Equal("data: a first ev"u8.ToArray(), atLimit.ResponseBody);
            Assert.Equal(16L, atLimit.ResponseBodyTruncatedAt);
            Assert.Equal("200", atLimit.Status);
            Assert.False(atLimit.HasRecordedResponseTimestamp);
            Assert.True(atLimit.IsResponseStreaming);
            Assert.Contains(
                streaming,
                ResponseCaptureNoticeConverter.Format(atLimit.IsResponseStreaming, atLimit.ResponseBodyTruncatedAt),
                StringComparison.Ordinal);
            Assert.Equal("200", response.Status);

            Assert.True(await capture.Proxy.RaiseReceivedWebResponseAsync(
                1001, request, response, CancellationToken.None, responseForwarded: true));

            var ended = new ProxyConnectionModel(capture.Row);
            Assert.True(ended.HasRecordedResponseTimestamp);
            Assert.False(ended.IsResponseStreaming);
            string endedNotice = ResponseCaptureNoticeConverter.Format(ended.IsResponseStreaming, ended.ResponseBodyTruncatedAt);
            Assert.NotEmpty(endedNotice);
            Assert.DoesNotContain(streaming, endedNotice, StringComparison.Ordinal);
        }

        [Fact]
        public async Task RequestEgressUpdateWritesOneFieldWithoutRereadingTheRow()
        {
            await using var capture = new ProxiedCapture();
            ClientRequest request = await capture.RequestAsync("/egress");
            int pointReads = capture.PointReads;
            capture.Updates.Clear();
            await using var egress = new DirectCaptureEgress();

            Assert.True(capture.Proxy.SelectRequestEgress(1001, request, null, egress, CancellationToken.None));

            Assert.Equal(pointReads, capture.PointReads);
            Assert.Equal(
                new[]
                {
                    WebProxyCaptureSchema.Egress,
                },
                Assert.Single(capture.Updates));
            Assert.Equal(EgressProvenance.Direct, WebProxyCaptureSchema.ReadEgress(capture.Row));
        }

        [Fact]
        public async Task RequestEgressCorrectionUpdatesStoredAndUiValuesExactlyOnce()
        {
            CaptureUiApplicationFixture.RunOnApplication(_ => { });
            await using var capture = new ProxiedCapture();
            BatchedDispatcherQueue queue =
                (BatchedDispatcherQueue)typeof(WebServiceDeviceCaptureController).GetField(
                        "_uiUpdateQueue",
                        BindingFlags.Instance | BindingFlags.NonPublic)
                    .GetValue(capture.Controller);
            queue.StartAccepting();
            ClientRequest request = await capture.RequestAsync("/egress-correction");
            await using var egress = new DirectCaptureEgress();

            Assert.True(
                capture.Proxy.SelectRequestEgress(
                    1001,
                    request,
                    processContext: null,
                    egress: egress,
                    cancellationToken: CancellationToken.None));
            Assert.Equal(
                RequestEgressCorrectionResult.Corrected,
                capture.Proxy.CorrectRequestEgress(1001, request, processContext: null));
            Assert.Equal(
                RequestEgressCorrectionResult.NotNeeded,
                capture.Proxy.CorrectRequestEgress(1001, request, processContext: null));
            CaptureUiApplicationFixture.RunOnApplication(_ =>
            {
                WpfTestHost.Complete(queue.CompleteAndDrainAsync(), TimeSpan.FromSeconds(5));
                Assert.Equal(EgressProvenance.NotForwarded, Assert.Single(capture.Controller.ProxyConnections).Egress);
            });

            Assert.Equal(EgressProvenance.NotForwarded, WebProxyCaptureSchema.ReadEgress(capture.Row));
            Assert.Equal(2, capture.Updates.Count(fields => fields.Contains(WebProxyCaptureSchema.Egress)));
        }

        [Fact]
        public async Task RequestEgressCorrectionControllerFailureDoesNotDuplicateWarning()
        {
            await using var capture = new ProxiedCapture();
            ClientRequest request = await capture.RequestAsync("/egress-correction-failure");
            await using var egress = new DirectCaptureEgress();
            Assert.True(
                capture.Proxy.SelectRequestEgress(
                    1001,
                    request,
                    processContext: null,
                    egress: egress,
                    cancellationToken: CancellationToken.None));
            var logger =
                (Logger)typeof(WebServiceProxy).GetField("_logger", BindingFlags.Instance | BindingFlags.NonPublic)
                    .GetValue(capture.Proxy);
            using var log = new MemoryStream();
            logger.InitLog(log, LogLevel.DEBUG);
            request.RowKey = default;

            Assert.Equal(
                RequestEgressCorrectionResult.Failed,
                capture.Proxy.CorrectRequestEgress(1001, request, processContext: null));
            logger.CloseLog();

            Assert.Equal(EgressProvenance.NotForwarded, request.Egress);
            Assert.Contains(capture.Warnings, warning => warning.Contains("row is missing", StringComparison.Ordinal));
            Assert.DoesNotContain(
                "capture.egress-correction",
                System.Text.Encoding.UTF8.GetString(log.ToArray()),
                StringComparison.Ordinal);
            Assert.Equal(EgressProvenance.Direct, WebProxyCaptureSchema.ReadEgress(capture.Row));
        }

        // The proxy publishes a streamed body's captured prefix as an array that never changes, and reports that same array
        // when the body fills the capture limit, when more arrives and when the response ends. The row stores (and
        // base64-encodes) the prefix once; the later updates only mark it truncated and complete the response.
        [Fact]
        public async Task StreamedResponse_StoresAnUnchangedCapturedPrefixOnce()
        {
            await using var capture = new ProxiedCapture();
            ClientRequest request = await capture.RequestAsync("/events");
            ServerResponse response = StreamedResponse(request, string.Empty);
            await capture.Proxy.RaiseWebResponseProgressAsync(1001, request, response, CancellationToken.None);
            capture.Updates.Clear();

            response.BodyBytes = "data: a first ev"u8.ToArray();
            await capture.Proxy.RaiseWebResponseProgressAsync(1001, request, response, CancellationToken.None);
            response.CaptureTruncatedAt = 16;
            await capture.Proxy.RaiseWebResponseProgressAsync(1001, request, response, CancellationToken.None);
            Assert.True(await capture.Proxy.RaiseReceivedWebResponseAsync(
                1001, request, response, CancellationToken.None, responseForwarded: true));

            Assert.Equal(
                new[] { true, false, false },
                capture.Updates.Select(fields => fields.Contains(WebServiceCaptureMethod.FieldKey_ResponseBody)));
            var row = new ProxyConnectionModel(capture.Row);
            Assert.Equal("data: a first ev"u8.ToArray(), row.ResponseBody);
            Assert.Equal((16L, true), (row.ResponseBodyTruncatedAt, row.HasRecordedResponseTimestamp));
        }

        // A streamed response was forwarded before its WebResponse script ran, so the script gets a copy: its changes and
        // Continue = false reach neither the response nor its row, which keeps what the client received, and the capture
        // warns once that they were ignored. Changes to the request alone are not warned about. The copy shares nothing
        // with the published body, so even an in-place edit of its bytes changes neither.
        [Theory]
        [InlineData("Params.Response.Status = \"500\";", true)]
        [InlineData("Params.Response.BodyBytes = new byte[] { 1 };", true)]
        [InlineData("Params.Response.BodyBytes[0] = 65;", true)]
        [InlineData("Params.Response.Headers[\"X-Changed\"] = \"yes\";", true)]
        [InlineData("Params.Continue = false;", true)]
        [InlineData("Params.Request.Path = \"/changed\";", false)]
        public async Task ForwardedResponse_ScriptRunsOnACopy_AndTheRowKeepsWhatWasForwarded(string script, bool ignored)
        {
            await using var capture = new ProxiedCapture();
            await capture.EnableScriptAsync(
                "Params.Request.Headers[\"X-Script-Saw\"] = " +
                "System.Text.Encoding.ASCII.GetString(Params.Response.BodyBytes); " +
                script);
            ClientRequest request = await capture.RequestAsync("/events");
            ServerResponse response = StreamedResponse(request, "data: first");
            response.Trailers.Add("x-checksum", "abc123");
            string forwarded = response.FirstLineAndHeaders;

            bool sent = await capture.Proxy.RaiseReceivedWebResponseAsync(
                1001, request, response, CancellationToken.None, responseForwarded: true);

            Assert.True(sent);
            Assert.Equal("data: first", request.Headers["X-Script-Saw"]);
            Assert.Equal(forwarded, response.FirstLineAndHeaders);
            Assert.Equal("data: first"u8.ToArray(), response.BodyBytes);
            var row = new ProxyConnectionModel(capture.Row);
            Assert.Equal(("200", forwarded), (row.Status, row.ResponseLineAndHeaders));
            Assert.Equal("data: first"u8.ToArray(), row.ResponseBody);
            Assert.Equal(("x-checksum: abc123\r\n", 0L), (row.ResponseTrailers, row.ResponseBodyTruncatedAt));
            Assert.Equal(ignored ? 1 : 0, capture.Warnings.Count);
        }

        // A WebResponse script that misses its deadline cannot abort a response that was already forwarded: the row still
        // records what the client received. The timeout is reported as such; a change is reported as ignored only when the
        // script made one before it timed out.
        [Theory]
        [InlineData("Params.Response.Status = \"500\"; System.Threading.Thread.Sleep(3000);", 1)]
        [InlineData("System.Threading.Thread.Sleep(3000);", 0)]
        public async Task ForwardedResponse_ScriptDeadlineStillRecordsTheForwardedResponse(string script, int ignoredEdits)
        {
            await using var capture = new ProxiedCapture(TimeSpan.FromSeconds(1));
            await capture.EnableScriptAsync(script);
            ClientRequest request = await capture.RequestAsync("/events");
            ServerResponse response = StreamedResponse(request, "data: first");
            response.CaptureTruncatedAt = 11;

            bool sent = await capture.Proxy.RaiseReceivedWebResponseAsync(
                1001, request, response, CancellationToken.None, responseForwarded: true);

            Assert.True(sent);
            var row = new ProxyConnectionModel(capture.Row);
            Assert.Equal(("200", 11L), (row.Status, row.ResponseBodyTruncatedAt));
            Assert.Single(capture.Errors);
            Assert.Equal(ignoredEdits, capture.Warnings.Count);
        }

        // A stream that was already forwarded is recorded even when its WebResponse script is cut short, as when the capture
        // stops before the script ends.
        [Fact]
        public async Task ForwardedResponse_IsRecordedEvenWhenItsScriptIsCutShort()
        {
            await using var capture = new ProxiedCapture();
            await capture.EnableScriptAsync("System.Threading.Thread.Sleep(5000);");
            ClientRequest request = await capture.RequestAsync("/events");
            ServerResponse response = StreamedResponse(request, "data: first");
            using var stopping = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

            await capture.Proxy.RaiseReceivedWebResponseAsync(
                1001, request, response, stopping.Token, responseForwarded: true).WaitAsync(TimeSpan.FromSeconds(30));

            var row = new ProxyConnectionModel(capture.Row);
            Assert.Equal("data: first"u8.ToArray(), row.ResponseBody);
            Assert.True(row.HasRecordedResponseTimestamp);
        }

        // As when the stop budget ran out first; nothing could stop a script's code once it ran, so it never starts.
        [Fact]
        public async Task ForwardedResponse_CutShortBeforeItsScriptStarts_IsRecordedOnce_AndItsScriptNeverRuns()
        {
            await using var capture = new ProxiedCapture();
            using var entered = new Replay.ScriptSignal();
            await capture.EnableScriptAsync($"{entered.Open}.Set();");
            ClientRequest request = await capture.RequestAsync("/events");
            ServerResponse response = StreamedResponse(request, "data: first");
            int updates = capture.Updates.Count;
            using var stopped = new CancellationTokenSource();
            await stopped.CancelAsync();

            await capture.Proxy.RaiseReceivedWebResponseAsync(
                1001, request, response, stopped.Token, responseForwarded: true).WaitAsync(TimeSpan.FromSeconds(30));

            var row = new ProxyConnectionModel(capture.Row);
            Assert.Equal("data: first"u8.ToArray(), row.ResponseBody);
            Assert.True(row.HasRecordedResponseTimestamp);
            Assert.Equal(updates + 1, capture.Updates.Count);
            // A script that had started would set the event soon after the wait for it was abandoned.
            await Task.Delay(TimeSpan.FromMilliseconds(500));
            using var probe = EventWaitHandle.OpenExisting(entered.Name);
            Assert.False(probe.WaitOne(0), "the WebResponse script ran on a finalization that was already cut short");
        }

        // A proxy completes the capture of the streams it forwarded while it stops, also when its start failed after it
        // admitted one: the cleanup keeps the capture callbacks open until the proxy has stopped, so the stream is recorded.
        [Fact]
        public async Task FailedStartCleanup_RecordsAStreamTheProxyFinalizesWhileItStops()
        {
            var proxy = new FinalizingProxy();
            using var database = new SqLtDatabase();
            (WebServiceDeviceCaptureController controller, IDataTable table) = FinalizingCapture(database, proxy);

            await Assert.ThrowsAsync<InvalidOperationException>(() => controller.StartProxyAsync(false));

            Assert.True(proxy.Finalized);
            var row = new ProxyConnectionModel(Assert.Single(table.Dataset.DataRecords));
            Assert.Equal("data: first"u8.ToArray(), row.ResponseBody);
            Assert.True(row.HasRecordedResponseTimestamp);
        }

        // A failed start whose proxy is still stopping after the capture budget keeps the capture open instead: a start
        // in the meantime fails with the timeout and changes nothing, a stream that the proxy finalizes later is still
        // recorded, and only the stop that finds the proxy stopped closes the capture.
        [Fact]
        public async Task FailedStartCleanup_KeepsTheCaptureOpenWhileTheProxyIsStillStopping()
        {
            var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var proxy = new FinalizingProxy(stopped.Task);
            using var database = new SqLtDatabase();
            (WebServiceDeviceCaptureController controller, IDataTable table) = FinalizingCapture(database, proxy);
            controller.CaptureCallbackDrainTimeoutOverride = TimeSpan.FromMilliseconds(100);

            await Assert.ThrowsAsync<InvalidOperationException>(() => controller.StartProxyAsync(false));
            await Assert.ThrowsAsync<TimeoutException>(() => controller.StartProxyAsync(false));
            stopped.SetResult();
            await proxy.Stopping.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.True(proxy.Finalized);
            var row = new ProxyConnectionModel(Assert.Single(table.Dataset.DataRecords));
            Assert.Equal("data: first"u8.ToArray(), row.ResponseBody);
            Assert.True(row.HasRecordedResponseTimestamp);
            Assert.True(CallbacksOf(controller).TryBegin(out IDisposable callback), "the capture closed before the proxy stopped");
            callback.Dispose();

            await controller.StopProxyAsync();

            Assert.False(CallbacksOf(controller).TryBegin(out _), "the stop left the capture open");
        }

        // A capture tab's controller with a database of its own, whose proxy is PROXY. Its UI updates are drained on the
        // shared application's dispatcher, as in XMAT.
        private static (WebServiceDeviceCaptureController Controller, IDataTable Table) FinalizingCapture(
            SqLtDatabase database,
            FinalizingProxy proxy)
        {
            CaptureUiApplicationFixture.RunOnApplication(_ => { });
            database.Initialize();
            var controller = new WebServiceDeviceCaptureController(
                "finalizing-test",
                DeviceType.GenericProxyDevice,
                false,
                new ProxyPortPool(),
                proxyFactory: () => proxy)
            {
                Port = 8080,
            };
            controller.Initialize(deferPortAllocation: true);
            IDataTable table = CreateConnectionsTable(database);
            SetPrivateField(controller, "_dataTable", table);
            return (controller, table);
        }

        // A buffered response is recorded as its script left it, which is what the client receives, with its trailers.
        [Fact]
        public async Task BufferedResponse_RowHasTheScriptChangesAndTheTrailers()
        {
            await using var capture = new ProxiedCapture();
            await capture.EnableScriptAsync("Params.Response.Status = \"503\";");
            ClientRequest request = await capture.RequestAsync("/buffered");
            ServerResponse response = StreamedResponse(request, "complete");
            response.Trailers.Add("x-checksum", "abc123");

            bool sent = await capture.Proxy.RaiseReceivedWebResponseAsync(
                1001, request, response, CancellationToken.None);

            Assert.True(sent);
            Assert.Equal("503", response.Status);
            var row = new ProxyConnectionModel(capture.Row);
            Assert.Equal("503", row.Status);
            Assert.Equal(("x-checksum: abc123\r\n", 0L), (row.ResponseTrailers, row.ResponseBodyTruncatedAt));
            Assert.Empty(capture.Warnings);
        }

        private static ServerResponse StreamedResponse(ClientRequest request, string body)
        {
            var response = new ServerResponse
            {
                RequestNumber = request.RequestNumber,
                Version = "HTTP/1.1",
                Status = "200",
                StatusDescription = "OK",
                BodyBytes = System.Text.Encoding.ASCII.GetBytes(body),
            };
            response.ContentHeaders["Content-Type"] = "text/event-stream";
            return response;
        }

        // A capture table holds live sessions beside imported ones, as XMAT's does. A live session is recorded with no
        // known header loss, and adding it changes no other row: an imported session from an archive that doesn't record
        // its header history keeps an unknown one, and one whose header lines the import left out stays uninspectable even
        // though its archive says that nothing was lost.
        [Fact]
        public async Task LiveSessions_RecordNoKnownHeaderLoss_AndLeaveImportedHistoriesAsTheyAre()
        {
            await using var capture = new ProxiedCapture();
            foreach ((bool malformedLine, string history) in new[] { (false, (string)null), (true, "0") })
            {
                ProxyConnectionModel imported = ImportedFrame(malformedLine, history);
                capture.Table.AddRow(imported.ToDataTableValues("imported", capture.Table));
            }

            await capture.RequestAsync("/live");

            Assert.Equal(
                new object[] { -1L, 1L, 0L },
                capture.Table.Dataset.DataRecords.Select(row =>
                    ((IRawDataRecord)row).TryReadRaw("HeadersUninspectable", out object stored) ? stored : null));
        }

        // One frame of a Fiddler archive, imported: a GET whose request may have a malformed header line, with the given
        // x-xmat-headers-uninspectable flag or none.
        private static ProxyConnectionModel ImportedFrame(bool malformedLine, string history)
        {
            var flags = new List<KeyValuePair<string, string>>
            {
                new("x-clientip", Operations.Analysis.ProcessCaptures.SazClientIp),
            };
            if (history != null)
            {
                flags.Add(new("x-xmat-headers-uninspectable", history));
            }
            using var request = new MemoryStream(System.Text.Encoding.ASCII.GetBytes(
                "GET / HTTP/1.1\r\nHost: example.test\r\n" + (malformedLine ? "x session-token: value\r\n" : "") + "\r\n"));
            using var metadata = new MemoryStream(
                System.Text.Encoding.UTF8.GetBytes(Operations.Analysis.ProcessCaptures.Metadata(1, flags)));
            using var response = new MemoryStream(
                System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 0\r\n\r\n"));
            return FiddlerSazHandler.FromFiddlerFrame(1, request, metadata, response);
        }

        // A controller attached to a real proxy that is not listening, with a capture table of its own: the proxy's raise
        // methods run the controller's handlers as they do for live traffic.
        private sealed class ProxiedCapture : IAsyncDisposable
        {
            private readonly SqLtDatabase _database = new();
            private readonly IDataTable _table;
            private readonly RecordingTable _recording;
            private readonly AsyncOperationTracker _callbacks;
            private readonly ConcurrentQueue<(LogLevel Level, string Message)> _log = new();

            internal ProxiedCapture(TimeSpan? scriptExecutionDeadline = null)
            {
                _database.Initialize();
                Proxy = new WebServiceProxy();
                Controller = new WebServiceDeviceCaptureController(
                    "streaming-test",
                    DeviceType.GenericProxyDevice,
                    false,
                    new ProxyPortPool(),
                    scriptExecutionDeadline: scriptExecutionDeadline,
                    proxyFactory: () => Proxy);
                Controller.Initialize(deferPortAllocation: true);
                _table = CreateConnectionsTable(_database);
                _recording = new RecordingTable(_table);
                SetPrivateField(Controller, "_dataTable", _recording);
                Controller.LogObserver = (level, message) => _log.Enqueue((level, message));
                _callbacks = CallbacksOf(Controller);
                _callbacks.StartAccepting();
            }

            internal WebServiceProxy Proxy { get; }
            internal WebServiceDeviceCaptureController Controller { get; }
            internal IDataTable Table => _table;
            internal IDataRecord Row => Assert.Single(_table.Dataset.DataRecords);
            internal IReadOnlyCollection<string> Warnings => Logged(LogLevel.WARN);
            internal IReadOnlyCollection<string> Errors => Logged(LogLevel.ERROR);

            // The fields of each row update, in order.
            internal ConcurrentQueue<IReadOnlyCollection<string>> Updates => _recording.Updates;
            internal int PointReads => _recording.PointReads;

            internal async Task EnableScriptAsync(string script)
            {
                ScriptModel model = Controller.Scripts[WebServiceCaptureScriptableEventType.WebResponse];
                model.Script = script;
                Assert.Equal(
                    ScriptActivationResult.Enabled,
                    await model.EnableScriptAsync<WebServiceCaptureScriptParams>());
            }

            internal async Task<ClientRequest> RequestAsync(string path)
            {
                var request = new ClientRequest
                {
                    RequestNumber = 1,
                    Version = "HTTP/1.1",
                    Scheme = "http",
                    Host = "example.test",
                    Port = 80,
                    Method = "GET",
                    Path = path,
                };
                Assert.True(await Proxy.RaiseReceivedWebRequestAsync(1001, request, CancellationToken.None));
                return request;
            }

            public async ValueTask DisposeAsync()
            {
                using (_database)
                {
                    await _callbacks.StopAcceptingAndWaitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
            }

            private string[] Logged(LogLevel level) =>
                _log.Where(entry => entry.Level == level).Select(entry => entry.Message).ToArray();
        }

        // Records the fields of every row update; otherwise the table it wraps.
        private sealed class RecordingTable : IDataTable
        {
            private readonly IDataTable _inner;
            private readonly RecordingDataset _dataset;

            internal RecordingTable(IDataTable inner)
            {
                _inner = inner;
                _dataset = new(inner.Dataset);
            }

            internal ConcurrentQueue<IReadOnlyCollection<string>> Updates { get; } = new();
            internal int PointReads => _dataset.PointReads;

            public event Action<IDataTable, long> RowAdded
            {
                add => _inner.RowAdded += value;
                remove => _inner.RowAdded -= value;
            }

            public event Action<IDataTable, long> RowUpdated
            {
                add => _inner.RowUpdated += value;
                remove => _inner.RowUpdated -= value;
            }

            public event Action<IDataTable, long> RowsRemoved
            {
                add => _inner.RowsRemoved += value;
                remove => _inner.RowsRemoved -= value;
            }

            public string Name => _inner.Name;
            public IDataset Dataset => _dataset;
            public IDataset Subset(params string[] fieldNames) => _inner.Subset(fieldNames);
            public long AddRow(params object[] fieldValueArgs) => _inner.AddRow(fieldValueArgs);
            public void RemoveRowsWhere(params IFieldValue[] fieldNamesAndValues) =>
                _inner.RemoveRowsWhere(fieldNamesAndValues);

            public void UpdateRow(long rowId, params IFieldValue[] fieldNamesAndValues)
            {
                Updates.Enqueue(fieldNamesAndValues.Select(field => field.Name).ToArray());
                _inner.UpdateRow(rowId, fieldNamesAndValues);
            }
        }

        private sealed class RecordingDataset(IDataset inner) : IDataset
        {
            internal int PointReads { get; private set; }

            public IEnumerable<IFieldDefinition> FieldDefs => inner.FieldDefs;
            public IEnumerable<IDataRecord> DataRecords => inner.DataRecords;

            public IEnumerable<IDataRecord> DataRecordsFrom(long firstRowId)
            {
                PointReads++;
                return inner.DataRecordsFrom(firstRowId);
            }

            public IEnumerable<IDataRecord> DataRecordsFrom(long firstRowId, int limit)
            {
                PointReads++;
                return inner.DataRecordsFrom(firstRowId, limit);
            }

            public IEnumerable<IDataRecord> DataRecordsWhen(params IFieldValue[] fieldNamesAndValues) =>
                inner.DataRecordsWhen(fieldNamesAndValues);
        }

        // Admits one request while it starts, then fails to start. Like WebServiceProxy, it completes the capture of the
        // stream it forwarded for that request while it stops, after the stop has begun or, given STOPPED, once that
        // completes; a stop requested again joins the one in progress.
        private sealed class FinalizingProxy(Task stopped = null) : IWebServiceProxy
        {
            private readonly ClientRequest _request = new()
            {
                RequestNumber = 1,
                Version = "HTTP/1.1",
                Scheme = "http",
                Host = "example.test",
                Port = 80,
                Method = "GET",
                Path = "/events",
            };

            internal bool? Finalized { get; private set; }
            internal Task Stopping { get; private set; }

#pragma warning disable CS0067
            public event EventHandler<InitialConnectionEventArgs> ReceivedInitialConnection;
            public event EventHandler<SslConnectionRequestEventArgs> ReceivedSslConnectionRequest;
            public event EventHandler<SslConnectionCompletionEventArgs> CompletedSslConnectionRequest;
            public event EventHandler<ConnectionFailureEventArgs> FailedSslConnectionRequest;
            public event EventHandler<HttpRequestEventArgs> ReceivedWebRequest;
            public event EventHandler<HttpResponseEventArgs> ReceivedWebResponse;
            public event EventHandler<WebSocketOpenedEventArgs> WebSocketOpened;
            public event EventHandler<WebSocketMessageEventArgs> WebSocketMessage;
            public event EventHandler<WebSocketClosedEventArgs> WebSocketClosed;
            public event EventHandler<ConnectionClosedEventArgs> ConnectionClosed;
            public event EventHandler ProxyStopped;
#pragma warning restore CS0067

            public bool IsProxyEnabled => false;
            public BypassListModel BypassList { get; set; }
            public Func<SslConnectionRequestEventArgs, CancellationToken, Task<bool>> SslConnectionRequestPolicyAsync { get; set; }
            public Func<HttpRequestEventArgs, CancellationToken, Task<bool>> WebRequestPolicyAsync { get; set; }
            public Func<HttpResponseEventArgs, CancellationToken, Task<bool>> WebResponsePolicyAsync { get; set; }

            public async Task StartProxyAsync(WebServiceProxyOptions options, CancellationToken cancellationToken = default)
            {
                _ = options;
                Assert.True(await WebRequestPolicyAsync(
                    new HttpRequestEventArgs
                    {
                        ConnectionID = 1001,
                        Timestamp = DateTime.Now,
                        Request = _request,
                        AcceptRequest = true,
                    },
                    cancellationToken));
                throw new InvalidOperationException("The proxy did not start.");
            }

            public Task StopProxyAsync(IProgress<WebProxyStopProgress> progress = null)
            {
                _ = progress;
                return Stopping ??= Task.Run(async () =>
                {
                    await (stopped ?? Task.Delay(100));
                    Finalized = await WebResponsePolicyAsync(
                        new HttpResponseEventArgs
                        {
                            ConnectionID = 1001,
                            Timestamp = DateTime.Now,
                            Request = _request,
                            Response = StreamedResponse(_request, "data: first"),
                            SendResponse = true,
                            ResponseForwarded = true,
                        },
                        CancellationToken.None);
                });
            }

            public Task RecheckSslConnectionsAsync(
                Func<SslConnectionRequestEventArgs, CancellationToken, Task<bool>> policy,
                Action<Action> applyRejection,
                CancellationToken cancellationToken = default) => Task.CompletedTask;

            public void Reset()
            {
            }
        }

        private static IDataRecord CreateAnalyzableRecord(string deviceName)
        {
            var requestTime = DateTime.UtcNow;
            return new TestDataRecord(
                1,
                new Dictionary<string, long>
                {
                    [WebServiceCaptureMethod.FieldKey_RequestNumber] = 1,
                    [WebServiceCaptureMethod.FieldKey_ConnectionId] = 1
                },
                new Dictionary<string, string>
                {
                    [WebServiceCaptureMethod.FieldKey_DeviceName] = deviceName,
                    [WebServiceCaptureMethod.FieldKey_RequestTimestamp] = requestTime.ToString("o"),
                    [WebServiceCaptureMethod.FieldKey_ResponseTimestamp] = requestTime.AddMilliseconds(100).ToString("o"),
                    [WebServiceCaptureMethod.FieldKey_RequestScheme] = "https",
                    [WebServiceCaptureMethod.FieldKey_RequestHost] = "profile.xboxlive.com",
                    [WebServiceCaptureMethod.FieldKey_RequestPort] = "443",
                    [WebServiceCaptureMethod.FieldKey_RequestMethod] = "GET",
                    [WebServiceCaptureMethod.FieldKey_RequestPath] = "/users/me",
                    [WebServiceCaptureMethod.FieldKey_RequestStatus] = "200",
                    [WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders] =
                        "GET /users/me HTTP/1.1\r\n" +
                        "Host: profile.xboxlive.com\r\n" +
                        "x-xbl-api-build-version: adk\r\n\r\n",
                    [WebServiceCaptureMethod.FieldKey_RequestBody] = string.Empty,
                    [WebServiceCaptureMethod.FieldKey_ResponseLineAndHeaders] = string.Empty,
                    [WebServiceCaptureMethod.FieldKey_ResponseBody] = string.Empty,
                    [WebServiceCaptureMethod.FieldKey_ClientIP] = "10.0.0.1"
                });
        }

        private static IDataTable CreateConnectionsTable(SqLtDatabase database) => database.CreateTable(
            WebServiceCaptureMethod.TableName,
            WebProxyCaptureSchema.CreateFields());

        // A row given by column name; every other column of the current schema gets its default.
        private static long AddConnectionRow(IDataTable table, long requestNumber, long connectionId)
        {
            var values = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                [WebServiceCaptureMethod.FieldKey_DeviceName] = "test-console",
                [WebServiceCaptureMethod.FieldKey_RequestNumber] = requestNumber,
                [WebServiceCaptureMethod.FieldKey_ConnectionId] = connectionId,
                [WebServiceCaptureMethod.FieldKey_RequestTimestamp] = "2026-11-03T20:00:00.0000000Z",
                [WebServiceCaptureMethod.FieldKey_RequestScheme] = "https",
                [WebServiceCaptureMethod.FieldKey_RequestHost] = "example.test",
                [WebServiceCaptureMethod.FieldKey_RequestPort] = "443",
                [WebServiceCaptureMethod.FieldKey_RequestMethod] = "GET",
                [WebServiceCaptureMethod.FieldKey_RequestPath] = "/",
                [WebServiceCaptureMethod.FieldKey_RequestLineAndHeaders] = "GET / HTTP/1.1",
                [WebServiceCaptureMethod.FieldKey_ClientIP] = "test-console",
            };
            return table.AddRow(WebProxyCaptureSchema.Fields
                .Select(field => values.TryGetValue(field.Name, out object value)
                    ? value
                    : field.ValueType == typeof(long) ? 0L : string.Empty)
                .ToArray());
        }

        private static void SetPrivateField(object target, string name, object value)
        {
            typeof(WebServiceDeviceCaptureController).GetField(name, BindingFlags.Instance |
                BindingFlags.NonPublic).SetValue(target, value);
        }

        private sealed class TestDataset :
            IDataset,
            IRawCaptureDataset,
            ICaptureTextSourceProvider
        {
            private readonly IDataRecord _record;

            public IEnumerable<IFieldDefinition> FieldDefs => Array.Empty<IFieldDefinition>();
            public IEnumerable<IDataRecord> DataRecords => new[] { _record };
            public IReadOnlyList<SqLtSchemaColumn> Columns => Array.Empty<SqLtSchemaColumn>();
            public int FilteredReadCount { get; private set; }
            internal bool RejectFilteredReads { get; set; }
            public CaptureTextSource CaptureTextSource { get; }

            internal TestDataset(
                IDataRecord record,
                CaptureTextSource captureTextSource = null)
            {
                _record = record;
                CaptureTextSource =
                    captureTextSource ??
                    global::XMAT.DataAbstractionLayer.CaptureTextSource.Unknown;
            }

            public IEnumerable<IDataRecord> DataRecordsFrom(long firstRowId)
            {
                return DataRecords;
            }

            public IEnumerable<IDataRecord> DataRecordsFrom(long firstRowId, int limit)
            {
                return DataRecords.Take(limit);
            }

            public IEnumerable<IDataRecord> DataRecordsWhen(params IFieldValue[] fieldNamesAndValues)
            {
                if (RejectFilteredReads)
                {
                    throw new InvalidOperationException("The loaded payload was materialized while freezing metadata.");
                }
                FilteredReadCount++;

                var deviceFilter = fieldNamesAndValues.FirstOrDefault(
                    field => field.Name == WebServiceCaptureMethod.FieldKey_DeviceName);
                return deviceFilter?.Value as string == _record.Str(WebServiceCaptureMethod.FieldKey_DeviceName)
                    ? DataRecords
                    : Array.Empty<IDataRecord>();
            }
        }

        private sealed class TestDataRecord : IDataRecord
        {
            private readonly IReadOnlyDictionary<string, long> _integerValues;
            private readonly IReadOnlyDictionary<string, string> _stringValues;

            public int RowId { get; }

            internal TestDataRecord(
                int rowId,
                IReadOnlyDictionary<string, long> integerValues,
                IReadOnlyDictionary<string, string> stringValues)
            {
                RowId = rowId;
                _integerValues = integerValues;
                _stringValues = stringValues;
            }

            public long Int(string fieldName)
            {
                return _integerValues.TryGetValue(fieldName, out var value) ? value : 0;
            }

            public string Str(string fieldName)
            {
                return _stringValues.TryGetValue(fieldName, out var value) ? value : string.Empty;

            }
        }
    }
}
