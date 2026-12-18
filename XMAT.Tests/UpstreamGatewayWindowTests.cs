// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;

namespace XMAT.Tests
{
    [Collection(CaptureUiApplicationCollection.Name)]
    public sealed class UpstreamGatewayWindowTests(CaptureUiApplicationFixture application)
    {
        [Fact]
        public void DialogReturnsOneValidatedRouteModelAndShowsNoFallbackDisclosure()
        {
            application.Run(owner =>
            {
                var dialog = new UpstreamGatewayWindow(
                    new CaptureGatewaySettings(CaptureGatewayKind.Direct),
                    Array.Empty<GatewayCredentialMetadata>(),
                    new NoCredentialOperations())
                {
                    Owner = owner,
                };
                dialog.Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
                {
                    dialog.UpstreamChoice.IsChecked = true;
                    dialog.Endpoint.Text = "http://127.0.0.1:18080";
                    dialog.Timeout.Text = "12";
                    dialog.ApplyButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }));

                Assert.True(dialog.ShowDialog());
                Assert.Equal(
                    new CaptureGatewaySettings(
                        CaptureGatewayKind.Upstream,
                        "http://127.0.0.1:18080",
                        ConnectTimeoutSeconds: 12),
                    dialog.SelectedSettings);
                Assert.Contains("never falls back", dialog.Disclosure.Text, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(Localization.GetLocalizedString("GATEWAY_WINDOW_TITLE"), dialog.Title);
                Assert.Equal(Localization.GetLocalizedString("GATEWAY_APPLY"), dialog.ApplyButton.Content);
                Assert.NotEqual(
                    Localization.GetLocalizedString("GATEWAY_TITLE"),
                    Localization.GetLocalizedString("GATEWAY_MESSAGE_CAPTION"));
            });
        }

        [Theory]
        [InlineData(CaptureGatewayFailure.TargetNotFound, "GATEWAY_FAILURE_TARGET_NOT_FOUND")]
        [InlineData(CaptureGatewayFailure.UnsupportedCapture, "GATEWAY_FAILURE_UNSUPPORTED")]
        [InlineData(CaptureGatewayFailure.ReadOnlyCapture, "GATEWAY_FAILURE_READ_ONLY")]
        [InlineData(CaptureGatewayFailure.CaptureRunning, "GATEWAY_FAILURE_RUNNING")]
        [InlineData(CaptureGatewayFailure.CaptureBusy, "GATEWAY_FAILURE_BUSY")]
        [InlineData(CaptureGatewayFailure.SourceChanged, "GATEWAY_FAILURE_SOURCE_CHANGED")]
        [InlineData(CaptureGatewayFailure.InvalidConfiguration, "GATEWAY_FAILURE_INVALID")]
        [InlineData(CaptureGatewayFailure.InvalidCredential, "GATEWAY_FAILURE_CREDENTIAL_INVALID")]
        [InlineData(CaptureGatewayFailure.CredentialUnavailable, "GATEWAY_FAILURE_CREDENTIAL_UNAVAILABLE")]
        [InlineData(CaptureGatewayFailure.CredentialInUse, "GATEWAY_FAILURE_CREDENTIAL_IN_USE")]
        [InlineData(CaptureGatewayFailure.CredentialCapacityExceeded, "GATEWAY_FAILURE_CREDENTIAL_FULL")]
        [InlineData(CaptureGatewayFailure.CredentialStoreUnavailable, "GATEWAY_FAILURE_CREDENTIAL_STORE")]
        [InlineData(CaptureGatewayFailure.PersistenceFailed, "GATEWAY_FAILURE_PERSISTENCE")]
        public void GatewayFailuresUseLocalizedMessages(CaptureGatewayFailure failure, string resource)
        {
            Localization.LoadLanguage("en-us");

            string message = CaptureConnectionView.GatewayFailureMessage(failure);

            Assert.Equal(Localization.GetLocalizedString(resource), message);
            Assert.DoesNotContain(failure.ToString(), message, StringComparison.Ordinal);
            Assert.Equal(
                Localization.GetLocalizedString("GATEWAY_FAILURE_UNEXPECTED"),
                CaptureConnectionView.GatewayUnexpectedFailureMessage());
        }

