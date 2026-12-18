// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using XMAT.ApplicationServices;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;
using static XMAT.Tests.CaptureDeviceTestData;

namespace XMAT.Tests
{
    [Collection(CaptureUiApplicationCollection.Name)]
    public sealed class CaptureGatewayOperationsTests(CaptureUiApplicationFixture application)
    {
        [Fact]
        public void Set_ChangesRevisionOnceAndANoOpChangesNothing()
        {
            application.Run(_ =>
            {
                using var setup = new CaptureDeviceTestData();
                CaptureDeviceChange added = setup.Add(new(CaptureDeviceKind.GenericProxyDevice, CaptureType.WebProxy));
                CaptureDeviceChange other = setup.Add(new(
                    CaptureDeviceKind.WindowsHandheldOrRemoteDevice,
                    CaptureType.WebProxy));
                int saves = 0;
                var operations = new CaptureGatewayOperations(setup.Model, new EmptyCredentialStore(), () =>
                {
                    saves++;
                    return Task.CompletedTask;
                });
                var desired = new CaptureGatewaySettings(
                    CaptureGatewayKind.Upstream,
                    "http://127.0.0.1:18080",
                    ConnectTimeoutSeconds: 12);
                WebServiceDeviceCaptureController proxy = setup.Created[0].Proxy;
                int notifications = 0;
                proxy.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == WebServiceDeviceCaptureController.GatewayConfigurationChanged)
                    {
                        notifications++;
                    }
                };

                CaptureGatewaySetResult result = Complete(operations.SetAsync(
                    added.CaptureId,
                    added.Revision,
                    desired));

                Assert.True(result.Succeeded);
                Assert.True(result.Changed);
                Assert.True(result.Persisted);
                Assert.Equal(1, saves);
                Assert.Equal(added.Revision + 1, result.Revision);
                Assert.Equal(1, notifications);
                Assert.Equal(desired, Complete(operations.GetAsync(added.CaptureId)).Settings);
                Assert.True(proxy.UsesUpstreamGateway);
                Assert.Equal(CaptureGatewayKind.Direct, Complete(operations.GetAsync(other.CaptureId)).Settings.Kind);

                CaptureGatewaySetResult noOp = Complete(operations.SetAsync(added.CaptureId, result.Revision, desired));

                Assert.True(noOp.Succeeded);
                Assert.False(noOp.Changed);
                Assert.True(noOp.Persisted);
                Assert.Equal(result.Revision, noOp.Revision);
                Assert.Equal(1, saves);
                Assert.Equal(1, notifications);
            });
        }

        [Fact]
        public void Set_PersistenceFailureRestoresTheExactPreviousRoute()
        {
            application.Run(_ =>
            {
                using var setup = new CaptureDeviceTestData();
                CaptureDeviceChange added = setup.Add(new(CaptureDeviceKind.GenericProxyDevice, CaptureType.WebProxy));
                var operations = new CaptureGatewayOperations(
                    setup.Model,
                    new EmptyCredentialStore(),
                    () => throw new IOException("synthetic save failure"));

                CaptureGatewaySetResult result = Complete(operations.SetAsync(
                    added.CaptureId,
                    added.Revision,
                    new(CaptureGatewayKind.Upstream, "http://127.0.0.1:18080")));

                Assert.Equal(CaptureGatewayFailure.PersistenceFailed, result.Failure);
                Assert.False(result.Changed);
                Assert.False(result.Persisted);
                Assert.False(setup.Created.Single().Proxy.UsesUpstreamGateway);
                Assert.Equal(CaptureGatewayKind.Direct, Complete(operations.GetAsync(added.CaptureId)).Settings.Kind);
            });
        }

        [Fact]
        public void Set_RefusesRunningStaleAndInvalidRequestsWithoutSaving()
        {
            application.Run(_ =>
            {
                using var setup = new CaptureDeviceTestData();
                CaptureDeviceChange added = setup.Add(new(CaptureDeviceKind.GenericProxyDevice, CaptureType.WebProxy));
                int saves = 0;
                var operations = new CaptureGatewayOperations(setup.Model, new EmptyCredentialStore(), () =>
                {
                    saves++;
                    return Task.CompletedTask;
                });
                WebServiceDeviceCaptureController proxy = setup.Created.Single().Proxy;
                proxy.IsRunning = true;
                CaptureDescriptor runningCapture = setup.Model.CaptureCatalog.DescribeTarget(setup.Created.Single());
                CaptureGatewaySetResult running = Complete(operations.SetAsync(
                    added.CaptureId,
                    runningCapture.Revision,
                    new(CaptureGatewayKind.Direct)));
                Assert.Equal(CaptureGatewayFailure.CaptureRunning, running.Failure);
                proxy.IsRunning = false;

                CaptureDescriptor current = setup.Model.CaptureCatalog.DescribeTarget(setup.Created.Single());
                CaptureGatewayException stale = Assert.Throws<CaptureGatewayException>(() =>
                    Complete(operations.SetAsync(added.CaptureId, added.Revision, new(CaptureGatewayKind.Direct))));
                Assert.Equal(CaptureGatewayFailure.SourceChanged, stale.Failure);
                CaptureGatewaySetResult invalid = Complete(operations.SetAsync(
                    added.CaptureId,
                    current.Revision,
                    new(CaptureGatewayKind.Upstream, "http://127.1:8080")));
                Assert.Equal(CaptureGatewayFailure.InvalidConfiguration, invalid.Failure);
                Assert.Equal(0, saves);
            });
        }

        [Theory]
        [InlineData(nameof(GatewayCredentialFailure.Invalid), CaptureGatewayFailure.InvalidCredential)]
        [InlineData(
            nameof(GatewayCredentialFailure.CapacityExceeded),
            CaptureGatewayFailure.CredentialCapacityExceeded)]
        public void ProvisionCredentialDistinguishesInvalidInputFromAFullStore(
            string storeFailure,
            CaptureGatewayFailure expected)
        {
            application.Run(_ =>
            {
                using var setup = new CaptureDeviceTestData();
                var operations = new CaptureGatewayOperations(
                    setup.Model,
                    new EmptyCredentialStore(Enum.Parse<GatewayCredentialFailure>(storeFailure)),
                    () => Task.CompletedTask);
                char[] password = "credential-password".ToCharArray();
                try
                {
                    var (_, failure) = Complete(
                        operations.ProvisionBasicCredentialAsync("alias", "https://127.0.0.1:18443", "user", password));

                    Assert.Equal(expected, failure);
                }
                finally
                {
                    Array.Clear(password);
                }
            });
        }

        private sealed class EmptyCredentialStore : IGatewayCredentialStore
        {
            private readonly GatewayCredentialFailure _provisionFailure;

            internal EmptyCredentialStore(
                GatewayCredentialFailure provisionFailure = GatewayCredentialFailure.StoreUnavailable)
            {
                _provisionFailure = provisionFailure;
            }

            public GatewayCredentialFailure Provision(
                string alias,
                GatewayEndpoint endpoint,
                string userName,
                ReadOnlySpan<char> password,
                out GatewayCredentialDescriptor descriptor)
            {
                descriptor = null;
                return _provisionFailure;
            }

            public GatewayCredentialFailure List(out IReadOnlyList<GatewayCredentialDescriptor> descriptors)
            {
                descriptors = Array.Empty<GatewayCredentialDescriptor>();
                return GatewayCredentialFailure.None;
            }

            public GatewayCredentialFailure Resolve(
                Guid id,
                GatewayEndpoint endpoint,
                out GatewayCredentialSnapshot snapshot)
            {
                snapshot = null;
                return GatewayCredentialFailure.NotFound;
            }

            public GatewayCredentialFailure Remove(Guid id) => GatewayCredentialFailure.NotFound;
        }
    }
}
