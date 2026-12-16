// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using XMAT.ApplicationServices;
using XMAT.DataAbstractionLayer;
using XMAT.SharedInterfaces;
using XMAT.WebServiceCapture;
using XMAT.XboxLiveCaptureAnalysis.ReportModels;

namespace XMAT.XboxLiveCaptureAnalysis.Models
{
    internal class AnalysisResultsModel : INotifyPropertyChanged
    {
        internal enum ProcessStep : int
        {
            NotStarted = 0,
            ConvertingProxyConnectionsToServiceCallItems = 1,
            CreatingServiceDataFromCallItems = 2,
            RunningUrlConverterOnData = 3,
            RunningValidationRules = 4,
            DumpingServiceCallData = 5,
            DumpingServiceCallItems = 6,
            DumpingRuleResults = 7,
            Complete = 8
        }

        internal AnalysisResultsModel()
        {
            ActiveProcessStep = ProcessStep.NotStarted;
            Reports = new();
            ArtifactManifest = Array.Empty<AnalysisArtifact>();
        }

        private ProcessStep _activeProcessStep;
        public ProcessStep ActiveProcessStep
        {
            get => _activeProcessStep;
            set
            {
                if (value == ProcessStep.Complete &&
                    _activeProcessStep != ProcessStep.Complete)
                {
                    FinalizeExportMetadata();
                }
                _activeProcessStep = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActiveProcessStep)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ActiveProcessStepDesc)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsProcessing)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsComplete)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasInterpretationNote)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasReportNotes)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(InterpretationSummary)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(InterpretationTiming)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasInterpretationTiming)));
            }
        }

        public string ActiveProcessStepDesc { get => ActiveProcessStep.ToString(); }
        public bool IsProcessing { get => ActiveProcessStep != ProcessStep.NotStarted && ActiveProcessStep != ProcessStep.Complete; }
        public bool IsComplete { get => ActiveProcessStep == ProcessStep.Complete; }

        public string OutputDirectory { get; internal set; }
        public string SourceCaptureName { get; internal set; }
        internal XboxLiveAnalysisResult CanonicalAnalysis { get; set; }
        internal CaptureDataResult InvestigationData { get; set; }
        internal CaptureCompletedReportDescriptor CompletedReport => InvestigationData?.Report;

        public bool HasReportNotes => IsSourceStale || HasInterpretationNote;

        public bool HasInterpretationNote => IsComplete && CanonicalAnalysis != null;

        public string InterpretationSummary
        {
            get
            {
                if (!HasInterpretationNote)
                {
                    return null;
                }

                CaptureAnalysisInterpretation interpretation = Interpretation;
                if (interpretation == null)
                {
                    return Localization.GetLocalizedString("ANALYSIS_INTERPRETATION_UNAVAILABLE");
                }

                var sentences = new List<string>
                {
                    Localization.GetLocalizedString(
                        "ANALYSIS_INTERPRETATION_SESSIONS",
                        WithKinds(interpretation.SelectedSessions, interpretation.ByIntervention),
                        interpretation.ConvertedSessions,
                        interpretation.SkippedConversionSessions),
                };
                if (interpretation.ManagedObservationSessions > 0)
                {
                    sentences.Add(Localization.GetLocalizedString(
                        "ANALYSIS_INTERPRETATION_MANAGED",
                        interpretation.ManagedObservationSessions,
                        interpretation.DistinctManagedSendIds));
                }

                sentences.Add(Localization.GetLocalizedString(
                    string.Equals(interpretation.InterventionExclusion, NoInterventionExclusion, StringComparison.Ordinal)
                        ? "ANALYSIS_INTERPRETATION_INCLUDED"
                        : "ANALYSIS_INTERPRETATION_EXCLUSION_UNKNOWN"));
                return string.Join(" ", sentences);
            }
        }

        public string InterpretationTiming
        {
            get
            {
                CaptureAnalysisDurationSamples samples = HasInterpretationNote ? Interpretation?.DurationSamples : null;
                return samples == null
                    ? null
                    : Localization.GetLocalizedString("ANALYSIS_INTERPRETATION_ELAPSED") + " " +
                        Localization.GetLocalizedString(
                            "ANALYSIS_INTERPRETATION_TIMES",
                            WithKinds(samples.Measured, samples.MeasuredByIntervention),
                            WithKinds(samples.MissingOrInvalid, samples.MissingOrInvalidByIntervention));
            }
        }

        public bool HasInterpretationTiming => InterpretationTiming != null;

        private const string NoInterventionExclusion = "none";

        private CaptureAnalysisInterpretation Interpretation =>
            CanonicalAnalysis?.Interpretation ?? InvestigationData?.AnalysisInterpretation;

        // Preserve interpretation order and fold invalid names into Unknown.
        private static string WithKinds(long count, IReadOnlyList<CaptureAnalysisInterventionCount> kinds)
        {
            var order = new List<ResponseInterventionKind>();
            var sessions = new Dictionary<ResponseInterventionKind, long>();
            foreach (CaptureAnalysisInterventionCount entry in kinds ?? Array.Empty<CaptureAnalysisInterventionCount>())
            {
                if (entry == null || entry.Sessions <= 0)
                {
                    continue;
                }

                ResponseInterventionKind kind = InterventionText.KindOf(entry.Kind) ?? ResponseInterventionKind.Unknown;
                if (!sessions.TryGetValue(kind, out long shown))
                {
                    order.Add(kind);
                }

                sessions[kind] = shown + entry.Sessions;
            }

            if (order.Count == 0)
            {
                return count.ToString(CultureInfo.CurrentCulture);
            }

            string list = string.Join(
                Localization.GetLocalizedString("ANALYSIS_INTERPRETATION_SEPARATOR"),
                order.Select(kind => Localization.GetLocalizedString(
                    "ANALYSIS_INTERPRETATION_KIND_COUNT", InterventionText.Name(kind), sessions[kind])));
            return Localization.GetLocalizedString("ANALYSIS_INTERPRETATION_COUNT_WITH_KINDS", count, list);
        }

        // The capture tab and session generation that the analysis read.
        internal CaptureSourceStamp SourceStamp { get; set; }

        // True once that source was closed or changed (sessions deleted, cleared or reloaded): the results stay as they
        // were and session links are disabled.
        public bool IsSourceStale { get; private set; }

        internal void MarkSourceStale()
        {
            if (!IsSourceStale)
            {
                IsSourceStale = true;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSourceStale)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasReportNotes)));
            }
        }

        public DateTime CompletedAt { get; internal set; }
        public IReadOnlyList<AnalysisArtifact> ArtifactManifest { get; internal set; }

        public ObservableCollection<ReportViewModel> Reports { get; }

        public event PropertyChangedEventHandler PropertyChanged;

        private void FinalizeExportMetadata()
        {
            CompletedAt = CompletedReport?.CompletedAt.LocalDateTime ?? DateTime.Now;
            try
            {
                if (InvestigationData?.Details is CaptureDataDetails { DesktopManifest: not null } details)
                {
                    ArtifactManifest = Array.AsReadOnly(details.DesktopManifest.Select(artifact =>
                        new AnalysisArtifact(artifact.RelativePath, artifact.Length, artifact.Sha256)).ToArray());
                    return;
                }
                if (string.IsNullOrEmpty(OutputDirectory) ||
                    !Directory.Exists(OutputDirectory))
                {
                    ArtifactManifest = Array.Empty<AnalysisArtifact>();
                    return;
                }

                // Completion runs on the dispatcher; content hashing is
                // deferred to the background export so large calls.js files
                // do not block the UI.
                AnalysisArtifact[] artifacts = Directory.EnumerateFiles(
                        OutputDirectory,
                        "*",
                        SearchOption.TopDirectoryOnly)
                    .Select(path => new AnalysisArtifact(
                        Path.GetFileName(path),
                        new FileInfo(path).Length))
                    .OrderBy(
                        artifact => artifact.RelativePath,
                        StringComparer.Ordinal)
                    .ToArray();
                ArtifactManifest = Array.AsReadOnly(artifacts);
            }
            catch (Exception exception) when (
                !ExceptionUtilities.IsFatal(exception))
            {
                ArtifactManifest = Array.Empty<AnalysisArtifact>();
                try
                {
                    PublicUtilities.AppLog(
                        LogLevel.ERROR,
                        $"Analysis export metadata could not be finalized: " +
                        $"{exception}");
                }
                catch (Exception logException) when (
                    !ExceptionUtilities.IsFatal(logException))
                {
                    // Logging failure must not prevent analysis completion.
                }
            }

        }

        internal AnalysisExportSource CreateExportSource() => IsComplete
            ? new(OutputDirectory, SourceCaptureName, CompletedAt, ArtifactManifest)
            : null;
    }
}