        [Fact]
        public void WrongThreadCredentialMutexReleaseLogsOneSanitizedDiagnostic()
        {
            application.Run(_ =>
            {
                string marker = LogMarker();
                var mutex = new Mutex();
                Assert.True(mutex.WaitOne(TimeSpan.FromSeconds(5)));
                var lease = new GatewayCredentialStore.StoreMutex(mutex);
                try
                {
                    WpfTestHost.Complete(
                        Task.Run(() =>
                        {
                            lease.Dispose();
                            lease.Dispose();
                        }),
                        TimeSpan.FromSeconds(5));
                    lease.Dispose();

                    string logged = LoggedSince(marker);
                    Assert.Equal(
                        1,
                        logged.Split(
                            GatewayCredentialStore.StoreMutex.ReleaseFailureDiagnostic,
                            StringSplitOptions.None).Length - 1);
                }
                finally
                {
                    lease.Dispose();
                }
            });
        }

        [Fact]
        public void UnownedCredentialMutexReleaseLogsOneSanitizedDiagnostic()
        {
            application.Run(_ =>
            {
                string marker = LogMarker();
                var unowned = new GatewayCredentialStore.StoreMutex(new Mutex());

                unowned.Dispose();
                unowned.Dispose();

                string logged = LoggedSince(marker);
                Assert.Equal(
                    1,
                    logged.Split(
                        GatewayCredentialStore.StoreMutex.ReleaseFailureDiagnostic,
                        StringSplitOptions.None).Length - 1);
            });
        }

        [Theory]
        [InlineData(CaptureGatewayFailure.InvalidCredential, "GATEWAY_FAILURE_CREDENTIAL_INVALID")]
        [InlineData(CaptureGatewayFailure.CredentialCapacityExceeded, "GATEWAY_FAILURE_CREDENTIAL_FULL")]
        public void CredentialProvisionShowsItsSpecificLocalizedFailure(CaptureGatewayFailure failure, string resource)
        {
            application.Run(owner =>
            {
                var dialog = new UpstreamGatewayWindow(
                    new CaptureGatewaySettings(CaptureGatewayKind.Direct),
                    Array.Empty<GatewayCredentialMetadata>(),
                    new FailingCredentialOperations(failure))
                {
                    Owner = owner,
                };
                char[] password = "credential-password".ToCharArray();
                try
                {
                    WpfTestHost.Complete(
                        dialog.ProvisionCredentialAsync("alias", "https://127.0.0.1:18443", "user", password),
                        TimeSpan.FromSeconds(5));

                    Assert.Equal(Localization.GetLocalizedString(resource), dialog.ValidationMessage.Text);
                }
                finally
                {
                    Array.Clear(password);
                    dialog.Close();
                }
            });
        }

        [Fact]
        public void ClosingDuringCredentialProvisionCancelsAndClosesAfterTheAddEnds()
        {
            application.Run(owner =>
            {
                var operations = new HoldingCredentialOperations();
                var dialog = new UpstreamGatewayWindow(
                    new CaptureGatewaySettings(CaptureGatewayKind.Direct),
                    Array.Empty<GatewayCredentialMetadata>(),
                    operations)
                {
                    Owner = owner,
                };
                dialog.Show();
                char[] password = "credential-password".ToCharArray();
                try
                {
                    Task adding = dialog.ProvisionCredentialAsync("alias", "https://127.0.0.1:18443", "user", password);
                    WpfTestHost.Complete(operations.Entered, TimeSpan.FromSeconds(5));

                    Assert.True(dialog.IsCredentialAddBusy);
                    Assert.False(dialog.AddCredentialButton.IsEnabled);
                    Assert.False(dialog.ApplyButton.IsEnabled);
                    Assert.True(dialog.CancelButton.IsEnabled);

                    dialog.Close();
                    WpfTestHost.Complete(operations.CancellationEntered, TimeSpan.FromSeconds(5));
                    WpfTestHost.Pump();
                    Assert.True(dialog.IsVisible);
                    Assert.True(dialog.IsCredentialAddBusy);
                    Assert.True(operations.CancellationObserved);
                    Assert.Equal(1, operations.CancellationCount);
                    Assert.Null(Record.Exception(() => dialog.Close()));
                    WpfTestHost.Pump();
                    Assert.True(dialog.IsVisible);
                    Assert.True(dialog.IsCredentialAddBusy);
                    Assert.Equal(1, operations.CancellationCount);

                    operations.Release();
                    WpfTestHost.Complete(adding, TimeSpan.FromSeconds(5));
                    WpfTestHost.Pump();

                    Assert.False(dialog.IsVisible);
                }
                finally
                {
                    operations.Release();
                    Array.Clear(password);
                    if (dialog.IsVisible)
                    {
                        dialog.Close();
                    }
                }
            });
        }

