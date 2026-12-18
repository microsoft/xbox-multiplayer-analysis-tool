// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using XMAT.Models;
using XMAT.Operations;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;

namespace XMAT.ApplicationServices
{
    internal sealed record CaptureGatewayOperationRequest(
        Guid CaptureId,
        long ExpectedRevision,
        CaptureGatewaySettings Settings);

    internal sealed class CaptureGatewayOperations :
        ICaptureGatewayOperations,
        IOperation<CaptureGatewayOperationRequest, CaptureGatewaySetResult>
    {
        private readonly CaptureAppModel _model;
        private readonly IGatewayCredentialStore _credentials;
        private readonly Func<Task> _save;

        internal CaptureGatewayOperations(
            CaptureAppModel model,
            IGatewayCredentialStore credentials,
            Func<Task> save = null)
        {
            _model = model ?? throw new ArgumentNullException(nameof(model));
            _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
            _save = save ?? (() => CaptureAppSettings.SerializeAsync(model));
        }

        public Task<CaptureGatewayState> GetAsync(Guid captureId, CancellationToken cancellationToken = default) =>
            WithTargetAsync(captureId, null, (target, descriptor) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                WebServiceDeviceCaptureController proxy = DemandProxy(target);
                return Task.FromResult(State(descriptor, proxy));
            });

        public async Task<CaptureGatewaySetResult> SetAsync(
            Guid captureId,
            long expectedRevision,
            CaptureGatewaySettings settings,
            CancellationToken cancellationToken = default)
        {
            OperationResult<CaptureGatewaySetResult> result =
                await ExecuteAsync(
                    new(captureId, expectedRevision, settings),
                    OperationContext.None,
                    cancellationToken);
            return result.Value;
        }

        public async Task<OperationResult<CaptureGatewaySetResult>> ExecuteAsync(
            CaptureGatewayOperationRequest request,
            OperationContext context,
            CancellationToken cancellationToken)
        {
            _ = context;
            if (request == null)
            {
                return OperationResult<CaptureGatewaySetResult>.Failure(OperationOutcome.InvalidInput);
            }
            CaptureGatewaySetResult result = await WithTargetAsync(
                request.CaptureId,
                request.ExpectedRevision,
                (target, descriptor) => SetCoreAsync(target, descriptor, request.Settings, cancellationToken));
            return new(Outcome(result.Failure), result, Array.Empty<OperationDiagnostic>());
        }

        public async Task<IReadOnlyList<GatewayCredentialMetadata>> ListCredentialsAsync(
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return await Task.Run(
                () =>
                {
                    GatewayCredentialFailure failure =
                        _credentials.List(out IReadOnlyList<GatewayCredentialDescriptor> credentials);
                    if (failure != GatewayCredentialFailure.None)
                    {
                        throw new CaptureGatewayException(CredentialFailure(failure));
                    }
                    return (IReadOnlyList<GatewayCredentialMetadata>)credentials.Select(ToMetadata).ToArray();
                },
                cancellationToken);
        }

