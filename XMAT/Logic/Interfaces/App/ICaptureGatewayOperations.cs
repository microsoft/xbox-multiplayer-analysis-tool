// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace XMAT.SharedInterfaces
{
    public enum CaptureGatewayKind
    {
        Direct,
        Upstream,
    }

    public enum CaptureGatewayAuthentication
    {
        None,
        Basic,
    }

    public enum CaptureGatewayFailure
    {
        None,
        TargetNotFound,
        UnsupportedCapture,
        ReadOnlyCapture,
        CaptureRunning,
        CaptureBusy,
        SourceChanged,
        InvalidConfiguration,
        CredentialUnavailable,
        CredentialInUse,
        CredentialStoreUnavailable,
        PersistenceFailed,
        InvalidCredential,
        CredentialCapacityExceeded,
    }

    public sealed class CaptureGatewayException(CaptureGatewayFailure failure)
        : InvalidOperationException(failure.ToString())
    {
        public CaptureGatewayFailure Failure { get; } = failure;
    }

    public sealed record CaptureGatewaySettings(
        CaptureGatewayKind Kind,
        string Endpoint = null,
        CaptureGatewayAuthentication Authentication = CaptureGatewayAuthentication.None,
        Guid? CredentialId = null,
        int ConnectTimeoutSeconds = 15);

    public sealed record CaptureGatewayState(
        Guid CaptureId,
        CaptureGatewaySettings Settings,
        long Revision,
        bool IsRunning,
        bool IsTransitioning,
        CaptureGatewayFailure Failure = CaptureGatewayFailure.None);

    public sealed record CaptureGatewaySetResult(
        Guid CaptureId,
        CaptureGatewaySettings Settings,
        long Revision,
        bool Changed,
        bool Persisted,
        CaptureGatewayFailure Failure)
    {
        public bool Succeeded => Failure == CaptureGatewayFailure.None;
    }

    public sealed record GatewayCredentialMetadata(
        Guid Id,
        string Alias,
        string Endpoint,
        CaptureGatewayAuthentication Authentication);

    public interface ICaptureGatewayOperations
    {
        Task<CaptureGatewayState> GetAsync(Guid captureId, CancellationToken cancellationToken = default);

        Task<CaptureGatewaySetResult> SetAsync(
            Guid captureId,
            long expectedRevision,
            CaptureGatewaySettings settings,
            CancellationToken cancellationToken = default);

        Task<IReadOnlyList<GatewayCredentialMetadata>> ListCredentialsAsync(
            CancellationToken cancellationToken = default);

        Task<(GatewayCredentialMetadata Credential, CaptureGatewayFailure Failure)> ProvisionBasicCredentialAsync(
            string alias,
            string endpoint,
            string userName,
            ReadOnlyMemory<char> password,
            CancellationToken cancellationToken = default);
    }
}
