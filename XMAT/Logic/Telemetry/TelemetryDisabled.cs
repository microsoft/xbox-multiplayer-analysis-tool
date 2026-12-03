// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Diagnostics;
using XMAT.Operations;
using XMAT.Operations.Replay;
using XMAT.SharedInterfaces;

namespace XMAT.Telemetry
{
    internal sealed class XmatTelemetryService : IDisposable
    {
        internal static XmatTelemetryService Current { get; } = new();
        internal bool IsEnabled => false;
        internal XmatTelemetryService() { }
        internal XmatTelemetryService(ITelemetryReporter reporter, Action<string> diagnose) { }
        internal TelemetryOperation Begin(TelemetryOperationKind operation, TelemetryFeature feature = TelemetryFeature.None,
            TelemetryContext? context = null, TelemetryEntryPoint entryPoint = TelemetryEntryPoint.None) => null;
        internal static TelemetryContext? ContextFor(IDeviceCaptureController controller) => null;
        internal static TelemetryContext ContextFor(ICaptureDeviceContext context) => default;
        [Conditional("XMAT_PRODUCT_TELEMETRY")]
        internal static void Initialize(string[] args = null, Action sampleFailure = null, Action liveFailure = null) { }
        [Conditional("XMAT_PRODUCT_TELEMETRY")]
        internal static void Shutdown() { }
        [Conditional("XMAT_PRODUCT_TELEMETRY")]
        internal void Track(TelemetryEvent item) { }
        [Conditional("XMAT_PRODUCT_TELEMETRY")]
        internal void Use(TelemetryFeature feature) { }
        [Conditional("XMAT_PRODUCT_TELEMETRY")]
        internal void ScriptFailure(TelemetryFeature feature) { }
        [Conditional("XMAT_PRODUCT_TELEMETRY")]
        internal void Interact(TelemetryFeature feature, TelemetryInteraction interaction) { }
        [Conditional("XMAT_PRODUCT_TELEMETRY")]
        internal void Ready() { }
        [Conditional("XMAT_PRODUCT_TELEMETRY")]
        internal void UnhandledFailure(Exception exception) { }
        public void Dispose() { }
    }

    internal sealed class TelemetryOperation : IDisposable
    {
        [Conditional("XMAT_PRODUCT_TELEMETRY")]
        internal void ItemReceived() { }
        [Conditional("XMAT_PRODUCT_TELEMETRY")]
        internal void MarkStage(TelemetryStage stage) { }
        [Conditional("XMAT_PRODUCT_TELEMETRY")]
        internal void Complete(TelemetryOutcome outcome = TelemetryOutcome.Succeeded, TelemetryError error = TelemetryError.None,
            long items = -1, long fileSize = -1, TelemetryContext? context = null) { }
        [Conditional("XMAT_PRODUCT_TELEMETRY")]
        internal void Complete(OperationOutcome outcome, long items = -1, long fileSize = -1) { }
        [Conditional("XMAT_PRODUCT_TELEMETRY")]
        internal void CompleteReplay(OperationResult<ReplayResult> result, long sends) { }
        [Conditional("XMAT_PRODUCT_TELEMETRY")]
        internal void Fail(Exception exception) { }
        public void Dispose() { }
    }

}
