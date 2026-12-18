// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using XMAT.ApplicationServices;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;

namespace XMAT.AgentAccess
{
    internal sealed class AgentGatewayApplication(
        AgentRuntime runtime,
        CaptureCatalog catalog,
        ICaptureGatewayOperations operations,
        Func<bool> accepting)
    {
        private static readonly AgentPermission Summary = new(AgentCapability.SummaryRead, AgentScope.Application);
        private static readonly AgentPermission CredentialMetadata = Summary;

        internal async Task<JsonElement> GetAsync(
            AgentSession session,
            Guid captureId,
            CancellationToken cancellationToken)
        {
            DemandAccepting();
            runtime.Demand(session, Summary);
            CaptureGatewayState state = await TranslateAsync(() => operations.GetAsync(captureId, cancellationToken));
            DemandAccepting();
            runtime.Demand(session, Summary);
            return AgentJson.Encode(state);
        }

        internal Task<JsonElement> ListCredentialsAsync(
            AgentSession session,
            int offset,
            CancellationToken cancellationToken) => ListCredentialsCoreAsync(session, offset, cancellationToken);

        private async Task<JsonElement> ListCredentialsCoreAsync(
            AgentSession session,
            int offset,
            CancellationToken cancellationToken)
        {
            DemandAccepting();
            runtime.Demand(session, CredentialMetadata);
            if (offset < 0)
            {
                throw new AgentAccessException(AgentAccessError.InvalidRequest);
            }
            var credentials = await TranslateAsync(() => operations.ListCredentialsAsync(cancellationToken));
            int limit = runtime.GetResponseLimits(session).ResponseRows;
            GatewayCredentialMetadata[] page = credentials.Skip(offset).Take(limit).ToArray();
            DemandAccepting();
            runtime.Demand(session, CredentialMetadata);
            return AgentJson.Encode(new
            {
                credentials = page,
                totalCredentials = credentials.Count,
                nextOffset = offset + page.Length < credentials.Count ? (int?)(offset + page.Length) : null,
            });
        }

        internal async Task<Guid> SubmitSetAsync(
            AgentSession session,
            Guid captureId,
            long expectedRevision,
            CaptureGatewaySettings settings,
            string idempotencyKey,
            CancellationToken cancellationToken)
        {
            DemandAccepting();
            settings = Normalize(settings) ?? throw new AgentAccessException(AgentAccessError.InvalidRequest);
            var permission = new AgentPermission(AgentCapability.DeviceConfiguration, AgentScope.Capture(captureId));
            runtime.Demand(session, permission);
            const string Action = "gateway.set";
            string hash = AgentOperationDescriptor.Hash(new
            {
                captureId,
                expectedRevision,
                settings,
            });
            Guid? replay = runtime.FindReplay(session, idempotencyKey, Action, hash);
            if (replay.HasValue)
            {
                return replay.Value;
            }

            CaptureGatewayState current = await TranslateAsync(() => operations.GetAsync(captureId, cancellationToken));
            if (current.Revision != expectedRevision)
            {
                throw new AgentAccessException(AgentAccessError.SourceChanged);
            }
            await catalog.WithTargetAsync(captureId, expectedRevision, (_, snapshot) =>
            {
                runtime.ForgetSupersededCapture(captureId, snapshot.CaptureEpoch);
                runtime.EnsureOwnershipAvailable(session, new(AgentResourceKind.Capture, captureId));
                return Task.FromResult(true);
            });
            DemandAccepting();
            runtime.Demand(session, permission);
            cancellationToken.ThrowIfCancellationRequested();

            var descriptor = new AgentOperationDescriptor(
                Action,
                [permission],
                AgentOperationEffects.NetworkConfiguration | AgentOperationEffects.StateChange,
                hash,
                Localization.GetLocalizedString(
                    "AGENT_GATEWAY_APPROVAL",
                    captureId,
                    expectedRevision,
                    settings.Kind,
                    settings.Endpoint ?? "-",
                    settings.Authentication,
                    settings.CredentialId?.ToString("D") ?? "-",
                    settings.ConnectTimeoutSeconds),
                confirmationRequired: true);
            return runtime.Submit(
                session,
                descriptor,
                idempotencyKey,
                async context =>
                {
                    DemandAccepting();
                    runtime.Demand(session, permission);
                    await catalog.WithTargetAsync(captureId, expectedRevision, (_, _) =>
                    {
                        runtime.EnsureOwnershipAvailable(session, new(AgentResourceKind.Capture, captureId));
                        return Task.FromResult(true);
                    });
                    CaptureGatewaySetResult result = await TranslateAsync(
                        () => operations.SetAsync(captureId, expectedRevision, settings, context.CancellationToken));
                    JsonElement encoded = AgentJson.Encode(result);
                    if (!result.Succeeded)
                    {
                        throw new AgentAccessException(Error(result.Failure), encoded);
                    }
                    return encoded;
                },
                async token =>
                {
                    try
                    {
                        CaptureGatewayState state = await operations.GetAsync(captureId, token);
                        return state.Revision == expectedRevision && !state.IsRunning && !state.IsTransitioning;
                    }
                    catch (CaptureGatewayException)
                    {
                        return false;
                    }
                    catch (AgentAccessException exception) when (
                        exception.Error is AgentAccessError.OperationNotFound or AgentAccessError.SourceChanged)
                    {
                        return false;
                    }
                });
        }

        private static async Task<T> TranslateAsync<T>(Func<Task<T>> action)
        {
            try
            {
                return await action();
            }
            catch (CaptureGatewayException exception)
            {
                throw new AgentAccessException(Error(exception.Failure));
            }
        }

        private static AgentAccessError Error(CaptureGatewayFailure failure) => failure switch
        {
            CaptureGatewayFailure.TargetNotFound => AgentAccessError.OperationNotFound,
            CaptureGatewayFailure.SourceChanged => AgentAccessError.SourceChanged,
            CaptureGatewayFailure.InvalidConfiguration or
                CaptureGatewayFailure.InvalidCredential =>
                AgentAccessError.InvalidRequest,
            CaptureGatewayFailure.CredentialCapacityExceeded =>
                AgentAccessError.OperationUnavailable,
            CaptureGatewayFailure.ReadOnlyCapture or
                CaptureGatewayFailure.UnsupportedCapture => AgentAccessError.UnsupportedOperation,
            CaptureGatewayFailure.PersistenceFailed => AgentAccessError.PersistenceFailed,
            _ => AgentAccessError.OperationUnavailable,
        };

        private static CaptureGatewaySettings Normalize(CaptureGatewaySettings settings)
        {
            if (settings == null || !Enum.IsDefined(settings.Kind) || !Enum.IsDefined(settings.Authentication))
            {
                return null;
            }
            if (settings.Kind == CaptureGatewayKind.Direct)
            {
                return settings.Endpoint == null && settings.Authentication == CaptureGatewayAuthentication.None &&
                    !settings.CredentialId.HasValue &&
                    settings.ConnectTimeoutSeconds == UpstreamGatewayConfiguration.DefaultConnectTimeoutSeconds
                        ? new CaptureGatewaySettings(CaptureGatewayKind.Direct)
                        : null;
            }
            if (settings.Kind != CaptureGatewayKind.Upstream)
            {
                return null;
            }
            return UpstreamGatewayConfiguration.TryCreate(
                settings.Endpoint,
                (GatewayAuthenticationKind)settings.Authentication,
                settings.CredentialId,
                settings.ConnectTimeoutSeconds,
                out UpstreamGatewayConfiguration upstream,
                out _)
                    ? new CaptureGatewaySettings(
                        CaptureGatewayKind.Upstream,
                        upstream.Endpoint.Display,
                        (CaptureGatewayAuthentication)upstream.Authentication,
                        upstream.CredentialId,
                        upstream.ConnectTimeoutSeconds)
                    : null;
        }

        private void DemandAccepting()
        {
            if (!accepting())
            {
                throw new AgentAccessException(AgentAccessError.OperationUnavailable);
            }
        }
    }
}