        public async Task<(GatewayCredentialMetadata Credential, CaptureGatewayFailure Failure)>
            ProvisionBasicCredentialAsync(
                string alias,
                string endpoint,
                string userName,
                ReadOnlyMemory<char> password,
                CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!GatewayEndpoint.TryCreate(endpoint, out GatewayEndpoint parsed) || !parsed.IsTls)
            {
                return (null, CaptureGatewayFailure.InvalidConfiguration);
            }
            (GatewayCredentialFailure failure, GatewayCredentialDescriptor descriptor) =
                await Task.Run(
                    () =>
                    {
                        GatewayCredentialFailure result = _credentials.Provision(
                            alias,
                            parsed,
                            userName,
                            password.Span,
                            out GatewayCredentialDescriptor value);
                        return (result, value);
                    },
                    cancellationToken);
            return (descriptor == null ? null : ToMetadata(descriptor), CredentialFailure(failure));
        }

        private async Task<CaptureGatewaySetResult> SetCoreAsync(
            ICaptureDeviceContext target,
            CaptureDescriptor descriptor,
            CaptureGatewaySettings settings,
            CancellationToken cancellationToken)
        {
            WebServiceDeviceCaptureController proxy = DemandProxy(target);
            if (proxy.IsRunning)
            {
                return Result(descriptor, proxy, false, false, CaptureGatewayFailure.CaptureRunning);
            }
            if (proxy.IsTransitioning || !_model.CanModifyCaptureData)
            {
                return Result(descriptor, proxy, false, false, CaptureGatewayFailure.CaptureBusy);
            }
            if (!TryConfiguration(settings, out CaptureGatewayConfiguration desired))
            {
                return Result(descriptor, proxy, false, false, CaptureGatewayFailure.InvalidConfiguration);
            }
            if (desired is UpstreamGatewayConfiguration
                {
                    CredentialId: Guid credentialId
                } upstream)
            {
                bool available = await Task.Run(() =>
                {
                    GatewayCredentialFailure failure = _credentials.Resolve(
                        credentialId,
                        upstream.Endpoint,
                        out GatewayCredentialSnapshot credential);
                    credential?.Dispose();
                    return failure == GatewayCredentialFailure.None;
                }, cancellationToken);
                CaptureDescriptor afterCredential = _model.CaptureCatalog.DescribeTarget(target);
                if (afterCredential.Revision != descriptor.Revision)
                {
                    return Result(afterCredential, proxy, false, false, CaptureGatewayFailure.SourceChanged);
                }
                if (proxy.IsRunning)
                {
                    return Result(afterCredential, proxy, false, false, CaptureGatewayFailure.CaptureRunning);
                }
                if (proxy.IsTransitioning || !_model.CanModifyCaptureData)
                {
                    return Result(afterCredential, proxy, false, false, CaptureGatewayFailure.CaptureBusy);
                }
                if (!available)
                {
                    return Result(descriptor, proxy, false, false, CaptureGatewayFailure.CredentialUnavailable);
                }
            }

            WebServiceDeviceCaptureController.GatewayParameterSnapshot previous = proxy.SnapshotGatewayParameters();
            if (previous.Configuration == desired)
            {
                return Result(descriptor, proxy, false, true, CaptureGatewayFailure.None);
            }
            if (!_model.TryBeginCaptureDataOperation(out IDisposable lease))
            {
                return Result(descriptor, proxy, false, false, CaptureGatewayFailure.CaptureBusy);
            }

            using (lease)
            {
                cancellationToken.ThrowIfCancellationRequested();
                CaptureDescriptor current = _model.CaptureCatalog.DescribeTarget(target);
                if (current.Revision != descriptor.Revision)
                {
                    return Result(current, proxy, false, false, CaptureGatewayFailure.SourceChanged);
                }

                try
                {
                    proxy.SetGatewayConfiguration(desired);
                    await _save();
                }
                catch (Exception exception) when (!ExceptionUtilities.IsFatal(exception))
                {
                    try
                    {
                        if (proxy.GatewayConfiguration != previous.Configuration || previous.Configuration == null)
                        {
                            proxy.RestoreGatewayParameters(previous);
                        }
                    }
                    catch (Exception rollback) when (!ExceptionUtilities.IsFatal(rollback))
                    {
                        throw new AggregateException(
                            "The gateway setting could not be saved or restored.",
                            exception,
                            rollback);
                    }
                    return Result(
                        _model.CaptureCatalog.DescribeTarget(target),
                        proxy,
                        false,
                        false,
                        CaptureGatewayFailure.PersistenceFailed);
                }

                return Result(
                    _model.CaptureCatalog.DescribeTarget(target),
                    proxy,
                    true,
                    true,
                    CaptureGatewayFailure.None);
            }
        }

        private async Task<T> WithTargetAsync<T>(
            Guid captureId,
            long? expectedRevision,
            Func<ICaptureDeviceContext, CaptureDescriptor, Task<T>> action)
        {
            try
            {
                return await _model.CaptureCatalog.WithTargetAsync(captureId, expectedRevision, action);
            }
            catch (AgentAccessException exception) when (exception.Error == AgentAccessError.OperationNotFound)
            {
                throw new CaptureGatewayException(CaptureGatewayFailure.TargetNotFound);
            }
            catch (AgentAccessException exception) when (exception.Error == AgentAccessError.SourceChanged)
            {
                throw new CaptureGatewayException(CaptureGatewayFailure.SourceChanged);
            }
        }

        private static WebServiceDeviceCaptureController DemandProxy(ICaptureDeviceContext target)
        {
            if (target.IsReadOnly)
            {
                throw new CaptureGatewayException(CaptureGatewayFailure.ReadOnlyCapture);
            }
            if (target.CaptureController is not WebServiceDeviceCaptureController proxy)
            {
                throw new CaptureGatewayException(CaptureGatewayFailure.UnsupportedCapture);
            }
            return proxy;
        }

        private static bool TryConfiguration(
            CaptureGatewaySettings settings,
            out CaptureGatewayConfiguration configuration)
        {
            configuration = null;
            if (settings == null || !Enum.IsDefined(settings.Kind) || !Enum.IsDefined(settings.Authentication))
            {
                return false;
            }
            if (settings.Kind == CaptureGatewayKind.Direct)
            {
                if (settings.Endpoint != null || settings.Authentication != CaptureGatewayAuthentication.None ||
                    settings.CredentialId.HasValue ||
                    settings.ConnectTimeoutSeconds != UpstreamGatewayConfiguration.DefaultConnectTimeoutSeconds)
                {
                    return false;
                }
                configuration = CaptureGatewayConfiguration.Direct;
                return true;
            }
            if (settings.Kind != CaptureGatewayKind.Upstream)
            {
                return false;
            }
            if (!UpstreamGatewayConfiguration.TryCreate(
                settings.Endpoint,
                (GatewayAuthenticationKind)settings.Authentication,
                settings.CredentialId,
                settings.ConnectTimeoutSeconds,
                out UpstreamGatewayConfiguration upstream,
                out _))
            {
                return false;
            }
            configuration = upstream;
            return true;
        }

        private static CaptureGatewayState State(
            CaptureDescriptor descriptor,
            WebServiceDeviceCaptureController proxy) =>
            new(
                descriptor.Id,
                Settings(proxy.GatewayConfiguration),
                descriptor.Revision,
                proxy.IsRunning,
                proxy.IsTransitioning,
                proxy.GatewayConfiguration == null
                    ? CaptureGatewayFailure.InvalidConfiguration
                    : CaptureGatewayFailure.None);

        private static CaptureGatewaySetResult Result(
            CaptureDescriptor descriptor,
            WebServiceDeviceCaptureController proxy,
            bool changed,
            bool persisted,
            CaptureGatewayFailure failure) =>
            new(descriptor.Id, Settings(proxy.GatewayConfiguration), descriptor.Revision, changed, persisted, failure);

        private static CaptureGatewaySettings Settings(CaptureGatewayConfiguration configuration) =>
            configuration switch
            {
                UpstreamGatewayConfiguration upstream => new(
                    CaptureGatewayKind.Upstream,
                    upstream.Endpoint.Display,
                    (CaptureGatewayAuthentication)upstream.Authentication,
                    upstream.CredentialId,
                    upstream.ConnectTimeoutSeconds),
                DirectGatewayConfiguration => new(CaptureGatewayKind.Direct),
                _ => null,
            };

        private static GatewayCredentialMetadata ToMetadata(GatewayCredentialDescriptor descriptor) =>
            new(
                descriptor.Id,
                descriptor.Alias,
                descriptor.Endpoint,
                (CaptureGatewayAuthentication)descriptor.Authentication);

        private static CaptureGatewayFailure CredentialFailure(GatewayCredentialFailure failure) => failure switch
        {
            GatewayCredentialFailure.None => CaptureGatewayFailure.None,
            GatewayCredentialFailure.NotFound or
                GatewayCredentialFailure.EndpointMismatch =>
                CaptureGatewayFailure.CredentialUnavailable,
            GatewayCredentialFailure.Invalid => CaptureGatewayFailure.InvalidCredential,
            GatewayCredentialFailure.CapacityExceeded =>
                CaptureGatewayFailure.CredentialCapacityExceeded,
            _ => CaptureGatewayFailure.CredentialStoreUnavailable,
        };

        private static OperationOutcome Outcome(CaptureGatewayFailure failure) => failure switch
        {
            CaptureGatewayFailure.None => OperationOutcome.Succeeded,
            CaptureGatewayFailure.InvalidConfiguration or
                CaptureGatewayFailure.InvalidCredential or
                CaptureGatewayFailure.ReadOnlyCapture or
                CaptureGatewayFailure.UnsupportedCapture =>
                OperationOutcome.InvalidInput,
            CaptureGatewayFailure.CredentialUnavailable or
                CaptureGatewayFailure.CredentialCapacityExceeded or
                CaptureGatewayFailure.CredentialStoreUnavailable =>
                OperationOutcome.PrerequisiteMissing,
            CaptureGatewayFailure.CaptureRunning or
                CaptureGatewayFailure.CaptureBusy or
                CaptureGatewayFailure.SourceChanged or
                CaptureGatewayFailure.CredentialInUse =>
                OperationOutcome.Conflict,
            _ => OperationOutcome.Failed,
        };
    }
}