        private class NoCredentialOperations : ICaptureGatewayOperations
        {
            public Task<CaptureGatewayState> GetAsync(Guid captureId, CancellationToken cancellationToken = default) =>
                throw new NotSupportedException();

            public Task<CaptureGatewaySetResult> SetAsync(
                Guid captureId,
                long expectedRevision,
                CaptureGatewaySettings settings,
                CancellationToken cancellationToken = default) => throw new NotSupportedException();

            public Task<IReadOnlyList<GatewayCredentialMetadata>> ListCredentialsAsync(
                CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyList<GatewayCredentialMetadata>>(Array.Empty<GatewayCredentialMetadata>());

            public virtual Task<(GatewayCredentialMetadata Credential, CaptureGatewayFailure Failure)>
                ProvisionBasicCredentialAsync(
                    string alias,
                    string endpoint,
                    string userName,
                    ReadOnlyMemory<char> password,
                    CancellationToken cancellationToken = default) => throw new NotSupportedException();
        }

        private sealed class HoldingCredentialOperations : NoCredentialOperations
        {
            private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource _cancellationEntered =
                new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

            internal Task Entered => _entered.Task;
            internal Task CancellationEntered => _cancellationEntered.Task;
            internal bool CancellationObserved { get; private set; }
            internal int CancellationCount { get; private set; }

            internal void Release() => _release.TrySetResult();

            public override async Task<(
                GatewayCredentialMetadata Credential,
                CaptureGatewayFailure Failure)> ProvisionBasicCredentialAsync(
                    string alias,
                    string endpoint,
                    string userName,
                    ReadOnlyMemory<char> password,
                    CancellationToken cancellationToken = default)
            {
                _entered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    CancellationObserved = true;
                    CancellationCount++;
                    _cancellationEntered.TrySetResult();
                    await _release.Task;
                    throw;
                }
                return default;
            }
        }

        private sealed class FailingCredentialOperations(CaptureGatewayFailure failure) : NoCredentialOperations
        {
            public override Task<(
                GatewayCredentialMetadata Credential,
                CaptureGatewayFailure Failure)> ProvisionBasicCredentialAsync(
                    string alias,
                    string endpoint,
                    string userName,
                    ReadOnlyMemory<char> password,
                    CancellationToken cancellationToken = default) =>
                Task.FromResult<(GatewayCredentialMetadata, CaptureGatewayFailure)>((null, failure));
        }

        private static string LogMarker()
        {
            string marker = nameof(UpstreamGatewayWindowTests) + " marker " + Guid.NewGuid().ToString("N");
            PublicUtilities.AppLog(LogLevel.INFO, marker);
            return marker;
        }

        private static string LoggedSince(string marker)
        {
            string end = LogMarker();
            string path = Path.Join(PublicUtilities.StorageDirectoryPath, "Logs", "application.log");
            var waited = Stopwatch.StartNew();
            while (true)
            {
                string text;
                using (var file = new FileStream(
                    path,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(file))
                {
                    text = reader.ReadToEnd();
                }
                int start = text.IndexOf(marker, StringComparison.Ordinal);
                int stop = start < 0 ? -1 : text.IndexOf(end, start, StringComparison.Ordinal);
                if (stop >= 0)
                {
                    return text[(start + marker.Length)..stop];
                }
                Assert.True(waited.Elapsed < TimeSpan.FromSeconds(20), path + " did not record the markers in time.");
                WpfTestHost.Pump();
                Thread.Sleep(10);
            }
        }
    }
}
