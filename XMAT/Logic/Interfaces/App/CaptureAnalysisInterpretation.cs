// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;

namespace XMAT.SharedInterfaces
{
    public sealed record CaptureAnalysisInterventionCount(string Kind, long Sessions);

    // Captured elapsed time can include local delays/pauses and is not server latency; zero remains a valid sample.
    public sealed record CaptureAnalysisDurationSamples(
        string Meaning,
        long Measured,
        long MissingOrInvalid,
        IReadOnlyList<CaptureAnalysisInterventionCount> MeasuredByIntervention,
        IReadOnlyList<CaptureAnalysisInterventionCount> MissingOrInvalidByIntervention);

    // Null means unavailable/uncomputed; contained zeroes are measured values.
    public sealed record CaptureAnalysisInterpretation(
        long SelectedSessions,
        IReadOnlyList<CaptureAnalysisInterventionCount> ByIntervention,
        long ConvertedSessions,
        long SkippedConversionSessions,
        CaptureAnalysisDurationSamples DurationSamples,
        long ManagedObservationSessions,
        long DistinctManagedSendIds,
        string InterventionExclusion);
}
